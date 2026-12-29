using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using ClipPlus.Core;

namespace ClipPlus;

// A short-lived native clipboard transaction, not another history store.
// Native handles are duplicated before EmptyClipboard; no clipboard objects
// are deserialized and no original snapshot is written to disk.
internal enum PreservationFailure
{
    Cut, InvalidDropEffect, UnsupportedFormat, NativeRead, NativeDuplicate,
    OleDescriptor, OleRead, OleGlobal, OleConflict, OleNativeMismatch, OleMissingNative,
    StreamMedium, StreamLength, StreamPosition, StreamRead, StreamContent
}

internal sealed class ClipboardPreservationException : Exception
{
    internal ClipboardPreservationException(PreservationFailure reason, uint format, int? code = null) : base(
        "The current clipboard has data that cannot be safely preserved. Paste canceled; disable Preserve clipboard after paste to replace it.")
    {
        Reason = reason;
        Format = format;
        Code = code;
    }

    internal PreservationFailure Reason { get; }
    internal uint Format { get; }
    internal int? Code { get; }
    internal string Diagnostic => $"reason={Reason} format={Format}" +
        (Code is int value ? $" native=0x{value:X8}" : "");

    // Missing delayed data can be temporary. OLE errors must explicitly
    // indicate pending data or a busy server, never incompatible media.
    private const int Pending = unchecked((int)0x8000000A); // E_PENDING
    private const int RetryLater = unchecked((int)0x8001010A); // RPC_E_SERVERCALL_RETRYLATER
    internal bool Retryable => Reason == PreservationFailure.NativeRead ||
        (Reason == PreservationFailure.OleRead && Code is Pending or RetryLater);
}

internal sealed partial class WindowsClipboard
{
    private Preservation? _preservation;
    private readonly uint _oleDataObject = Registered("DataObject");
    private readonly uint _oleMetadata = Registered("Ole Private Data");
    private readonly uint _preferredDropEffect = Registered("Preferred DropEffect");
    private readonly uint _fileContents = Registered("FileContents");

    internal bool PreservationPending => _preservation is not null;
    internal bool TemporaryClipboardCurrent =>
        _preservation is { RestoreEligible: true } operation && IsOwnContent &&
        Sequence == operation.Sequence;
    internal Exception? RenderFailure { get; private set; }
    internal ulong LastPasteRead => _preservation?.LastRead ?? 0;

    internal const int PasteRetries = 5;
    internal const int PasteRetryDelayMs = 40;

    internal bool TryBeginPreservedPaste(ClipPayload payload, uint targetProcess, Func<bool> canPublish,
        int attempt, ulong started)
    {
        try { return BeginPreservedPaste(payload, targetProcess, canPublish); }
        catch (ClipboardPreservationException ex) when (ex.Retryable && !PreservationPending &&
            attempt < PasteRetries && Native.GetTickCount64() - started < PasteRetries * PasteRetryDelayMs)
        {
            // Retry from scratch after releasing the lock and discarding all
            // partial handles. Do not multiply the wait for a stalled source.
            return false;
        }
    }

    internal bool BeginPreservedPaste(ClipPayload payload, uint targetProcess, Func<bool> canPublish,
        Func<uint, nint, nint>? publish = null)
    {
        if (_preservation is not null) throw new InvalidOperationException("Clipboard preservation is already pending.");
        RenderFailure = null;
        // OLE metadata is not transferable payload. Validate the public OLE
        // media before materializing them as ordinary native clipboard formats.
        // No COM object or source window pointer survives the replacement.
        var before = Sequence;
        var owner = Native.GetClipboardOwner();
        var oleFormats = Native.IsClipboardFormatAvailable(_oleDataObject) ||
            Native.IsClipboardFormatAvailable(_oleMetadata) ? StaticOleFormats() : null;

        var original = new NativeFormats();
        var temporary = new NativeFormats();
        try
        {
            foreach (var pair in payload.Formats)
                if (pair.Key != ClipFormat.NoCloudUpload)
                    temporary.Add(_formats[pair.Key], Allocate(pair.Value));
            // Temporary paste data must not enter native history/cloud, even
            // when the originally captured clip allowed cloud upload.
            temporary.Add(_exclude, Allocate(new byte[4]));
            temporary.Add(_include, Allocate(new byte[4]));
            temporary.Add(_formats[ClipFormat.NoCloudUpload], Allocate(new byte[4]));
            Open();
            try
            {
                if (before != Sequence || owner != Native.GetClipboardOwner())
                    return false;
                var originalInventory = EnumerateLocked();
                SnapshotLocked(original, originalInventory, oleFormats);
                // A delayed source may change its advertised data during a read.
                // Never replace a snapshot assembled across such generations.
                if (before != Sequence || !originalInventory.SequenceEqual(EnumerateLocked()) ||
                    !canPublish()) return false;
                if (!Native.EmptyClipboard()) throw Native.Error("EmptyClipboard (temporary paste)");
                var operation = new Preservation(original, temporary, targetProcess, Sequence);
                _preservation = operation;
                try
                {
                    foreach (var id in PrivacyFirst(temporary.Ids))
                    {
                        if (IsPolicy(id))
                            temporary.Publish(id, publish);
                        else
                        {
                            // NULL is the documented delayed-render sentinel.
                            // SetClipboardData returns NULL on successful delayed
                            // registration as well, so inspect the cleared error.
                            Native.SetLastError(0);
                            Native.SetClipboardData(id, 0);
                            var error = Marshal.GetLastWin32Error();
                            if (error != 0 || !Native.IsClipboardFormatAvailable(id))
                                throw new Win32Exception(error, "Register delayed clipboard format");
                        }
                    }
                }
                catch
                {
                    // No input has been sent. Roll back with the same lock;
                    // retain the full snapshot for recovery if publication fails.
                    RestoreOriginalLocked(operation);
                    throw;
                }
                finally
                {
                    if (_preservation == operation)
                    {
                        RecordCommitLocked(operation);
                    }
                }
                return true;
            }
            finally { Native.CloseClipboard(); }
        }
        finally
        {
            if (_preservation?.Original != original) original.Dispose();
            if (_preservation?.Temporary != temporary) temporary.Dispose();
        }
    }

    // Delayed rendering provides an observation of a reader, not a universal
    // acknowledgement that an application has completed Paste.
    internal void MarkPasteSent()
    {
        if (_preservation is { } operation)
        {
            operation.InputSent = true;
            operation.LastRead = 0;
        }
    }

    internal bool RenderTemporaryFormat(uint format, Func<uint, nint, nint>? publish = null)
    {
        if (_preservation is not { Restoring: false } operation || !IsOwnContent ||
            !operation.Temporary.Contains(format)) return false;
        // WM_RENDERFORMAT is delivered while the reader holds the clipboard.
        // Never absorb a preceding independent mutation into our generation.
        // Even after restoration becomes ineligible, the owner must still
        // fulfill valid requests for its outstanding delayed formats.
        if (Sequence != operation.Sequence) operation.RestoreEligible = false;
        try
        {
            operation.Temporary.Publish(format, publish);
            if (operation.RestoreEligible) operation.Sequence = Sequence;
            var reader = Native.GetOpenClipboardWindow();
            Native.GetWindowThreadProcessId(reader, out var process);
            if (operation.InputSent && (reader == 0 || process == operation.TargetProcess))
                operation.LastRead = Native.GetTickCount64();
        }
        catch (Exception ex)
        {
            // The reader may have received no data; the input submission is
            // not a successful observed paste. Recovery reports the failure.
            RenderFailure ??= ex;
        }
        return true;
    }

    // False means recovery did not replace the current clipboard. In the
    // same-owner case, complete remaining render obligations without writing
    // over a format that another application has already supplied.
    internal bool RestorePreservedClipboard(Func<uint, nint, nint>? publish = null)
    {
        if (_preservation is not { } operation) return false;
        if (!IsOwnContent)
        {
            Complete(operation);
            return false;
        }
        Open();
        try
        {
            if (!IsOwnContent)
            {
                Complete(operation);
                return false;
            }
            if (Sequence != operation.Sequence ||
                !operation.Formats.SetEquals(EnumerateLocked()))
                operation.RestoreEligible = false;
            if (!operation.RestoreEligible)
            {
                // GetClipboardData requests rendering only if needed. Never
                // publish a saved handle over an already materialized external
                // replacement. Keep pending resources if a read still fails.
                foreach (var id in operation.Temporary.Ids.ToArray())
                {
                    if (Native.IsClipboardFormatAvailable(id) && Native.GetClipboardData(id) == 0)
                        throw Native.Error("Finish delayed clipboard format without replacing newer data");
                    operation.Temporary.Discard(id);
                }
                Complete(operation);
                return false;
            }
            RestoreOriginalLocked(operation, publish);
            return true;
        }
        finally { Native.CloseClipboard(); }
    }

    private void RestoreOriginalLocked(Preservation operation, Func<uint, nint, nint>? publish = null)
    {
        // Keep a recovery copy until all native handles have transferred.
        using var transfer = operation.Original.Duplicate();
        if (!Native.EmptyClipboard()) throw Native.Error("EmptyClipboard (restore original)");
        operation.Restoring = true;
        try
        {
            foreach (var id in PrivacyFirst(transfer.Ids))
                transfer.Publish(id, publish);
            Complete(operation);
        }
        catch
        {
            // Do not leave a mixed or incomplete clipboard for an application
            // to paste. Keep the untouched recovery snapshot for retry.
            Native.EmptyClipboard();
            throw;
        }
        finally
        {
            if (_preservation == operation) RecordCommitLocked(operation);
        }
    }

    // On Windows, CloseClipboard adds the native conversion aliases to the
    // inventory and advances the generation once per newly added format.
    // Predict only that closed inventory from our locked publication; never
    // adopt a generation sampled after releasing the lock. The Windows
    // smoke suite exercises these actual native generation boundaries.
    private void RecordCommitLocked(Preservation operation)
    {
        var formats = new HashSet<uint>(EnumerateLocked());
        var count = formats.Count;
        if (formats.Contains(1) || formats.Contains(7) || formats.Contains(13))
            formats.UnionWith(new uint[] { 1, 7, 13, 16 }); // text and locale
        if (formats.Contains(8) || formats.Contains(17))
            formats.UnionWith(new uint[] { 2, 8, 17 }); // delayed DIB/DIBV5 and bitmap aliases
        else if (formats.Contains(2))
            formats.UnionWith(new uint[] { 8, 17 });
        if (formats.Contains(3) || formats.Contains(14))
            formats.UnionWith(new uint[] { 3, 14 });
        operation.Formats = formats;
        operation.Sequence = unchecked(Sequence + (uint)(formats.Count - count));
    }

    private void Complete(Preservation operation)
    {
        _preservation = null;
        operation.Temporary.Dispose();
        operation.Original.Dispose();
    }

    private IEnumerable<uint> PrivacyFirst(IEnumerable<uint> ids) =>
        ids.OrderBy(id => IsPolicy(id) ? 0 : 1).ToArray();

    private bool IsPolicy(uint id) => id == _exclude || id == _include || id == _viewerIgnore ||
        id == _formats[ClipFormat.NoCloudUpload];

    private static List<uint> EnumerateLocked()
    {
        var ids = new List<uint>();
        uint id = 0;
        while (true)
        {
            Native.SetLastError(0);
            id = Native.EnumClipboardFormats(id);
            if (id == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 0) throw new Win32Exception(error, "EnumClipboardFormats");
                return ids;
            }
            ids.Add(id);
        }
    }

    private void SnapshotLocked(NativeFormats original, List<uint> ids, Dictionary<uint, byte[]?>? oleFormats)
    {
        // An Explorer Cut can depend on live source-side delete-on-paste
        // coordination. Do not turn that operation into an unsafe imitation.
        if (ids.Contains(_preferredDropEffect))
        {
            byte[] effect;
            try { effect = ReadGlobal(_preferredDropEffect); }
            catch (Win32Exception ex)
            {
                throw new ClipboardPreservationException(PreservationFailure.NativeRead, _preferredDropEffect, ex.NativeErrorCode);
            }
            if (effect.Length < 4)
                throw new ClipboardPreservationException(PreservationFailure.InvalidDropEffect, _preferredDropEffect);
            if ((BitConverter.ToUInt32(effect, 0) & 2) != 0)
                throw new ClipboardPreservationException(PreservationFailure.Cut, _preferredDropEffect);
        }
        foreach (var format in ids)
        {
            if (format == _oleDataObject || format == _oleMetadata) continue;
            if (format == _fileContents || !NativeFormats.Supported(format))
                throw new ClipboardPreservationException(PreservationFailure.UnsupportedFormat, format);
            Native.SetLastError(0);
            var handle = Native.GetClipboardData(format);
            // Windows enumerates explicit and synthesized formats together.
            // A failed read cannot tell us which representation was lost.
            if (handle == 0)
                throw new ClipboardPreservationException(PreservationFailure.NativeRead, format, Marshal.GetLastWin32Error());
            if (oleFormats is not null && oleFormats.TryGetValue(format, out var expected) &&
                expected is not null && !GlobalBytesEqual(handle, expected))
                throw new ClipboardPreservationException(PreservationFailure.OleNativeMismatch, format);
            original.Add(format, NativeFormats.Copy(format, handle));
        }
        if (oleFormats is not null)
            foreach (var id in oleFormats.Keys)
                if (!original.Contains(id))
                    throw new ClipboardPreservationException(PreservationFailure.OleMissingNative, id);
    }

    private Dictionary<uint, byte[]?> StaticOleFormats()
    {
        IDataObject? data = null;
        try
        {
            Marshal.ThrowExceptionForHR(Native.OleGetClipboard(out data));
            return ReadStaticOleFormats(data);
        }
        catch (COMException ex) { throw OleFailure(ex, 0); }
        finally
        {
            if (data is not null && Marshal.IsComObject(data)) Marshal.ReleaseComObject(data);
        }
    }

    private static Exception OleFailure(COMException ex, uint id) =>
        ex.HResult == unchecked((int)0x800401D0)
            ? new Win32Exception(170, "OLE clipboard is busy")
            : new ClipboardPreservationException(PreservationFailure.OleRead, id, ex.HResult);

    internal Dictionary<uint, byte[]?> ReadStaticOleFormats(IDataObject data)
    {
        IEnumFORMATETC? enumerator = null;
        uint id = 0;
        try
        {
            enumerator = data.EnumFormatEtc(DATADIR.DATADIR_GET);
            var result = new Dictionary<uint, byte[]?>();
            var streams = new List<FORMATETC>();
            var format = new FORMATETC[1];
            var fetched = new int[1];
            while (true)
            {
                id = 0;
                var hr = enumerator.Next(1, format, fetched);
                if (hr == 1) break;
                Marshal.ThrowExceptionForHR(hr);
                if (hr != 0) throw new ClipboardPreservationException(PreservationFailure.OleRead, 0, hr);
                var item = format[0];
                try
                {
                    id = (ushort)item.cfFormat;
                    if (id == _oleDataObject || id == _oleMetadata) continue;
                    // Indexed data, device-specific data and non-native OLE
                    // media cannot be faithfully restored by SetClipboardData.
                    var medium = NativeFormats.Medium(id);
                    // FORMATETC.tymed is a bitmask. Flat HGLOBAL and
                    // IStream alternatives are preservable only when the
                    // offered bytes and logical lengths agree. Indexed,
                    // device-specific, file or structured/source-dependent
                    // media are not flattened.
                    var flat = medium == TYMED.TYMED_HGLOBAL;
                    var allowed = flat ? TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM : medium;
                    if (item.ptd != IntPtr.Zero || item.lindex != -1 ||
                        item.dwAspect != DVASPECT.DVASPECT_CONTENT || item.tymed == 0 ||
                        (item.tymed & ~allowed) != 0 || !NativeFormats.Supported(id) || id == _fileContents)
                        throw new ClipboardPreservationException(PreservationFailure.OleDescriptor, id);
                    // A provider may enumerate IStream and HGLOBAL together
                    // or as separate descriptors in either order. Require the
                    // same native medium and validate every stream below.
                    if ((item.tymed & TYMED.TYMED_ISTREAM) != 0) streams.Add(item);
                    if ((item.tymed & medium) == 0) continue;
                    var expected = flat ? ReadOleGlobal(data, item) : null;
                    if (result.TryGetValue(id, out var previous) &&
                        (previous is null ? expected is not null : expected is null || !previous.SequenceEqual(expected)))
                        throw new ClipboardPreservationException(PreservationFailure.OleConflict, id);
                    result[id] = expected;
                }
                finally
                {
                    if (item.ptd != IntPtr.Zero) Marshal.FreeCoTaskMem(item.ptd);
                }
            }
            foreach (var item in streams)
            {
                id = (ushort)item.cfFormat;
                if (!result.TryGetValue(id, out var expected) || expected is null)
                    throw new ClipboardPreservationException(PreservationFailure.OleDescriptor, id);
                VerifyOleStream(data, item, expected);
            }
            return result;
        }
        catch (COMException ex) { throw OleFailure(ex, id); }
        finally
        {
            if (enumerator is not null && Marshal.IsComObject(enumerator)) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static byte[] ReadOleGlobal(IDataObject data, FORMATETC item)
    {
        var id = (ushort)item.cfFormat;
        item.tymed = TYMED.TYMED_HGLOBAL;
        data.GetData(ref item, out var medium);
        try
        {
            if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == IntPtr.Zero)
                throw new ClipboardPreservationException(PreservationFailure.OleGlobal, id);
            var size = Native.GlobalSize(medium.unionmember);
            if (size == 0 || size > (nuint)(int.MaxValue - 56))
                throw new ClipboardPreservationException(PreservationFailure.OleGlobal, id);
            var pointer = Native.GlobalLock(medium.unionmember);
            if (pointer == 0) throw new ClipboardPreservationException(PreservationFailure.OleGlobal, id);
            try
            {
                var bytes = new byte[(int)size];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { Native.GlobalUnlock(medium.unionmember); }
        }
        finally { Native.ReleaseStgMedium(ref medium); }
    }

    private static bool GlobalBytesEqual(nint handle, byte[] bytes)
    {
        if (Native.GlobalSize(handle) != (nuint)bytes.Length) return false;
        var pointer = Native.GlobalLock(handle);
        if (pointer == 0) return false;
        try
        {
            var buffer = new byte[Math.Min(8192, bytes.Length)];
            for (var offset = 0; offset < bytes.Length;)
            {
                var count = Math.Min(buffer.Length, bytes.Length - offset);
                Marshal.Copy(IntPtr.Add(pointer, offset), buffer, 0, count);
                for (var i = 0; i < count; i++)
                    if (buffer[i] != bytes[offset + i]) return false;
                offset += count;
            }
            return true;
        }
        finally { Native.GlobalUnlock(handle); }
    }

    private static void VerifyOleStream(IDataObject data, FORMATETC item, byte[] expected)
    {
        var id = (ushort)item.cfFormat;
        item.tymed = TYMED.TYMED_ISTREAM;
        data.GetData(ref item, out var medium);
        object? instance = null;
        var read = Marshal.AllocCoTaskMem(sizeof(long));
        try
        {
            if (medium.tymed != TYMED.TYMED_ISTREAM || medium.unionmember == IntPtr.Zero)
                throw new ClipboardPreservationException(PreservationFailure.StreamMedium, id);
            instance = Marshal.GetObjectForIUnknown(medium.unionmember);
            if (instance is not IStream stream)
                throw new ClipboardPreservationException(PreservationFailure.StreamMedium, id);
            // A native HGLOBAL can be exposed as a new IStream of
            // GlobalSize bytes. A shorter logical stream cannot be
            // reconstructed from that allocation, even if its tail is zero.
            stream.Stat(out var stat, 1); // STATFLAG_NONAME
            if (stat.cbSize != expected.LongLength)
                throw new ClipboardPreservationException(PreservationFailure.StreamLength, id);
            // IDataObject::GetData transfers through the returned stream
            // position. Require the whole allocation to be transferable.
            stream.Seek(0, 1, read);
            if (Marshal.ReadInt64(read) != expected.LongLength)
                throw new ClipboardPreservationException(PreservationFailure.StreamPosition, id);
            stream.Seek(0, 0, IntPtr.Zero);
            var buffer = new byte[Math.Min(8192, expected.Length)];
            var offset = 0;
            while (true)
            {
                Marshal.WriteInt32(read, 0);
                stream.Read(buffer, buffer.Length, read);
                var count = Marshal.ReadInt32(read);
                if (count < 0 || count > buffer.Length || count > expected.Length - offset)
                    throw new ClipboardPreservationException(PreservationFailure.StreamRead, id);
                if (count == 0) break;
                for (var i = 0; i < count; i++)
                    if (buffer[i] != expected[offset + i])
                        throw new ClipboardPreservationException(PreservationFailure.StreamContent, id);
                offset += count;
            }
            // Stat alone is insufficient if the source returns an early EOF.
            if (offset != expected.Length)
                throw new ClipboardPreservationException(PreservationFailure.StreamRead, id);
        }
        finally
        {
            Marshal.FreeCoTaskMem(read);
            if (instance is not null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
            Native.ReleaseStgMedium(ref medium);
        }
    }

    private sealed class Preservation(NativeFormats original, NativeFormats temporary, uint targetProcess, uint sequence)
    {
        internal NativeFormats Original { get; } = original;
        internal NativeFormats Temporary { get; } = temporary;
        internal uint TargetProcess { get; } = targetProcess;
        internal uint Sequence { get; set; } = sequence;
        internal HashSet<uint> Formats { get; set; } = new();
        internal bool RestoreEligible { get; set; } = true;
        internal bool InputSent { get; set; }
        internal bool Restoring { get; set; }
        internal ulong LastRead { get; set; }
    }

    // Ordered handles: publish richer formats in their original enumeration
    // order. Dispose only handles whose ownership has not passed to Windows.
    private sealed class NativeFormats : IDisposable
    {
        private readonly List<KeyValuePair<uint, nint>> _handles = new();
        internal IEnumerable<uint> Ids => _handles.Select(pair => pair.Key);
        internal bool Contains(uint id) => _handles.Any(pair => pair.Key == id);
        internal void Add(uint id, nint handle) => _handles.Add(new KeyValuePair<uint, nint>(id, handle));

        internal void Publish(uint id, Func<uint, nint, nint>? publish = null)
        {
            var index = _handles.FindIndex(pair => pair.Key == id);
            if ((publish ?? Native.SetClipboardData)(id, _handles[index].Value) == 0)
                throw Native.Error("SetClipboardData (preservation)");
            _handles.RemoveAt(index);
        }

        internal NativeFormats Duplicate()
        {
            var copy = new NativeFormats();
            try
            {
                foreach (var pair in _handles) copy.Add(pair.Key, Copy(pair.Key, pair.Value));
                return copy;
            }
            catch { copy.Dispose(); throw; }
        }

        // Win32 clipboard standard and registered format handle contracts.
        // CF_OWNERDISPLAY and CF_PRIVATEFIRST..CF_PRIVATELAST are owned by
        // the source; an arbitrary private handle cannot be cloned safely.
        internal static bool Supported(uint id) => id is >= 1 and <= 17 ||
            id is 0x81 or 0x82 or 0x83 or 0x8E ||
            id is >= 0x300 and <= 0x3FF || id is >= 0xC000 and <= 0xFFFF;

        private static uint BaseFormat(uint id) => id switch
        {
            0x81 => 1, 0x82 => 2, 0x83 => 3, 0x8E => 14, _ => id
        };

        internal static TYMED Medium(uint id) => BaseFormat(id) switch
        {
            2 or 9 => TYMED.TYMED_GDI, 3 => TYMED.TYMED_MFPICT, 14 => TYMED.TYMED_ENHMF,
            _ => TYMED.TYMED_HGLOBAL
        };

        internal static nint Copy(uint id, nint handle)
        {
            var format = BaseFormat(id);
            var copy = format == 14 ? Native.CopyEnhMetaFile(handle, null) :
                Native.OleDuplicateData(handle, (ushort)format, 2); // GMEM_MOVEABLE
            if (copy == 0 || copy == handle)
                throw new ClipboardPreservationException(PreservationFailure.NativeDuplicate, id);
            return copy;
        }

        internal void Discard(uint id)
        {
            var index = _handles.FindIndex(pair => pair.Key == id);
            if (index < 0) return; // rendered reentrantly by GetClipboardData
            Free(_handles[index]);
            _handles.RemoveAt(index);
        }

        private static void Free(KeyValuePair<uint, nint> pair)
        {
            var handle = pair.Value;
            switch (BaseFormat(pair.Key))
            {
                case 2:
                case 9: Native.DeleteObject(handle); break;
                case 14: Native.DeleteEnhMetaFile(handle); break;
                case 3:
                    var pointer = Native.GlobalLock(handle);
                    if (pointer != 0)
                    {
                        try { Native.DeleteMetaFile(Marshal.ReadIntPtr(pointer, IntPtr.Size == 8 ? 16 : 12)); }
                        finally { Native.GlobalUnlock(handle); }
                    }
                    Native.GlobalFree(handle);
                    break;
                default: Native.GlobalFree(handle); break;
            }
        }

        public void Dispose()
        {
            foreach (var pair in _handles) Free(pair);
            _handles.Clear();
        }
    }
}

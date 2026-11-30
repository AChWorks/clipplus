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
internal sealed class ClipboardPreservationException : Exception
{
    internal ClipboardPreservationException() : base(
        "The current clipboard has data that cannot be safely preserved. Paste canceled; disable Preserve clipboard after paste to replace it.") { }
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
        _preservation is { } operation && IsOwnContent && Sequence == operation.Sequence;
    internal ulong LastPasteRead => _preservation?.LastRead ?? 0;

    internal bool BeginPreservedPaste(ClipPayload payload, Native.PasteTarget target,
        Func<bool> canPublish) => BeginPreservedPaste(payload, target.Process, canPublish);

    internal bool BeginPreservedPaste(ClipPayload payload, uint targetProcess, Func<bool> canPublish,
        Func<uint, nint, nint>? publish = null)
    {
        if (_preservation is not null) throw new InvalidOperationException("Clipboard preservation is already pending.");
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
                SnapshotLocked(original, oleFormats);
                if (!canPublish()) return false;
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
                    if (_preservation == operation) operation.Sequence = Sequence;
                }
                return true;
            }
            finally
            {
                Native.CloseClipboard();
                if (_preservation is { } operation && IsOwnContent)
                    operation.Sequence = Sequence;
            }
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

    internal bool RenderTemporaryFormat(uint format)
    {
        if (_preservation is not { Restoring: false } operation || !IsOwnContent ||
            !operation.Temporary.Contains(format)) return false;
        // WM_RENDERFORMAT is delivered while the reader holds the clipboard.
        // Opening it here is forbidden by Win32.
        operation.Temporary.Publish(format);
        operation.Sequence = Sequence;
        var reader = Native.GetOpenClipboardWindow();
        Native.GetWindowThreadProcessId(reader, out var process);
        if (operation.InputSent && (reader == 0 || process == operation.TargetProcess))
            operation.LastRead = Native.GetTickCount64();
        return true;
    }

    // False only when no temporary data remains to be restored. All checks
    // protecting newer Copy operations are made under the same clipboard lock
    // as EmptyClipboard, not in the caller's timer.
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
            if (!IsOwnContent || Sequence != operation.Sequence)
            {
                Complete(operation);
                return false;
            }
            RestoreOriginalLocked(operation, publish);
            return true;
        }
        finally
        {
            Native.CloseClipboard();
            if (_preservation == operation && IsOwnContent) operation.Sequence = Sequence;
        }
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
            operation.Sequence = Sequence;
        }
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

    private void SnapshotLocked(NativeFormats original, HashSet<uint>? oleFormats)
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
                break;
            }
            ids.Add(id);
        }
        // An Explorer Cut can depend on live source-side delete-on-paste
        // coordination. Do not turn that operation into an unsafe imitation.
        if (ids.Contains(_preferredDropEffect))
        {
            var effect = ReadGlobal(_preferredDropEffect);
            if (effect.Length < 4 || (BitConverter.ToUInt32(effect, 0) & 2) != 0)
                throw Unsupported();
        }
        foreach (var format in ids)
        {
            if (format == _oleDataObject || format == _oleMetadata) continue;
            if (format == _fileContents || !NativeFormats.Supported(format)) throw Unsupported();
            var handle = Native.GetClipboardData(format);
            if (handle == 0)
            {
                // Windows advertises implicit conversions. If a conversion
                // cannot be materialized, its already copied native source
                // remains available for Windows to synthesize again.
                if (original.CanSynthesize(format)) continue;
                throw Unsupported();
            }
            original.Add(format, NativeFormats.Copy(format, handle));
        }
        if (oleFormats is not null && oleFormats.Any(format => !original.Contains(format) &&
            !original.CanSynthesize(format))) throw Unsupported();
    }

    private HashSet<uint> StaticOleFormats()
    {
        IDataObject? data = null;
        IEnumFORMATETC? enumerator = null;
        try
        {
            Marshal.ThrowExceptionForHR(Native.OleGetClipboard(out data));
            enumerator = data.EnumFormatEtc(DATADIR.DATADIR_GET);
            var result = new HashSet<uint>();
            var format = new FORMATETC[1];
            var fetched = new int[1];
            int hr;
            while ((hr = enumerator.Next(1, format, fetched)) == 0)
            {
                var item = format[0];
                try
                {
                    var id = (uint)(ushort)item.cfFormat;
                    if (id == _oleDataObject || id == _oleMetadata) continue;
                    // Indexed data, device-specific data and non-native OLE
                    // media cannot be faithfully restored by SetClipboardData.
                    var medium = NativeFormats.Medium(id);
                    if (item.ptd != IntPtr.Zero || item.lindex != -1 ||
                        item.dwAspect != DVASPECT.DVASPECT_CONTENT || item.tymed != medium ||
                        !NativeFormats.Supported(id) || id == _fileContents)
                        throw Unsupported();
                    result.Add(id);
                }
                finally
                {
                    if (item.ptd != IntPtr.Zero) Marshal.FreeCoTaskMem(item.ptd);
                }
            }
            if (hr != 1) Marshal.ThrowExceptionForHR(hr);
            return result;
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x800401D0))
        {
            throw new Win32Exception(170, "OLE clipboard is busy");
        }
        catch (COMException) { throw Unsupported(); }
        finally
        {
            if (enumerator is not null && Marshal.IsComObject(enumerator)) Marshal.ReleaseComObject(enumerator);
            if (data is not null && Marshal.IsComObject(data)) Marshal.ReleaseComObject(data);
        }
    }

    private static ClipboardPreservationException Unsupported() => new();

    private sealed class Preservation(NativeFormats original, NativeFormats temporary, uint targetProcess, uint sequence)
    {
        internal NativeFormats Original { get; } = original;
        internal NativeFormats Temporary { get; } = temporary;
        internal uint TargetProcess { get; } = targetProcess;
        internal uint Sequence { get; set; } = sequence;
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

        internal bool CanSynthesize(uint id) => id switch
        {
            1 or 7 or 13 => Contains(1) || Contains(7) || Contains(13),
            2 or 8 or 17 => Contains(2) || Contains(8) || Contains(17),
            9 => Contains(8) || Contains(17),
            3 or 14 => Contains(3) || Contains(14),
            _ => false
        };

        internal static nint Copy(uint id, nint handle)
        {
            var format = BaseFormat(id);
            var copy = format == 14 ? Native.CopyEnhMetaFile(handle, null) :
                Native.OleDuplicateData(handle, (ushort)format, 2); // GMEM_MOVEABLE
            if (copy == 0 || copy == handle) throw Unsupported();
            return copy;
        }

        public void Dispose()
        {
            foreach (var pair in _handles)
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
            _handles.Clear();
        }
    }
}

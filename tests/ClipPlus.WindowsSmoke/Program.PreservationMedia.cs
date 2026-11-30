using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using ClipPlus;
using ClipPlus.Core;
using OleDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using WpfDataObject = System.Windows.DataObject;

internal static partial class Program
{
    [DllImport("ole32.dll")]
    private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] OleDataObject? data);
    [DllImport("ole32.dll")]
    private static extern int OleFlushClipboard();
    [DllImport("ole32.dll")]
    private static extern int CreateStreamOnHGlobal(nint memory, [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease,
        out IStream stream);
    [DllImport("gdi32.dll")]
    private static extern uint GetObjectType(nint handle);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetGuiResources(nint process, uint flags);

    private static void VerifyPreservationMedia(nint source, WindowsClipboard clipboard, ClipPayload selected, uint process)
    {
        void Begin()
        {
            Retry(() =>
            {
                for (var i = 0; ; i++)
                {
                    if (clipboard.BeginPreservedPaste(selected, process, () => true)) return;
                    if (i >= 5) throw new InvalidOperationException("Media snapshot did not stabilize.");
                }
            });
        }
        void SetOleClipboard(OleDataObject value)
        {
            Retry(() =>
            {
                var hr = OleSetClipboard(value);
                if (hr == unchecked((int)0x800401D0))
                    throw new Win32Exception(170, "OLE clipboard busy in synthetic fixture");
                Marshal.ThrowExceptionForHR(hr);
            });
        }
        void Restore()
        {
            clipboard.MarkPasteSent();
            Check(ReadText(source) == selected.Text, "selected clip available over native media");
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "media original restored"));
        }
        var path = Path.Combine(Path.GetTempPath(), "ClipPlus synthetic file.txt");
        var files = new StringCollection { path };
        var rich = @"{\rtf1\ansi Synthetic rich fixture}";
        var data = new WpfDataObject();
        data.SetFileDropList(files);
        data.SetData(DataFormats.Rtf, rich);
        Retry(() => Clipboard.SetDataObject(data, true));
        Begin();
        Restore();
        Check(Clipboard.GetFileDropList().Cast<string>().SequenceEqual(new[] { path }),
            "static file list recovered through OLE consumer");
        Check((Clipboard.GetData(DataFormats.Rtf) as string)?.TrimEnd('\0') == rich,
            "registered rich format recovered through OLE consumer");
        Check(Native.IsClipboardFormatAvailable(15), "native CF_HDROP remains available");

        // Use a real GDI handle rather than a managed image surrogate.
        using var bitmap = new Bitmap(4, 4);
        bitmap.SetPixel(1, 2, System.Drawing.Color.OrangeRed);
        using var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
        uint GdiCount()
        {
            Check(GdiFlush(), "flush native GDI operations");
            var count = GetGuiResources(currentProcess.Handle, 0);
            if (count == 0) throw Native.Error("Read current process GDI resource count");
            return count;
        }

        // Establish the actual behavior of this OS for an OLE-cloned bitmap.
        // GDI can cache handles even after a successful DeleteObject. A stale
        // GetObjectType result alone cannot establish leaked application ownership.
        nint controlBitmap = bitmap.GetHbitmap();
        try
        {
            var controlClone = Native.OleDuplicateData(controlBitmap, 2, 2);
            Check(controlClone != 0 && controlClone != controlBitmap, "independent native bitmap clone");
            Check(Native.DeleteObject(controlClone), "direct DeleteObject accepts independent OLE bitmap clone");
            Check(GdiFlush(), "flush direct bitmap deletion");
            Console.WriteLine($"GDI control: deleted clone handle type={GetObjectType(controlClone)}");
        }
        finally { Native.DeleteObject(controlBitmap); }

        nint handle = bitmap.GetHbitmap();
        try
        {
            Retry(() =>
            {
                if (!Native.OpenClipboard(source)) throw Native.Error("Open GDI fixture clipboard");
                try
                {
                    if (!Native.EmptyClipboard()) throw Native.Error("Empty GDI fixture clipboard");
                    if (Native.SetClipboardData(2, handle) == 0) throw Native.Error("Publish GDI bitmap");
                    handle = 0;
                }
                finally { Native.CloseClipboard(); }
            });
        }
        finally { if (handle != 0) Native.DeleteObject(handle); }
        Begin();
        void FailBitmapPublication()
        {
            nint failedHandle = 0;
            try
            {
                Retry(() => clipboard.RestorePreservedClipboard((id, value) =>
                {
                    if (id != 2) return Native.SetClipboardData(id, value);
                    failedHandle = value;
                    throw new Win32Exception(8, "Injected GDI publication failure");
                }));
                throw new InvalidOperationException("GDI publication fault ignored.");
            }
            catch (Win32Exception ex) when (failedHandle != 0 && ex.NativeErrorCode == 8 &&
                ex.Message == "Injected GDI publication failure") { }
            if (!clipboard.PreservationPending || failedHandle == 0)
                throw new InvalidOperationException("Failed bitmap publication lost the original snapshot or did not inject.");
        }

        // Warm platform caches once, then require no growth in the actual
        // process GDI resource count across repeated identical fault paths.
        // A leaked clone per failure would grow this count.
        for (var i = 0; i < 4; i++) FailBitmapPublication();
        var baselineGdi = GdiCount();
        for (var i = 0; i < 32; i++) FailBitmapPublication();
        var afterGdi = GdiCount();
        Console.WriteLine($"GDI cleanup: warmed baseline={baselineGdi}, after 32 injected failures={afterGdi}");
        Check(afterGdi <= baselineGdi && clipboard.PreservationPending,
            "repeated failed GDI publications do not leak process GDI resources; original snapshot retained");
        Retry(() => Check(clipboard.RestorePreservedClipboard(), "retry GDI restoration"));
        Retry(() =>
        {
            if (!Native.OpenClipboard(source)) throw Native.Error("Open restored GDI bitmap");
            try
            {
                var restored = Native.GetClipboardData(2);
                Check(restored != 0 && GetObjectType(restored) == 7, "restored actual HBITMAP handle");
                using var image = Image.FromHbitmap(restored);
                Check(image.GetPixel(1, 2).ToArgb() == System.Drawing.Color.OrangeRed.ToArgb(),
                    "GDI bitmap pixel preserved");
            }
            finally { Native.CloseClipboard(); }
        });

        var format = Native.RegisterClipboardFormat("ClipPlus flat OLE synthetic fixture");
        // Use a complete deterministic binary representation, not a
        // string with an ambiguous allocator-aligned tail.
        var bytes = Enumerable.Range(1, 64).Select(value => (byte)value).ToArray();
        var equivalent = new FixtureDataObject(format, bytes, TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM);
        SetOleClipboard(equivalent);
        // Flush through the actual OLE platform, not through ClipPlus. The
        // resulting static data object must retain the advertised flat
        // alternatives and expose a real, materialized native representation.
        Retry(() =>
        {
            var hr = OleFlushClipboard();
            if (hr == unchecked((int)0x800401D0))
                throw new Win32Exception(170, "OLE clipboard busy during fixture flush");
            Marshal.ThrowExceptionForHR(hr);
        });
        var originalNative = ReadNative(source, format);
        Check(originalNative.Take(bytes.Length).SequenceEqual(bytes) &&
            originalNative.Skip(bytes.Length).All(value => value == 0),
            "OLE fixture independently materializes complete native data");
        Marshal.ThrowExceptionForHR(Native.OleGetClipboard(out var originalOle));
        try
        {
            var enumeration = originalOle.EnumFormatEtc(DATADIR.DATADIR_GET);
            try
            {
                var entry = new FORMATETC[1];
                var fetched = new int[1];
                TYMED advertised = 0;
                while (enumeration.Next(1, entry, fetched) == 0)
                {
                    if ((ushort)entry[0].cfFormat == format) advertised |= entry[0].tymed;
                    if (entry[0].ptd != IntPtr.Zero) Marshal.FreeCoTaskMem(entry[0].ptd);
                }
                Console.WriteLine($"OLE static fixture: advertised={advertised}, native bytes={originalNative.Length}");
                Check((advertised & (TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM)) ==
                    (TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM),
                    "static OLE fixture actually advertises equivalent multi-medium data");
            }
            finally { if (Marshal.IsComObject(enumeration)) Marshal.ReleaseComObject(enumeration); }
        }
        finally { if (Marshal.IsComObject(originalOle)) Marshal.ReleaseComObject(originalOle); }
        Begin();
        Restore();
        Check(ReadNative(source, format).SequenceEqual(originalNative),
            "equivalent flat OLE multi-medium native bytes restored exactly");
        Marshal.ThrowExceptionForHR(Native.OleGetClipboard(out var restoredOle));
        try
        {
            var request = FixtureDataObject.Format(format, TYMED.TYMED_ISTREAM);
            restoredOle.GetData(ref request, out var medium);
            try
            {
                var obj = Marshal.GetObjectForIUnknown(medium.unionmember);
                try
                {
                    var stream = (IStream)obj;
                    stream.Seek(0, 0, IntPtr.Zero);
                    stream.Stat(out var stat, 1);
                    Check(stat.cbSize == bytes.Length, "restored flat OLE IStream length agrees");
                    var buffer = new byte[bytes.Length];
                    stream.Read(buffer, buffer.Length, IntPtr.Zero);
                    Check(buffer.SequenceEqual(bytes), "restored flat OLE IStream bytes agree");
                }
                finally { if (Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
            }
            finally { Native.ReleaseStgMedium(ref medium); }
        }
        finally { if (Marshal.IsComObject(restoredOle)) Marshal.ReleaseComObject(restoredOle); }

        foreach (var fixture in new[]
        {
            new FixtureDataObject(format, bytes, TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM, differingStream: true),
            new FixtureDataObject(Native.RegisterClipboardFormat("FileContents"), bytes, TYMED.TYMED_HGLOBAL, index: 0),
            new FixtureDataObject(format, bytes, TYMED.TYMED_ISTREAM)
        })
        {
            SetOleClipboard(fixture);
            var owner = Native.GetClipboardOwner();
            try
            {
                Begin();
                throw new InvalidOperationException("Non-reconstructable OLE transfer accepted.");
            }
            catch (ClipboardPreservationException) { }
            Check(!clipboard.PreservationPending && Native.GetClipboardOwner() == owner,
                "non-equivalent, indexed or stream-only OLE transfer left untouched");
        }
        GC.KeepAlive(equivalent);
    }

    // Native OLE fixture offers equivalent or intentionally distinct flat
    // media without deserializing any managed clipboard object.
    [ComVisible(true)]
    private sealed class FixtureDataObject(uint id, byte[] bytes, TYMED media, int index = -1,
        bool differingStream = false) : OleDataObject
    {
        internal static FORMATETC Format(uint id, TYMED medium, int index = -1) => new()
        {
            cfFormat = unchecked((short)id), dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = index, tymed = medium, ptd = IntPtr.Zero
        };

        public int QueryGetData(ref FORMATETC format) =>
            (ushort)format.cfFormat == id && format.lindex == index && (format.tymed & media) != 0 ? 0 : unchecked((int)0x80040064);

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            Marshal.ThrowExceptionForHR(QueryGetData(ref format));
            var global = Native.GlobalAlloc(0x42, (nuint)bytes.Length);
            if (global == 0) throw Native.Error("Allocate OLE fixture");
            try
            {
                var pointer = Native.GlobalLock(global);
                if (pointer == 0) throw Native.Error("Lock OLE fixture");
                var asStream = (format.tymed & TYMED.TYMED_HGLOBAL) == 0;
                try
                {
                    Marshal.Copy(bytes, 0, pointer, bytes.Length);
                    if (asStream && differingStream) Marshal.WriteByte(pointer, 0, (byte)(bytes[0] ^ 0xFF));
                }
                finally { Native.GlobalUnlock(global); }
                if (asStream)
                {
                    Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(global, true, out var stream));
                    global = 0;
                    try
                    {
                        stream.SetSize(bytes.Length);
                        stream.Seek(0, 0, IntPtr.Zero);
                        medium = new STGMEDIUM { tymed = TYMED.TYMED_ISTREAM, unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IStream)) };
                    }
                    finally { if (Marshal.IsComObject(stream)) Marshal.ReleaseComObject(stream); }
                }
                else
                {
                    medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = global };
                    global = 0;
                }
            }
            finally { if (global != 0) Native.GlobalFree(global); }
        }
        public IEnumFORMATETC EnumFormatEtc(DATADIR direction) => direction == DATADIR.DATADIR_GET ?
            new FormatEnumerator(new[] { Format(id, media, index) }) : new FormatEnumerator(Array.Empty<FORMATETC>());
        public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output)
        { output = input; output.ptd = IntPtr.Zero; return 0x00040130; }
        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
        {
            Marshal.ThrowExceptionForHR(QueryGetData(ref format));
            if ((format.tymed & medium.tymed & media) == 0 || medium.unionmember == IntPtr.Zero)
                throw new COMException("Fixture medium mismatch", unchecked((int)0x80040069));
            if (medium.tymed == TYMED.TYMED_HGLOBAL)
            {
                if (Native.GlobalSize(medium.unionmember) < (nuint)bytes.Length)
                    throw new COMException("Fixture global storage too small", unchecked((int)0x80030070));
                var pointer = Native.GlobalLock(medium.unionmember);
                if (pointer == 0) throw Native.Error("Lock provided fixture global");
                try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
                finally { Native.GlobalUnlock(medium.unionmember); }
                return;
            }
            if (medium.tymed == TYMED.TYMED_ISTREAM)
            {
                var obj = Marshal.GetObjectForIUnknown(medium.unionmember);
                try
                {
                    var stream = (IStream)obj;
                    var content = (byte[])bytes.Clone();
                    if (differingStream) content[0] ^= 0xFF;
                    stream.Seek(0, 0, IntPtr.Zero);
                    stream.Write(content, content.Length, IntPtr.Zero);
                    stream.SetSize(content.Length);
                    stream.Seek(0, 0, IntPtr.Zero);
                }
                finally { if (Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
                return;
            }
            throw NotImplemented();
        }
        public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) => throw NotImplemented();
        public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection)
        { connection = 0; return unchecked((int)0x80040003); }
        public void DUnadvise(int connection) => throw NotImplemented();
        public int EnumDAdvise(out IEnumSTATDATA enumerator)
        { enumerator = null!; return unchecked((int)0x80040003); }
        private static COMException NotImplemented() => new("Fixture operation unsupported", unchecked((int)0x80004001));
    }

    [ComVisible(true)]
    private sealed class FormatEnumerator(FORMATETC[] values, int position = 0) : IEnumFORMATETC
    {
        private int _position = position;
        public int Next(int count, FORMATETC[] formats, int[] fetched)
        {
            var n = 0;
            while (n < count && _position < values.Length) formats[n++] = values[_position++];
            if (fetched is not null && fetched.Length > 0) fetched[0] = n;
            return n == count ? 0 : 1;
        }
        public int Skip(int count)
        {
            var skipped = Math.Min(count, values.Length - _position);
            _position += skipped;
            return skipped == count ? 0 : 1;
        }
        public int Reset() { _position = 0; return 0; }
        public void Clone(out IEnumFORMATETC copy) => copy = new FormatEnumerator(values, _position);
    }
}

using System.Text;
using System.Windows.Interop;
using ClipPlus;
using ClipPlus.Core;

internal static partial class Program
{
    private static void VerifyNativeClipboard(HwndSource first, HwndSource second,
        WindowsClipboard sender, WindowsClipboard receiver, Func<int> notifications)
    {
        var text = "ClipPlus synthetic Unicode: سلام 🧪";
        var fragment = "<html><body><!--StartFragment--><b>ClipPlus</b><!--EndFragment--></body></html>";
        var headerTemplate = "Version:1.0\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        var headerSize = Encoding.UTF8.GetByteCount(string.Format(headerTemplate, 0, 0, 0, 0));
        var startFragment = headerSize + fragment.IndexOf("<b>", StringComparison.Ordinal);
        var endFragment = headerSize + fragment.IndexOf("<!--EndFragment-->", StringComparison.Ordinal);
        var html = Encoding.UTF8.GetBytes(string.Format(headerTemplate, headerSize,
            headerSize + Encoding.UTF8.GetByteCount(fragment), startFragment, endFragment) + fragment + "\0");
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGOwbz3wHwAFDwKEY5hFdAAAAABJRU5ErkJggg==");
        var payload = new ClipPayload(new Dictionary<ClipFormat, byte[]>
        {
            [ClipFormat.UnicodeText] = Encoding.Unicode.GetBytes(text + "\0"),
            [ClipFormat.Html] = html,
            [ClipFormat.Png] = png,
            [ClipFormat.NoCloudUpload] = new byte[4]
        });
        Retry(() => sender.Restore(payload));
        PumpUntil(() => notifications() > 0);
        Check(notifications() > 0, "WM_CLIPBOARDUPDATE was delivered");
        ClipPayload? captured = null;
        Retry(() => captured = receiver.Capture().Payload);
        Check(captured is not null && captured.Text == text, "Unicode clipboard round trip");
        Check(captured!.Formats[ClipFormat.Html].SequenceEqual(html), "HTML bytes preserved");
        Check(captured.Formats[ClipFormat.Png].AsSpan(0, png.Length).SequenceEqual(png), "PNG bytes preserved");
        Check(captured.Formats[ClipFormat.NoCloudUpload].SequenceEqual(new byte[4]), "cloud exclusion preserved");
        Check(ImagePreview.Decode(captured) is not null, "image preview decoded");

        var cloudFormat = Native.RegisterClipboardFormat("CanUploadToCloudClipboard");
        foreach (var failAt in new[] { 1, 3 })
        {
            var published = new List<uint>();
            try
            {
                Retry(() => sender.Restore(payload, (format, memory) =>
                {
                    published.Add(format);
                    return published.Count == failAt ? IntPtr.Zero : Native.SetClipboardData(format, memory);
                }));
                throw new InvalidOperationException("Injected clipboard publication failure was ignored.");
            }
            catch (ClipboardRestoreException) { }
            Check(published.Count == failAt && published[0] == cloudFormat,
                $"privacy marker precedes all content (failure at write {failAt})");
            Check(!Native.IsClipboardFormatAvailable(13) &&
                  !Native.IsClipboardFormatAvailable(Native.RegisterClipboardFormat("HTML Format")) &&
                  !Native.IsClipboardFormatAvailable(Native.RegisterClipboardFormat("PNG")),
                $"failed restoration cleared partial content (write {failAt})");
        }


        Retry(() => receiver.Restore(payload));
        Retry(() => captured = receiver.Capture().Payload);
        Check(captured is null, "self-written clipboard is not recaptured");

        foreach (var marker in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "Clipboard Viewer Ignore" })
        {
            Retry(() => sender.Restore(ClipPayload.FromText("synthetic private clipboard")));
            Retry(() => AddMarker(first.Handle, marker));
            Retry(() => captured = receiver.Capture().Payload);
            Check(captured is null, $"privacy marker ignored: {marker}");
        }

        VerifyClipboardPreservation(first.Handle, second, sender, receiver, payload);
    }

    private static void AddMarker(nint owner, string name)
    {
        var format = Native.RegisterClipboardFormat(name);
        if (format == 0) throw Native.Error("Register privacy marker");
        if (!Native.OpenClipboard(owner)) throw Native.Error("Open marker clipboard");
        nint handle = 0;
        try
        {
            handle = Native.GlobalAlloc(0x0042, 4);
            if (handle == 0) throw Native.Error("Allocate privacy marker");
            if (Native.SetClipboardData(format, handle) == 0) throw Native.Error("Set privacy marker");
            handle = 0;
        }
        finally
        {
            Native.CloseClipboard();
            if (handle != 0) Native.GlobalFree(handle);
        }
    }
}

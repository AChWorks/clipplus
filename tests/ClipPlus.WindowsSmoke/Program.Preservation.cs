using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using ClipPlus;
using ClipPlus.Core;

internal static partial class Program
{
    private static void VerifyClipboardPreservation(nint source, HwndSource owner,
        WindowsClipboard sender, WindowsClipboard clipboard, ClipPayload rich)
    {
        var targetProcess = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        var selected = ClipPayload.FromText("synthetic history selection");
        var format = Native.RegisterClipboardFormat("ClipPlus synthetic custom clipboard format");
        var privateFormat = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
        var originalBytes = new byte[] { 17, 13, 4, 9 };
        var hook = new HwndSourceHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            if (message == Native.WmRenderFormat) handled = clipboard.RenderTemporaryFormat((uint)wParam);
            return IntPtr.Zero;
        });
        owner.AddHook(hook);
        try
        {
            Retry(() => sender.Restore(rich));
            Retry(() => AddNativeFormat(source, format, originalBytes));
            Retry(() => AddNativeFormat(source, privateFormat, new byte[4]));
            Check(clipboard.Capture().Payload is null, "excluded original not captured as history");
            Begin();
            Check(clipboard.TemporaryClipboardCurrent, "temporary clipboard owner and sequence recorded");
            clipboard.MarkPasteSent();
            Check(ReadText(source) == selected.Text, "native reader received selected delayed payload");
            Check(clipboard.LastPasteRead != 0, "native render observed after input boundary");
            Check(clipboard.Capture().Payload is null, "temporary payload not captured");
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "original restoration after selected read"));
            Check(ReadText(source) == rich.Text, "previous Unicode restored");
            Check(ReadNative(source, format).Take(originalBytes.Length).SequenceEqual(originalBytes), "custom native bytes restored");
            Check(ReadNative(source, Native.RegisterClipboardFormat("HTML Format")).Take(rich.Formats[ClipFormat.Html].Length)
                .SequenceEqual(rich.Formats[ClipFormat.Html]), "previous HTML restored");
            Check(ReadNative(source, Native.RegisterClipboardFormat("PNG")).Take(rich.Formats[ClipFormat.Png].Length)
                .SequenceEqual(rich.Formats[ClipFormat.Png]), "previous PNG restored");
            Check(Native.IsClipboardFormatAvailable(privateFormat) &&
                ReadNative(source, Native.RegisterClipboardFormat("CanUploadToCloudClipboard")).Take(4).SequenceEqual(new byte[4]),
                "original privacy markers restored");

            // External Copy must win even if our restoration is pending.
            Retry(() => sender.Restore(ClipPayload.FromText("old original")));
            Begin();
            clipboard.MarkPasteSent();
            Retry(() => sender.Restore(ClipPayload.FromText("new original")));
            Check(!clipboard.RestorePreservedClipboard() && !clipboard.PreservationPending &&
                ReadText(source) == "new original", "new external Copy wins over pending restoration");

            // Fail before any temporary payload can be exposed.
            Retry(() => sender.Restore(ClipPayload.FromText("rollback original")));
            try
            {
                Retry(() => clipboard.BeginPreservedPaste(selected, targetProcess, () => true, (_, _) => 0));
                throw new InvalidOperationException("Injected temporary publication failure ignored.");
            }
            catch (Win32Exception) { }
            Check(!clipboard.PreservationPending && ReadText(source) == "rollback original",
                "temporary publication failure rolls back original");

            Begin();
            var writes = 0;
            try
            {
                Retry(() => clipboard.RestorePreservedClipboard((id, handle) =>
                    ++writes == 2 ? 0 : Native.SetClipboardData(id, handle)));
                throw new InvalidOperationException("Injected original restoration failure ignored.");
            }
            catch (Win32Exception) { }
            Check(clipboard.PreservationPending, "failed original restore retains complete recovery snapshot");
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "retry restores complete original"));
            Check(ReadText(source) == "rollback original", "original survives partial publication failure");

            // Clipboard contention must not mutate or lose the snapshot.
            Begin();
            Check(Native.OpenClipboard(source), "hold clipboard for preservation contention");
            try
            {
                try
                {
                    clipboard.RestorePreservedClipboard();
                    throw new InvalidOperationException("Expected clipboard contention.");
                }
                catch (Win32Exception) { }
                Check(clipboard.PreservationPending, "busy clipboard retains original recovery state");
            }
            finally { Native.CloseClipboard(); }
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "recovery after clipboard contention"));

            // Empty is a real original state, not a missing history item.
            Retry(() =>
            {
                if (!Native.OpenClipboard(source)) throw Native.Error("Open empty test clipboard");
                try { if (!Native.EmptyClipboard()) throw Native.Error("Empty test clipboard"); }
                finally { Native.CloseClipboard(); }
            });
            Begin();
            clipboard.MarkPasteSent();
            Check(ReadText(source) == selected.Text, "selected clip available with empty original");
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "empty original restored"));
            Check(!Native.IsClipboardFormatAvailable(13), "empty clipboard remains empty");

            Retry(() => sender.Restore(ClipPayload.FromText("cut fixture")));
            Retry(() => AddNativeFormat(source, Native.RegisterClipboardFormat("Preferred DropEffect"), BitConverter.GetBytes(2)));
            var sequence = clipboard.Sequence;
            try { clipboard.BeginPreservedPaste(selected, targetProcess, () => true); throw new InvalidOperationException("Cut should not be replaced."); }
            catch (ClipboardPreservationException) { }
            Check(!clipboard.PreservationPending && clipboard.Sequence == sequence &&
                ReadText(source) == "cut fixture", "live cut is rejected without replacing original");

            // A normal WPF/OLE copy must be preserved without retaining an
            // old live source pointer. Include an extra registered format.
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, "OLE original");
            Retry(() => Clipboard.SetDataObject(data, true));
            Begin();
            clipboard.MarkPasteSent();
            Check(ReadText(source) == selected.Text, "selected clip pasted over OLE original");
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "restore static OLE copy"));
            Check(ReadText(source) == "OLE original", "OLE Unicode available through native clipboard after restore");
            Retry(() => sender.Restore(ClipPayload.FromText("normal smoke continuation")));
        }
        finally
        {
            if (clipboard.PreservationPending) Retry(() => clipboard.RestorePreservedClipboard());
            owner.RemoveHook(hook);
        }

        void Begin() => Retry(() => Check(clipboard.BeginPreservedPaste(selected, targetProcess, () => true),
            "native preserved-paste transaction prepared"));
    }

    private static string ReadText(nint owner) => Encoding.Unicode.GetString(ReadNative(owner, 13)).TrimEnd('\0');

    private static byte[] ReadNative(nint owner, uint format)
    {
        byte[]? result = null;
        Retry(() =>
        {
            if (!Native.OpenClipboard(owner)) throw Native.Error("Open test reader clipboard");
            try
            {
                var handle = Native.GetClipboardData(format);
                if (handle == 0) throw Native.Error("Read synthetic format");
                var pointer = Native.GlobalLock(handle);
                if (pointer == 0) throw Native.Error("Lock synthetic format");
                try
                {
                    result = new byte[checked((int)Native.GlobalSize(handle))];
                    Marshal.Copy(pointer, result, 0, result.Length);
                }
                finally { Native.GlobalUnlock(handle); }
            }
            finally { Native.CloseClipboard(); }
        });
        return result!;
    }

    private static void AddNativeFormat(nint owner, uint format, byte[] bytes)
    {
        if (!Native.OpenClipboard(owner)) throw Native.Error("Open test format clipboard");
        nint handle = 0;
        try
        {
            handle = Native.GlobalAlloc(0x42, (nuint)bytes.Length);
            if (handle == 0) throw Native.Error("Allocate test format");
            var pointer = Native.GlobalLock(handle);
            if (pointer == 0) throw Native.Error("Lock test format");
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { Native.GlobalUnlock(handle); }
            if (Native.SetClipboardData(format, handle) == 0) throw Native.Error("Publish test format");
            handle = 0;
        }
        finally
        {
            Native.CloseClipboard();
            if (handle != 0) Native.GlobalFree(handle);
        }
    }
}

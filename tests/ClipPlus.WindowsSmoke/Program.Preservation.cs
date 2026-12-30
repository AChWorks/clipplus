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
        ProbeClipboardGeneration(source, owner);
        var targetProcess = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        var selected = ClipPayload.FromText("synthetic history selection");
        var format = Native.RegisterClipboardFormat("ClipPlus synthetic custom clipboard format");
        var privateFormat = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
        var originalBytes = new byte[] { 17, 13, 4, 9 };
        Func<uint, nint, nint>? renderPublish = null;
        var hook = new HwndSourceHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            if (message == Native.WmRenderFormat) handled = clipboard.RenderTemporaryFormat((uint)wParam, renderPublish);
            return IntPtr.Zero;
        });
        owner.AddHook(hook);
        try
        {
            Retry(() => sender.Restore(rich));
            Retry(() => AddNativeFormat(source, format, originalBytes));
            Retry(() => AddNativeFormat(source, privateFormat, new byte[4]));
            Retry(() => Check(clipboard.Capture().Payload is null, "excluded original not captured as history"));
            Begin();
            Check(clipboard.TemporaryClipboardCurrent, "temporary clipboard owner and sequence recorded");
            clipboard.MarkPasteSent();
            Check(ReadText(source) == selected.Text, "native reader received selected delayed payload");
            Check(clipboard.LastPasteRead != 0, "native render observed after input boundary");
            Retry(() => Check(clipboard.Capture().Payload is null, "temporary payload not captured"));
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

            Retry(() => sender.Restore(ClipPayload.FromText("multi-format original")));
            Begin(rich);
            clipboard.MarkPasteSent();
            Check(ReadNative(source, Native.RegisterClipboardFormat("CanIncludeInClipboardHistory")).Take(4).SequenceEqual(new byte[4]) &&
                ReadNative(source, Native.RegisterClipboardFormat("CanUploadToCloudClipboard")).Take(4).SequenceEqual(new byte[4]) &&
                Native.IsClipboardFormatAvailable(privateFormat), "temporary clipboard excludes native history and cloud");
            Check(ReadText(source) == rich.Text &&
                ReadNative(source, Native.RegisterClipboardFormat("HTML Format")).Take(rich.Formats[ClipFormat.Html].Length)
                    .SequenceEqual(rich.Formats[ClipFormat.Html]) &&
                ReadNative(source, Native.RegisterClipboardFormat("PNG")).Take(rich.Formats[ClipFormat.Png].Length)
                    .SequenceEqual(rich.Formats[ClipFormat.Png]), "target consumes multiple actual delayed formats");
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "multi-format read restores original"));
            Check(ReadText(source) == "multi-format original", "multi-format original retained");

            // Same-owner mutation: append a format without EmptyClipboard,
            // then request delayed text, then recover. The renderer must not
            // absorb that external generation or discard unread HTML.
            Retry(() => sender.Restore(ClipPayload.FromText("same-owner original")));
            Begin(rich);
            clipboard.MarkPasteSent();
            var ownerBefore = Native.GetClipboardOwner();
            var sequenceBefore = clipboard.Sequence;
            Retry(() => AddNativeFormat(source, format, originalBytes));
            Check(Native.GetClipboardOwner() == ownerBefore &&
                clipboard.Sequence != sequenceBefore, "same-owner external append changed generation");
            Check(ReadText(source) == rich.Text, "delayed text remains available after external append");
            Retry(() => Check(!clipboard.RestorePreservedClipboard(), "same-owner change forbids original replacement"));
            Check(!clipboard.PreservationPending &&
                ReadNative(source, format).Take(originalBytes.Length).SequenceEqual(originalBytes),
                "same-owner external bytes survive subsequent delayed read and recovery");
            Check(ReadNative(source, Native.RegisterClipboardFormat("HTML Format")).Take(rich.Formats[ClipFormat.Html].Length)
                .SequenceEqual(rich.Formats[ClipFormat.Html]) &&
                ReadNative(source, Native.RegisterClipboardFormat("PNG")).Take(rich.Formats[ClipFormat.Png].Length)
                .SequenceEqual(rich.Formats[ClipFormat.Png]), "remaining advertised delayed formats materialized safely");

            // Same-owner replacement of an already advertised pending format
            // must not be overwritten while fulfilling another render.
            Retry(() => sender.Restore(ClipPayload.FromText("replacement original")));
            Begin(rich);
            var externalHtml = Encoding.UTF8.GetBytes("external replacement HTML\0");
            Retry(() => AddNativeFormat(source, Native.RegisterClipboardFormat("HTML Format"), externalHtml));
            Check(ReadText(source) == rich.Text, "unrelated delayed read after same-format replacement");
            Retry(() => Check(!clipboard.RestorePreservedClipboard(), "same-format replacement wins"));
            Check(ReadNative(source, Native.RegisterClipboardFormat("HTML Format")).Take(externalHtml.Length)
                .SequenceEqual(externalHtml), "external replacement remains byte-exact");

            // A failed actual WM_RENDERFORMAT is distinct from successful
            // input submission or initial registration.
            Retry(() => sender.Restore(ClipPayload.FromText("render failure original")));
            Begin();
            clipboard.MarkPasteSent();
            renderPublish = (_, _) => IntPtr.Zero;
            try
            {
                Retry(() => { if (!Native.OpenClipboard(source)) throw Native.Error("Open render failure fixture"); });
                try { Check(Native.GetClipboardData(13) == 0, "actual delayed publication failure reached native reader"); }
                finally { Native.CloseClipboard(); }
                Check(clipboard.RenderFailure is not null && clipboard.LastPasteRead == 0,
                    "delayed publication failure retained by transaction");
            }
            finally { renderPublish = null; }
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "restore original after actual render failure"));
            Check(ReadText(source) == "render failure original", "render failure recovers original");

            // A delayed source declines the first WM_RENDERFORMAT but can
            // deliver the same advertised format on the next request.
            var sourceWindow = HwndSource.FromHwnd(source)!;
            var requests = 0;
            var delayed = Native.RegisterClipboardFormat("ClipPlus deferred synthetic data");
            var memory = Native.GlobalAlloc(0x42, 8);
            if (memory == 0) throw Native.Error("Allocate delayed fixture");
            var deferred = new HwndSourceHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
            {
                if (message == Native.WmRenderFormat && (uint)wParam == delayed)
                {
                    handled = true;
                    Console.WriteLine($"Delayed fixture request {++requests}");
                    if (requests == 2 && Native.SetClipboardData(delayed, memory) != 0) memory = 0;
                }
                return IntPtr.Zero;
            });
            sourceWindow.AddHook(deferred);
            try
            {
                Retry(() => sender.Restore(rich));
                Retry(() =>
                {
                    if (!Native.OpenClipboard(source)) throw Native.Error("Open deferred fixture");
                    try { Native.SetClipboardData(delayed, 0); }
                    finally { Native.CloseClipboard(); }
                });
                Check(Native.IsClipboardFormatAvailable(delayed), "deferred format advertised");
                var reachedPublish = false;
                var budget = new WindowsClipboard.PasteRetryBudget();
                Check(!clipboard.TryBeginPreservedPaste(selected, targetProcess, () => reachedPublish = true,
                    0, budget) && !reachedPublish && !clipboard.PreservationPending &&
                    requests == 1 && Native.GetClipboardOwner() == source && ReadText(source) == rich.Text,
                    "incomplete snapshot released without publication or owner change");
                // The next attempt has a complete snapshot, but the target
                // has changed. It still must not publish the selected clip.
                Check(!clipboard.TryBeginPreservedPaste(selected, targetProcess, () => false, 1,
                    budget) && !clipboard.PreservationPending &&
                    Native.GetClipboardOwner() == source && ReadText(source) == rich.Text,
                    "focus loss during delayed retry leaves the source intact");
                Begin();
                Check(requests == 2 && memory == 0, "source recovered on second render request");
                clipboard.MarkPasteSent();
                Check(ReadText(source) == selected.Text, "selection over delayed original");
                Retry(() => Check(clipboard.RestorePreservedClipboard(), "delayed original restored"));
                Check(ReadText(source) == rich.Text && ReadNative(source, delayed).SequenceEqual(new byte[8]),
                    "both delayed and ordinary representations restored");
            }
            finally
            {
                sourceWindow.RemoveHook(deferred);
                if (memory != 0) Native.GlobalFree(memory);
            }

            // Explicitly supplied ANSI can fail independently of Unicode.
            // It must never be mistaken for an implicit conversion.
            Retry(() => sender.Restore(ClipPayload.FromText("explicit Unicode original")));
            Retry(() => { if (!Native.OpenClipboard(source)) throw Native.Error("Open unavailable format fixture"); });
            try
            {
                Native.SetLastError(0);
                Native.SetClipboardData(1, 0); // source has no render handler
                Check(Native.IsClipboardFormatAvailable(1), "explicit unavailable ANSI advertised");
            }
            finally { Native.CloseClipboard(); }
            var unavailableOwner = Native.GetClipboardOwner();
            try
            {
                clipboard.TryBeginPreservedPaste(selected, targetProcess, () => true,
                    WindowsClipboard.PasteRetries, new WindowsClipboard.PasteRetryBudget());
                throw new InvalidOperationException("Failed explicit format was silently dropped or retried indefinitely.");
            }
            catch (ClipboardPreservationException ex)
            {
                Check(ex.Reason == PreservationFailure.NativeRead && ex.Format == 1 &&
                    ex.Diagnostic.StartsWith("reason=NativeRead format=1 native=0x", StringComparison.Ordinal),
                    "persistent read failure reports only category, format and native code");
            }
            Check(!clipboard.PreservationPending && Native.GetClipboardOwner() == unavailableOwner &&
                ReadText(source) == "explicit Unicode original", "unavailable alternate representation leaves original intact");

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
            Retry(() => { if (!Native.OpenClipboard(source)) throw Native.Error("Hold clipboard for preservation contention"); });
            Check(true, "hold clipboard for preservation contention");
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
            try
            {
                clipboard.TryBeginPreservedPaste(selected, targetProcess, () => true, 0, new WindowsClipboard.PasteRetryBudget());
                throw new InvalidOperationException("Cut should not be replaced or retried.");
            }
            catch (ClipboardPreservationException ex)
            {
                Check(!ex.Retryable && ex.Reason == PreservationFailure.Cut &&
                    ex.Format == Native.RegisterClipboardFormat("Preferred DropEffect"), "Cut is terminal and identified");
            }
            Check(!clipboard.PreservationPending && clipboard.Sequence == sequence &&
                ReadText(source) == "cut fixture", "live cut is rejected without replacing original");

            Retry(() => sender.Restore(ClipPayload.FromText("owner display fixture")));
            Retry(() => { if (!Native.OpenClipboard(source)) throw Native.Error("Open owner-display fixture"); });
            try
            {
                Native.SetClipboardData(0x80, 0);
                Check(Native.IsClipboardFormatAvailable(0x80), "owner-display format advertised");
            }
            finally { Native.CloseClipboard(); }
            try { Begin(); throw new InvalidOperationException("Owner display should not be replaced."); }
            catch (ClipboardPreservationException) { }
            Check(!clipboard.PreservationPending && ReadText(source) == "owner display fixture",
                "unsupported native owner-display content not replaced");

            // Native image formats have their own automatic close-time
            // conversion aliases; verify the prediction on a real DIB.
            var dib = new byte[44];
            BitConverter.GetBytes(40).CopyTo(dib, 0);
            BitConverter.GetBytes(1).CopyTo(dib, 4);
            BitConverter.GetBytes(1).CopyTo(dib, 8);
            BitConverter.GetBytes((ushort)1).CopyTo(dib, 12);
            BitConverter.GetBytes((ushort)24).CopyTo(dib, 14);
            BitConverter.GetBytes(4).CopyTo(dib, 20);
            dib[40] = 0x77;
            dib[41] = 0x55;
            dib[42] = 0x33;
            var imageChoice = new ClipPayload(new Dictionary<ClipFormat, byte[]> { [ClipFormat.Dib] = dib });
            Retry(() => sender.Restore(ClipPayload.FromText("DIB selection original")));
            Begin(imageChoice);
            Retry(() =>
            {
                if (!Native.OpenClipboard(source)) throw Native.Error("Inspect DIB clipboard inventory");
                try
                {
                    var ids = new List<uint>();
                    for (uint id = Native.EnumClipboardFormats(0); id != 0; id = Native.EnumClipboardFormats(id))
                        ids.Add(id);
                    Console.WriteLine($"GENERATION DIB closed: seq={clipboard.Sequence}, current={clipboard.TemporaryClipboardCurrent}, formats={string.Join(",", ids)}");
                }
                finally { Native.CloseClipboard(); }
            });
            Check(clipboard.TemporaryClipboardCurrent, "DIB close synthesis generation expected");
            clipboard.MarkPasteSent();
            Check(ReadNative(source, 8).Take(dib.Length).SequenceEqual(dib), "native delayed DIB selection received");
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "DIB selection restores original"));
            Check(ReadText(source) == "DIB selection original", "DIB selection retains original text");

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
            VerifyPreservationMedia(source, clipboard, selected, targetProcess);
            Retry(() => sender.Restore(ClipPayload.FromText("normal smoke continuation")));
        }
        finally
        {
            if (clipboard.PreservationPending) Retry(() => clipboard.RestorePreservedClipboard());
            owner.RemoveHook(hook);
        }

        void Begin(ClipPayload? choice = null) => Retry(() =>
        {
            var budget = new WindowsClipboard.PasteRetryBudget();
            for (var attempt = 0; ; attempt++)
            {
                if (clipboard.TryBeginPreservedPaste(choice ?? selected, targetProcess, () => true, attempt, budget)) break;
                if (attempt >= WindowsClipboard.PasteRetries) throw new InvalidOperationException("Preservation snapshot did not stabilize.");
            }
            Check(true, "native preserved-paste transaction prepared");
        });
    }

    private static void ProbeClipboardGeneration(nint reader, HwndSource owner)
    {
        var immediate = Native.RegisterClipboardFormat("ClipPlus generation marker fixture");
        var appended = Native.RegisterClipboardFormat("ClipPlus generation append fixture");
        nint Handle(byte[] bytes)
        {
            var h = Native.GlobalAlloc(0x42, (nuint)bytes.Length);
            if (h == 0) throw Native.Error("Generation probe allocation");
            var p = Native.GlobalLock(h);
            if (p == 0) throw Native.Error("Generation probe lock");
            try { Marshal.Copy(bytes, 0, p, bytes.Length); }
            finally { Native.GlobalUnlock(h); }
            return h;
        }
        void Trace(string stage, bool locked = false)
        {
            var ids = new List<uint>();
            if (locked)
                for (uint id = Native.EnumClipboardFormats(0); id != 0; id = Native.EnumClipboardFormats(id))
                    ids.Add(id);
            Console.WriteLine($"GENERATION {stage}: seq={Native.GetClipboardSequenceNumber()}, formats={string.Join(",", ids)}");
        }
        var hook = new HwndSourceHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            if (message == Native.WmRenderFormat && (uint)wParam == 13)
            {
                Trace("render enter");
                var h = Handle(Encoding.Unicode.GetBytes("generation fixture\0"));
                if (Native.SetClipboardData(13, h) == 0)
                {
                    Native.GlobalFree(h);
                    throw Native.Error("Generation render publication");
                }
                Trace("render exit");
                handled = true;
            }
            return IntPtr.Zero;
        });
        owner.AddHook(hook);
        try
        {
            Retry(() =>
            {
                if (!Native.OpenClipboard(owner.Handle)) throw Native.Error("Generation probe open");
                try
                {
                    Trace("opened", true);
                    if (!Native.EmptyClipboard()) throw Native.Error("Generation probe empty");
                    Trace("emptied", true);
                    var h = Handle(new byte[4]);
                    if (Native.SetClipboardData(immediate, h) == 0) throw Native.Error("Generation immediate publish");
                    Trace("immediate published", true);
                    Native.SetClipboardData(13, 0);
                    Trace("delayed registered", true);
                }
                finally { Native.CloseClipboard(); }
                Trace("publication closed");
            });
            Retry(() =>
            {
                if (!Native.OpenClipboard(reader)) throw Native.Error("Generation reader open");
                try
                {
                    Trace("reader opened", true);
                    Check(Native.GetClipboardData(13) != 0, "generation probe delayed read");
                    Trace("reader received", true);
                    Check(Native.GetClipboardData(1) != 0, "generation probe synthesized read");
                    Trace("reader synthesized", true);
                }
                finally { Native.CloseClipboard(); }
                Trace("reader closed");
            });
            Retry(() => AddNativeFormat(reader, appended, new byte[4]));
            Trace("same-owner append closed");
            Retry(() =>
            {
                if (!Native.OpenClipboard(reader)) throw Native.Error("Generation append read");
                try { Trace("same-owner append observed", true); }
                finally { Native.CloseClipboard(); }
            });
        }
        finally { owner.RemoveHook(hook); }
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

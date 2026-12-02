using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipPlus;

internal static partial class Program
{
    // This test intentionally changes the real clipboard. Run only on an
    // isolated test desktop with no real user data, never on a live machine.
    [STAThread]
    private static int Main(string[] args)
    {
        if (!args.Contains("--isolated-desktop"))
        {
            Console.Error.WriteLine("Refusing to replace the clipboard without --isolated-desktop.");
            return 2;
        }
        if (!Environment.UserInteractive || Process.GetCurrentProcess().SessionId == 0)
        {
            Console.Error.WriteLine("Interactive Windows session required for this smoke test.");
            return 2;
        }

        if (args.Contains("--empty-fixture-clipboard")) return EmptyFixtureClipboard();
        if (args.Contains("--snapshot-state"))
            return InstalledFlow.SnapshotState(args);
        if (args.Contains("--quick-target")) return InstalledFlow.RunQuickTarget(args);
        if (args.Contains("--installed-flow"))
            return InstalledFlow.Run(args);

        if (args.Contains("--seed-profile") || args.Contains("--snapshot-profile")) return ProfileFixture(args);
        if (args.Contains("--popup-benchmark")) return PopupBenchmark();
        var suite = "all";
        var suiteIndex = Array.IndexOf(args, "--native-suite");
        if (suiteIndex >= 0)
        {
            if (suiteIndex + 1 == args.Length ||
                !new[] { "all", "clipboard", "ui", "notices" }.Contains(args[suiteIndex + 1]))
            {
                Console.Error.WriteLine("Expected --native-suite all|clipboard|ui|notices.");
                return 2;
            }
            suite = args[suiteIndex + 1];
        }
        if (suite == "notices")
        {
            VerifyNotices();
            return 0;
        }

        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var first = new HwndSource(new HwndSourceParameters("ClipPlus smoke sender") { WindowStyle = 0 });
        using var second = new HwndSource(new HwndSourceParameters("ClipPlus smoke receiver") { WindowStyle = 0 });
        var sender = new WindowsClipboard(first.Handle);
        var receiver = new WindowsClipboard(second.Handle);
        var notifications = 0;
        var shortcutRequests = 0;
        int? shortcutFault = null;
        second.AddHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            if (message == Native.WmClipboardUpdate) { notifications++; handled = true; }
            if (message == Native.WmOpenPopup) { shortcutRequests++; handled = true; }
            if (message == Native.WmShortcutFault) { shortcutFault = (int)wParam; handled = true; }
            return IntPtr.Zero;
        });
        if (!Native.AddClipboardFormatListener(second.Handle)) throw Native.Error("Smoke clipboard listener");
        try
        {
            if (suite is "all" or "clipboard")
                VerifyNativeClipboard(first, second, sender, receiver, () => notifications);
            if (suite == "clipboard") return 0;

            VerifyUi(second, sender, receiver, () => shortcutRequests, () => shortcutFault);
            if (suite == "all") VerifyNotices();
            return 0;
        }
        finally
        {
            Native.RemoveClipboardFormatListener(second.Handle);
            // The runner is isolated and the clipboard holds only test data.
            if (Native.OpenClipboard(first.Handle))
            {
                try { Native.EmptyClipboard(); }
                finally { Native.CloseClipboard(); }
            }
            application.Shutdown();
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException($"FAIL: {name}");
        Console.WriteLine($"PASS: {name}");
    }

    private static void Retry(Action operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { operation(); return; }
            catch (Win32Exception error) when (WindowsClipboard.IsBusy(error) && attempt < 8) { Thread.Sleep(50); }
        }
    }

    private static void PumpUntil(Func<bool> done, TimeSpan? timeout = null)
    {
        if (done()) return;
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(3));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        timer.Tick += (_, _) =>
        {
            if (done() || DateTime.UtcNow >= deadline) { timer.Stop(); frame.Continue = false; }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}

using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using ClipPlus;
using ClipPlus.Core;
using Microsoft.Data.Sqlite;

internal static partial class InstalledFlow
{
    private const string PreserveMenu = "Preserve clipboard after paste";

    private static string ClipboardHistoryIdentity(string database)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, fingerprint, touched FROM clips ORDER BY id";
        using var reader = command.ExecuteReader();
        var entries = new List<string>();
        while (reader.Read()) entries.Add($"{reader.GetInt64(0)}:{reader.GetString(1)}:{reader.GetInt64(2)}");
        return string.Join("|", entries);
    }

    private static AutomationElement? ShellControl(Func<AutomationElement, bool> predicate)
    {
        // Only the notification-area roots, not an exhaustive desktop search.
        var roots = AutomationElement.RootElement.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
        foreach (AutomationElement root in roots)
        {
            try
            {
                var name = root.Current.ClassName;
                if (name != "Shell_TrayWnd" && name != "Shell_SecondaryTrayWnd" &&
                    name != "NotifyIconOverflowWindow" && name != "TopLevelWindowForOverflowXamlIsland" &&
                    name != "Windows.UI.Core.CoreWindow" && name != "TrayNotifyWnd") continue;
                foreach (AutomationElement item in root.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition))
                    if (!item.Current.IsOffscreen && !item.Current.BoundingRectangle.IsEmpty && predicate(item) &&
                        IsShellActionTarget(item))
                        return item;
            }
            catch (ElementNotAvailableException) { }
        }
        return null;
    }

    private static bool IsShellActionTarget(AutomationElement item)
    {
        // The visible tooltip can expose the exact notification name as a
        // TextBlock, even though its own ControlType is not ToolTip. Select
        // the actionable icon/chevron, never the text or a tooltip subtree.
        var info = item.Current;
        if (info.ControlType == ControlType.Text || info.ControlType == ControlType.ToolTip) return false;
        var id = info.AutomationId;
        if (info.ControlType != ControlType.Button && id != "NotifyItemIcon" &&
            id.IndexOf("OverflowButton", StringComparison.OrdinalIgnoreCase) < 0 &&
            !item.TryGetCurrentPattern(InvokePattern.Pattern, out _)) return false;
        for (var node = item; node is not null; node = TreeWalker.RawViewWalker.GetParent(node))
        {
            var current = node.Current;
            if (current.ControlType == ControlType.ToolTip ||
                current.ClassName.IndexOf("ToolTip", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        }
        return true;
    }

    private static AutomationElement? TrayMenuItem(int processId, string name)
    {
        // WinForms menu windows may be nested in an owned UIA subtree.
        // Match both item name and the real installed app process.
        var roots = AutomationElement.RootElement.FindAll(TreeScope.Children,
            System.Windows.Automation.Condition.TrueCondition);
        var condition = new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
            new PropertyCondition(AutomationElement.ProcessIdProperty, processId));
        foreach (AutomationElement root in roots)
        {
            try
            {
                var item = root.FindFirst(TreeScope.Subtree, condition);
                if (item is not null && !item.Current.IsOffscreen) return item;
            }
            catch (ElementNotAvailableException) { }
        }
        return null;
    }

    private static AutomationElement OpenTrayMenu(nint popup, string itemName)
    {
        Native.GetWindowThreadProcessId(popup, out var process);
        if (process == 0) throw new InvalidOperationException("ClipPlus tray owner unavailable.");
        AutomationElement? icon = null;
        bool IsNotificationIcon(AutomationElement item)
        {
            var name = item.Current.Name;
            if (item.Current.ControlType == ControlType.ToolTip ||
                !(name.Equals("ClipPlus", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOf("ClipPlus (", StringComparison.OrdinalIgnoreCase) >= 0)) return false;
            // A taskbar application button is not its notification icon.
            // A matching shortcut label alone is not a notification target.
            if (item.Current.AutomationId == "NotifyItemIcon") return true;
            for (var node = item; node is not null; node = TreeWalker.RawViewWalker.GetParent(node))
            {
                var identity = node.Current.ClassName + " " + node.Current.AutomationId + " " + node.Current.Name;
                if (identity.IndexOf("TrayNotify", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    identity.IndexOf("SystemTray", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    identity.IndexOf("Notification Area", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    identity.IndexOf("Overflow", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (node.Current.ClassName == "Shell_TrayWnd") break;
            }
            return false;
        }
        AutomationElement? FindIcon() => ShellControl(IsNotificationIcon);
        icon = FindIcon();
        if (icon is null)
        {
            var overflow = ShellControl(item =>
                item.Current.Name.IndexOf("hidden icons", StringComparison.OrdinalIgnoreCase) >= 0 ||
                item.Current.Name.Equals("Notification Chevron", StringComparison.OrdinalIgnoreCase) ||
                item.Current.AutomationId.IndexOf("OverflowButton", StringComparison.OrdinalIgnoreCase) >= 0);
            if (overflow is not null) PointerClick(overflow);
            try { Wait(() => (icon = FindIcon()) is not null, "actual ClipPlus notification icon accessible"); }
            catch (InvalidOperationException)
            {
                // Print only shell controls on the isolated synthetic desktop;
                // this diagnoses runner accessibility without app test hooks.
                Console.WriteLine("TRAY shell HWND=" + FindWindow("Shell_TrayWnd", null));
                foreach (AutomationElement root in AutomationElement.RootElement.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition))
                {
                    try
                    {
                        var cls = root.Current.ClassName;
                        Console.WriteLine($"TRAY root class={cls}, name={root.Current.Name}");
                        if (cls.IndexOf("Tray", StringComparison.OrdinalIgnoreCase) < 0 &&
                            cls.IndexOf("Overflow", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        foreach (AutomationElement item in root.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition))
                            Console.WriteLine($"TRAY item class={item.Current.ClassName}, name={item.Current.Name}, id={item.Current.AutomationId}, hidden={item.Current.IsOffscreen}");
                    }
                    catch (ElementNotAvailableException) { }
                }
                throw;
            }
        }
        var rect = icon!.Current.BoundingRectangle;
        Console.WriteLine($"TRAY selected class={icon.Current.ClassName}, type={icon.Current.ControlType.ProgrammaticName}, name={icon.Current.Name}, id={icon.Current.AutomationId}, bounds={rect}");
        if (!Native.SetCursorPos((int)(rect.Left + rect.Width / 2), (int)(rect.Top + rect.Height / 2)))
            throw Native.Error("Point to ClipPlus tray icon");
        Pump(TimeSpan.FromMilliseconds(70));
        SendMouse(0x0008); // right down
        Pump(TimeSpan.FromMilliseconds(60));
        SendMouse(0x0010); // right up
        AutomationElement? entry = null;
        try
        {
            Wait(() => (entry = TrayMenuItem((int)process, itemName)) is not null,
                "actual ClipPlus tray menu opened: " + itemName);
        }
        catch (InvalidOperationException)
        {
            foreach (AutomationElement root in AutomationElement.RootElement.FindAll(TreeScope.Children,
                System.Windows.Automation.Condition.TrueCondition))
            {
                try
                {
                    Console.WriteLine($"TRAY after right click root class={root.Current.ClassName}, name={root.Current.Name}, pid={root.Current.ProcessId}");
                    if (root.Current.ProcessId != process) continue;
                    foreach (AutomationElement item in root.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition))
                        Console.WriteLine($"TRAY app item class={item.Current.ClassName}, name={item.Current.Name}, hidden={item.Current.IsOffscreen}");
                }
                catch (ElementNotAvailableException) { }
            }
            throw;
        }
        return entry!;
    }

    private static void SetPreservationViaTray(nint popup, string settings, bool enabled)
    {
        var before = Preferences.Load(settings).PreserveClipboardAfterPaste;
        if (before == enabled) throw new InvalidOperationException("Tray fixture must exercise an actual transition.");
        var entry = OpenTrayMenu(popup, PreserveMenu);
        if (entry.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern))
        {
            var checkedState = ((TogglePattern)pattern).Current.ToggleState == ToggleState.On;
            if (checkedState != before) throw new InvalidOperationException("Tray check mark disagrees with persisted preference.");
        }
        PointerClick(entry);
        Wait(() => Preferences.Load(settings).PreserveClipboardAfterPaste == enabled,
            $"actual tray click persisted preservation={enabled}");
    }

    private static void VerifyDeferredPaste(nint popup, nint hwnd, TextBox editor, Shortcut shortcut,
        string selection, string previous)
    {
        // Drive the installed process, including its actual retry loop. This
        // custom format is never read by ordinary ClipPlus history capture.
        var window = HwndSource.FromHwnd(hwnd)!;
        var format = Native.RegisterClipboardFormat("ClipPlus installed delayed fixture");
        var requests = 0;
        var hook = new HwndSourceHook((nint handle, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            if (message == Native.WmRenderFormat && (uint)wParam == format)
            {
                handled = true;
                if (++requests == 2)
                {
                    var data = Native.GlobalAlloc(0x42, 8);
                    if (data != 0 && Native.SetClipboardData(format, data) == 0) Native.GlobalFree(data);
                }
            }
            return IntPtr.Zero;
        });
        window.AddHook(hook);
        try
        {
            editor.Clear();
            SendShortcut(shortcut);
            Wait(() => Native.GetForegroundWindow() == popup, "history opened for deferred paste");
            SetValue(QuickRequire(popup, "Search clipboard"), "Synthetic E2E title");
            Wait(() => Native.OpenClipboard(hwnd), "open original for delayed format");
            try { Native.SetClipboardData(format, 0); }
            finally { Native.CloseClipboard(); }
            if (requests != 0 || !Native.IsClipboardFormatAvailable(format))
                throw new InvalidOperationException("Delayed fixture was not pending before Enter.");
            SendKeys(KeyInput(0x0D), KeyInput(0x0D, true));
            Wait(() => Native.GetForegroundWindow() == hwnd && editor.Text == selection,
                "installed paste recovered automatically after a deferred read");
            WaitForNativeClipboard(hwnd, previous);
            if (requests != 2 || editor.Text != selection || !Native.IsClipboardFormatAvailable(format))
                throw new InvalidOperationException("Unexpected render count, duplicate paste or lost delayed format.");
            Console.WriteLine("PASS: one Enter, two source requests, one paste and original formats restored");
        }
        finally { window.RemoveHook(hook); }
    }

    private static void VerifyPreservationPreference(nint popup, Window target, TextBox editor, string database,
        string settings, string original, Shortcut shortcut)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(target).Handle;
        var clipboard = new WindowsClipboard(hwnd);
        SetPreservationViaTray(popup, settings, false);
        QuickFocus(target, editor);
        var latest = "Disabled-preservation external copy " + Guid.NewGuid().ToString("N");
        clipboard.Restore(ClipPayload.FromText(latest));
        Wait(() => FindMetadata(database, latest) is not null, "distinct external Copy while preservation disabled");
        editor.Clear();
        SendShortcut(shortcut);
        Wait(() => Native.GetForegroundWindow() == popup, "ordinary popup opened while preservation disabled");
        SetValue(QuickRequire(popup, "Search clipboard"), "Synthetic E2E title");
        SendKeys(KeyInput(0x0D), KeyInput(0x0D, true));
        Wait(() => Native.GetForegroundWindow() == hwnd && editor.Text == original,
            "actual disabled-mode history paste");
        WaitForNativeClipboard(hwnd, original);
        SendKeys(KeyInput(Native.VkControl), KeyInput(Native.VkV), KeyInput(Native.VkV, true), KeyInput(Native.VkControl, true));
        Wait(() => editor.Text == original + original, "disabled preservation retains permanent clipboard replacement");

        SetPreservationViaTray(popup, settings, true);
        QuickFocus(target, editor);
        clipboard.Restore(ClipPayload.FromText(latest));
        WaitForNativeClipboard(hwnd, latest);
        VerifyDeferredPaste(popup, hwnd, editor, shortcut, original, latest);
        editor.Clear();
        PointerClick(OpenTrayMenu(popup, "Open clipboard"));
        Wait(() => Native.GetForegroundWindow() == popup, "tray opens ordinary popup with no validated target");
        SetValue(QuickRequire(popup, "Search clipboard"), "Synthetic E2E title");
        SendKeys(KeyInput(0x0D), KeyInput(0x0D, true));
        WaitForNativeClipboard(hwnd, original);
        Pump(TimeSpan.FromMilliseconds(900)); // beyond automatic restoration fallback
        if (editor.Text.Length != 0) throw new InvalidOperationException("Copy-only fallback unexpectedly sent input.");
        WaitForNativeClipboard(hwnd, original);
        QuickFocus(target, editor);
        SendKeys(KeyInput(Native.VkControl), KeyInput(Native.VkV), KeyInput(Native.VkV, true), KeyInput(Native.VkControl, true));
        Wait(() => editor.Text == original, "enabled copy-only fallback permanently copies selected clip");
        // Leave unchecked for the actual setup restart/rollback and update
        // boundary. The restart test exercises both transitions again.
        SetPreservationViaTray(popup, settings, false);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

// Runs against the real client process. InvokePattern/RaiseEvent would bypass
// WM_NCHITTEST, so these checks use native hit testing and actual mouse input.
internal static class Program
{
    private static readonly string[] ButtonIds =
        ["TabGenerateBtn", "TabDecodeBtn", "SettingsBtn", "HistoryBtn", "AboutBtn"];
    private static bool _windowMessages;
    private static bool _settingsDropdowns;

    [STAThread]
    private static int Main(string[] args)
    {
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        Native.SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            _windowMessages = args.Contains("--window-messages");
            _settingsDropdowns = args.Contains("--settings-dropdowns");
            var pidArg = args.Single(a => a.StartsWith("--pid=", StringComparison.Ordinal));
            using var process = Process.GetProcessById(int.Parse(pidArg[6..]));
            var hwnd = process.MainWindowHandle;
            Require(hwnd != IntPtr.Zero, "The process has no main window.");
            Require(!Native.IsIconic(hwnd), "Restore the client window before running this check.");
            Console.WriteLine($"Process {process.Id}; DPI {Native.GetDpiForWindow(hwnd)}; {process.MainModule?.FileName}");

            if (args.Contains("--hit-test-only"))
                return CheckHitTests(hwnd) ? 0 : 1;

            Native.GetWindowPlacement(hwnd, out var initialPlacement);
            try
            {
                foreach (var layout in args.Contains("--all-layouts")
                    ? new[] { "normal", "narrow", "maximized" }
                    : new[] { "current" })
                {
                    SetLayout(hwnd, layout);
                    Console.WriteLine($"Layout: {layout}");
                    Require(CheckHitTests(hwnd), "The header contains a non-client hit-test region.");
                    CheckClicks(hwnd, process.Id);
                }
            }
            finally
            {
                Native.SetWindowPlacement(hwnd, ref initialPlacement);
            }
            Console.WriteLine("PASS: native header hit tests and mouse click outcomes.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex.Message);
            return 1;
        }
    }

    private static bool CheckHitTests(IntPtr hwnd)
    {
        var passed = true;
        foreach (var id in ButtonIds)
        {
            var bounds = Find(hwnd, id).Current.BoundingRectangle;
            Require(!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0, id + " has no bounds.");
            var results = new List<int>();
            foreach (var x in new[] { bounds.Left + 3, bounds.Left + bounds.Width / 2, bounds.Right - 3 })
                results.Add(HitTest(hwnd, x, bounds.Top + bounds.Height / 2));
            Console.WriteLine($"  {id}: hit={string.Join(',', results)} (client=1, caption=2); bounds={bounds}");
            passed &= results.All(r => r == 1);
        }

        var main = AutomationElement.FromHandle(hwnd).Current.BoundingRectangle;
        var tab = Find(hwnd, "TabGenerateBtn").Current.BoundingRectangle;
        var caption = HitTest(hwnd, main.Left + 70 * Native.GetDpiForWindow(hwnd) / 96.0, tab.Top + tab.Height / 2);
        Console.WriteLine($"  App title: hit={caption} (expected caption=2)");
        passed &= caption == 2;
        return passed;
    }

    private static void CheckClicks(IntPtr hwnd, int pid)
    {
        Click(hwnd, "TabDecodeBtn");
        WaitUntil(() => IsSelected(hwnd, "TabDecodeBtn") && !IsSelected(hwnd, "TabGenerateBtn"),
            "Clicking Base64 did not select its tab.");
        Console.WriteLine("  Click Base64: selected");

        Click(hwnd, "TabGenerateBtn");
        WaitUntil(() => IsSelected(hwnd, "TabGenerateBtn") && !IsSelected(hwnd, "TabDecodeBtn"),
            "Clicking API did not select its tab.");
        Console.WriteLine("  Click API: selected");

        foreach (var (id, title) in new[] { ("SettingsBtn", "设置"), ("HistoryBtn", "历史记录"), ("AboutBtn", "关于") })
        {
            Click(hwnd, id);
            IntPtr dialog = IntPtr.Zero;
            WaitUntil(() => (dialog = FindModal(pid, hwnd, title)) != IntPtr.Zero,
                $"Clicking {id} did not open the expected modal window ({title}).");
            Console.WriteLine($"  Click {id}: modal opened ({title})");
            // UIA exposes the window before ContentRendered. Let the title bar
            // finish installing its native hook before closing the dialog.
            Thread.Sleep(650);
            if (_settingsDropdowns && id == "SettingsBtn") CheckSettingsDropdowns(dialog);
            // Close only the modal created by this click. Do not alter its controls.
            Native.PostMessage(dialog, 0x0010, IntPtr.Zero, IntPtr.Zero);
            WaitUntil(() => !Native.IsWindow(dialog) && Native.IsWindowEnabled(hwnd),
                "The modal did not close and re-enable its owner.");
        }
    }

    private static void CheckSettingsDropdowns(IntPtr dialog)
    {
        foreach (var id in new[] { "ModelPresetCombo", "BackgroundCombo", "ModerationCombo" })
        {
            var combo = Find(dialog, id);
            Require(!combo.Current.IsOffscreen, id + " is outside the visible settings viewport.");
            Click(dialog, id);
            WaitUntil(() => ((ExpandCollapsePattern)Find(dialog, id).GetCurrentPattern(ExpandCollapsePattern.Pattern))
                .Current.ExpandCollapseState == ExpandCollapseState.Expanded, id + " did not expand after mouse input.");
            var items = Find(dialog, id).FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
            Require(items.Count >= 2, id + " has no dropdown options.");
            Console.WriteLine($"  Click {id}: dropdown opened with {items.Count} options");
            // Close without changing selection or the user's API configuration.
            Click(dialog, id);
            WaitUntil(() => ((ExpandCollapsePattern)Find(dialog, id).GetCurrentPattern(ExpandCollapsePattern.Pattern))
                .Current.ExpandCollapseState == ExpandCollapseState.Collapsed, id + " did not collapse after mouse input.");
        }
    }

    private static AutomationElement Find(IntPtr hwnd, string id) =>
        AutomationElement.FromHandle(hwnd).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, id))
        ?? throw new InvalidOperationException("Control not found: " + id);

    private static bool IsSelected(IntPtr hwnd, string id) =>
        ((SelectionItemPattern)Find(hwnd, id).GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;

    private static int HitTest(IntPtr hwnd, double x, double y)
    {
        var packed = unchecked((int)((uint)(ushort)(int)Math.Round(x) | ((uint)(ushort)(int)Math.Round(y) << 16)));
        return Native.SendMessage(hwnd, 0x0084, IntPtr.Zero, new IntPtr(packed)).ToInt32();
    }

    private static void Click(IntPtr hwnd, string id)
    {
        var foregroundThread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
        var currentThread = Native.GetCurrentThreadId();
        var attached = foregroundThread != currentThread && Native.AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            Native.BringWindowToTop(hwnd);
            Native.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) Native.AttachThreadInput(currentThread, foregroundThread, false);
        }
        WaitUntil(() => Native.GetForegroundWindow() == hwnd, "The client could not be brought to the foreground.");
        var bounds = Find(hwnd, id).Current.BoundingRectangle;
        var x = (int)Math.Round(bounds.Left + bounds.Width / 2);
        var y = (int)Math.Round(bounds.Top + bounds.Height / 2);
        Require(HitTest(hwnd, x, y) == 1, id + " is not in the client area.");
        Require(Native.SetPhysicalCursorPos(x, y), "SetPhysicalCursorPos failed.");
        Native.MoveTo(x, y);
        Thread.Sleep(100);
        Native.GetPhysicalCursorPos(out var cursor);
        Require(cursor.X == x && cursor.Y == y, $"The cursor moved away from {id}: {cursor.X},{cursor.Y} instead of {x},{y}.");
        var hitElement = AutomationElement.FromPoint(new Point(x, y));
        Console.WriteLine($"  Mouse target {id}: point={x},{y}; automationId={hitElement.Current.AutomationId}; class={hitElement.Current.ClassName}; name={hitElement.Current.Name}; enabled={Find(hwnd, id).Current.IsEnabled}");
        Require(Native.GetAncestor(Native.WindowFromPoint(new Native.Point { X = x, Y = y }), 2) == hwnd,
            "Another window is covering " + id + ".");
        if (_windowMessages)
        {
            var point = new Native.Point { X = x, Y = y };
            Require(Native.ScreenToClient(hwnd, ref point), "ScreenToClient failed.");
            var coordinates = new IntPtr(unchecked((int)((uint)(ushort)point.X | ((uint)(ushort)point.Y << 16))));
            Native.PostMessage(hwnd, 0x0200, IntPtr.Zero, coordinates);
            Native.PostMessage(hwnd, 0x0201, new IntPtr(1), coordinates);
            Thread.Sleep(70);
            Native.PostMessage(hwnd, 0x0202, IntPtr.Zero, coordinates);
        }
        else
        {
            Native.MouseInput(0x0002);
            Thread.Sleep(70);
            Native.MouseInput(0x0004);
        }
    }

    private static IntPtr FindModal(int pid, IntPtr owner, string expectedTitle)
    {
        var result = IntPtr.Zero;
        Native.EnumWindows((hwnd, _) =>
        {
            Native.GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid != pid || hwnd == owner || !Native.IsWindowVisible(hwnd)) return true;
            var element = AutomationElement.FromHandle(hwnd);
            if (element.Current.Name.Contains(expectedTitle, StringComparison.Ordinal)
                && element.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern)
                && ((WindowPattern)pattern).Current.IsModal)
            {
                result = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static void SetLayout(IntPtr hwnd, string layout)
    {
        if (layout == "current") return;
        Native.ShowWindowAsync(hwnd, layout == "maximized" ? 3 : 9);
        Thread.Sleep(300);
        if (layout != "maximized")
        {
            var scale = Native.GetDpiForWindow(hwnd) / 96.0;
            Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0,
                (int)Math.Round((layout == "narrow" ? 820 : 1180) * scale),
                (int)Math.Round((layout == "narrow" ? 600 : 840) * scale), 0x0002 | 0x0004);
        }
        Thread.Sleep(500);
    }

    private static void WaitUntil(Func<bool> condition, string failure)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (condition()) return;
            Thread.Sleep(100);
        }
        throw new InvalidOperationException(failure);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Point { internal int X, Y; }
        [StructLayout(LayoutKind.Sequential)] internal struct Rect { internal int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] internal struct Placement
        {
            internal uint Length, Flags, ShowCommand;
            internal Point MinPosition, MaxPosition;
            internal Rect NormalPosition;
        }
        [StructLayout(LayoutKind.Sequential)] private struct Input { internal uint Type; internal Mouse Mouse; }
        [StructLayout(LayoutKind.Sequential)] private struct Mouse
        {
            internal int X, Y;
            internal uint Data, Flags, Time;
            internal UIntPtr Extra;
        }
        internal delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);

        internal static void MouseInput(uint flags)
        {
            var input = new[] { new Input { Mouse = new Mouse { Flags = flags } } };
            Require(SendInput(1, input, Marshal.SizeOf<Input>()) == 1, "SendInput failed.");
        }

        internal static void MoveTo(int x, int y)
        {
            var input = new[] { new Input { Mouse = new Mouse
            {
                X = (int)Math.Round((x - GetSystemMetrics(76)) * 65535.0 / (GetSystemMetrics(78) - 1)),
                Y = (int)Math.Round((y - GetSystemMetrics(77)) * 65535.0 / (GetSystemMetrics(79) - 1)),
                Flags = 0xC001,
            } } };
            Require(SendInput(1, input, Marshal.SizeOf<Input>()) == 1, "SendInput move failed.");
        }

        internal static void GetWindowPlacement(IntPtr hwnd, out Placement placement)
        {
            placement = new Placement { Length = (uint)Marshal.SizeOf<Placement>() };
            Require(GetWindowPlacementInternal(hwnd, ref placement), "GetWindowPlacement failed.");
        }

        [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool AttachThreadInput(uint fromThread, uint toThread, bool attach);
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern bool SetPhysicalCursorPos(int x, int y);
        [DllImport("user32.dll")] internal static extern bool GetPhysicalCursorPos(out Point point);
        [DllImport("user32.dll")] internal static extern bool ScreenToClient(IntPtr hwnd, ref Point point);
        [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] input, int size);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] internal static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumWindowsProc callback, IntPtr data);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool ShowWindowAsync(IntPtr hwnd, int command);
        [DllImport("user32.dll")] internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowPlacement")] private static extern bool GetWindowPlacementInternal(IntPtr hwnd, ref Placement placement);
        [DllImport("user32.dll")] internal static extern bool SetWindowPlacement(IntPtr hwnd, ref Placement placement);
    }
}

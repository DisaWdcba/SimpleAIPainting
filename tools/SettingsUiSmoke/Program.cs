using System.Runtime.InteropServices;
using System.IO;
using System.Xml.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Markup;
using System.Windows.Threading;
using MicuPaint.Services;
using MicuPaint.Views;

internal static class Program
{
    private static bool _trace;

    [STAThread]
    private static int Main(string[] args)
    {
        _trace = args.Contains("--trace");
        // Use real application resources with default in-memory state. Never run
        // App.OnStartup/OnExit or close SettingsWindow (which saves configuration).
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var root = XDocument.Load(Path.Combine(Directory.GetCurrentDirectory(), "MicuPaint.Wpf", "App.xaml")).Root!;
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var dictionary = root.Element(presentation + "Application.Resources")!.Elements().Single();
        foreach (var attribute in root.Attributes().Where(a => a.IsNamespaceDeclaration))
            dictionary.SetAttributeValue(attribute.Name, attribute.Value);
        dictionary.Descendants(presentation + "ResourceDictionary").Single(e => e.Attribute("Source") != null)
            .SetAttributeValue("Source", "/MicuPaint;component/Themes/Styles.xaml");
        app.Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
        ThemeService.Apply("light");
        var window = new SettingsWindow { Topmost = true };
        window.Show();
        window.Activate();
        if (_trace)
        {
        window.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, e) =>
            Console.WriteLine($"  MouseDown: {((FrameworkElement)e.OriginalSource).GetType().Name}; pos={e.GetPosition(window)}; handled={e.Handled}")), true);
        window.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
            Console.WriteLine($"  ButtonClick: {((FrameworkElement)e.OriginalSource).GetType().Name}/{((FrameworkElement)e.OriginalSource).Name}")), true);
        HwndSource.FromHwnd(new WindowInteropHelper(window).Handle).AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
        {
            if (msg is 0x201 or 0x202 or 0xA1 or 0xA2)
                Console.WriteLine($"  Native mouse: 0x{msg:X}; {lp.ToInt64():X}");
            return IntPtr.Zero;
        });
        }
        var result = 1;
        window.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await Task.Delay(600);
                var probeOnly = args.Contains("--probe-only");
                foreach (var theme in probeOnly ? new[] { "light" } : new[] { "light", "dark" })
                {
                    ThemeService.Apply(theme);
                    Console.WriteLine($"Theme: {theme}");
                    foreach (var name in new[] { "ModelPresetCombo", "BackgroundCombo", "ModerationCombo" })
                    {
                    var combo = (ComboBox)window.FindName(name);
                    combo.BringIntoView();
                    await Task.Delay(200);
                    var toggle = (ToggleButton)combo.Template.FindName("Toggle", combo);
                    var center = combo.TranslatePoint(new Point(combo.ActualWidth / 2, combo.ActualHeight / 2), window);
                    var hit = window.InputHitTest(center) as FrameworkElement;
                    Console.WriteLine($"{name}: combo={combo.ActualWidth:F1}x{combo.ActualHeight:F1}; toggle={toggle.ActualWidth:F1}x{toggle.ActualHeight:F1}; align={toggle.HorizontalAlignment}/{toggle.VerticalAlignment}; hit={hit?.GetType().Name}/{hit?.Name}; enabled={toggle.IsEnabled}; visible={toggle.IsHitTestVisible}");
                    if (probeOnly) continue;
                    Require(toggle.ActualWidth >= combo.ActualWidth - 1 && toggle.ActualHeight >= combo.ActualHeight - 1,
                        name + " has an incomplete click surface.");
                    Require(IsWithin(hit, toggle), name + " is covered by another element.");
                    var oldSelection = combo.SelectedIndex;
                    await Click(combo);
                    Require(combo.IsDropDownOpen, name + " did not open after an actual mouse click.");
                    var targetIndex = oldSelection == 0 ? 1 : 0;
                    var item = (ComboBoxItem)combo.ItemContainerGenerator.ContainerFromIndex(targetIndex);
                    item.BringIntoView();
                    await Task.Delay(100);
                    await Click(item);
                    Require(combo.SelectedIndex == targetIndex && !combo.IsDropDownOpen,
                        name + " did not select the clicked item and close its popup.");
                    if (name == "ModelPresetCombo")
                        Require(((TextBox)window.FindName("ModelBox")).Text == (string)item.Tag,
                            "The model input did not synchronize with the selected preset.");
                    Console.WriteLine($"  PASS: mouse opened popup, selected item {targetIndex}, popup closed.");

                    // The arrow, selected text and blank middle are all clickable.
                    foreach (var fraction in new[] { 0.1, 0.9 })
                    {
                        await Click(combo, fraction);
                        Require(combo.IsDropDownOpen, name + $" did not open at {fraction:P0} of its width.");
                        combo.IsDropDownOpen = false;
                        await Task.Delay(100);
                    }
                    Console.WriteLine("  PASS: selected-text and arrow click surfaces.");
                    }
                }
                if (!probeOnly) Console.WriteLine("PASS: all three settings dropdowns work with real mouse input in light and dark themes.");
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }, DispatcherPriority.ApplicationIdle);
        Dispatcher.Run();
        return result;
    }

    private static bool IsWithin(DependencyObject? node, DependencyObject ancestor)
    {
        for (; node != null; node = VisualTreeHelper.GetParent(node))
            if (node == ancestor) return true;
        return false;
    }

    private static async Task Click(FrameworkElement element, double fraction = 0.5)
    {
        var screen = element.PointToScreen(new Point(element.ActualWidth * fraction, element.ActualHeight / 2));
        Native.SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        Native.MoveTo((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        await Task.Delay(150);
        if (_trace) Console.WriteLine($"  Click at {screen}; WPF mouse={Mouse.GetPosition(element)}; over={Mouse.DirectlyOver?.GetType().Name}");
        Native.MouseInput(0x0002);
        await Task.Delay(80);
        Native.MouseInput(0x0004);
        await Task.Delay(250);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Input { internal uint Type; internal Mouse Mouse; }
        [StructLayout(LayoutKind.Sequential)] internal struct Mouse
        {
            internal int X, Y;
            internal uint Data, Flags, Time;
            internal UIntPtr Extra;
        }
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
        [DllImport("user32.dll")] internal static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    }
}

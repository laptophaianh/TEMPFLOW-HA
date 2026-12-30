using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TempflowHud.Models;
using TempflowHud.Services;

namespace TempflowHud;

public partial class MainWindow : Window
{
    private readonly HardwareMonitor monitor = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool settingsOpen;
    private bool gamingMode;\n    private bool telemetryPaused;\n    private double refraction = 60;
    private HwndSource? hwndSource;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const int HotkeyId = 0x5446, WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001, ModControl = 0x0002;
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    public MainWindow()
    {
        InitializeComponent();
        timer.Tick += (_, _) => { if (!telemetryPaused) RefreshSensors(); ApplyGamingVisibility(); };
        Loaded += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            hwndSource = HwndSource.FromHwnd(handle);
            hwndSource?.AddHook(WndProc);
            RegisterHotKey(handle, HotkeyId, ModControl | ModAlt, (uint)KeyInterop.VirtualKeyFromKey(Key.H));
            PlaceHud();
            RefreshSensors();
            ApplyClickThrough();
        };
        AlertSlider.ValueChanged += (_, _) => AlertValue.Text = $"{AlertSlider.Value:0}°C";
        timer.Start();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            if (IsVisible) Hide(); else { Show(); WindowState = WindowState.Normal; Activate(); }
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void RefreshSensors()
    {
        try
        {
            var data = monitor.Read();
            SensorGrid.Children.Clear();
            var mode = DisplayModeBox.SelectedIndex;
            var visible = mode == 2 ? new[] { data[0], data[4], data[1], data[5] } : mode == 1 ? new[] { data[0], data[4], data[1], data[5], data[9], data[8] } : data;
            foreach (var reading in visible) SensorGrid.Children.Add(Card(reading));
            SensorGrid.Columns = mode == 0 ? 3 : mode == 1 ? 6 : 4;
            StatusText.Text = $"LIVE • {DateTime.Now:HH:mm:ss} • {(gamingMode ? "GAMING MODE" : "1s refresh")}";
        }
        catch (Exception ex) { StatusText.Text = "Sensor error: " + ex.Message; }
    }

    private UIElement Card(SensorReading r)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 5, 6, 5) };
        panel.Children.Add(new TextBlock { Text = r.Name.ToUpperInvariant(), FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(191, 220, 235)), FontWeight = FontWeights.SemiBold });
        var value = new TextBlock { Text = r.Value, FontSize = DisplayModeBox.SelectedIndex == 0 ? 23 : 16, FontWeight = FontWeights.Bold, Foreground = (Brush)new BrushConverter().ConvertFromString(r.Accent)!, Margin = new Thickness(0, 1, 0, 0) };
        if ((r.Name.StartsWith("CPU") || r.Name.StartsWith("GPU")) && TryTemp(r.Value, out var temp) && temp >= AlertSlider.Value)
            value.Foreground = new SolidColorBrush(Color.FromRgb(255, 105, 72));
        panel.Children.Add(value);
        panel.Children.Add(new TextBlock { Text = r.Detail, FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(190, 213, 226)), TextTrimming = TextTrimming.CharacterEllipsis });
        return new Border { CornerRadius = new CornerRadius(11), BorderBrush = new SolidColorBrush(Color.FromArgb(100, 150, 207, 231)), BorderThickness = new Thickness(1), Background = new SolidColorBrush(Color.FromArgb(45, 140, 205, 235)), Margin = new Thickness(3), Child = panel };
    }

    private static bool TryTemp(string s, out double t) =>
        double.TryParse(new string(s.TakeWhile(c => char.IsDigit(c) || c == '.' || c == ',').ToArray()).Replace(',', '.'),
            System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out t);

    private void WindowDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && !settingsOpen && !gamingMode) DragMove();
    }

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        settingsOpen = !settingsOpen;
        SettingsPanel.Visibility = settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        if (settingsOpen)
        {
            StartupCheck.IsChecked = StartupEnabled();
            TopmostCheck.IsChecked = Topmost;
            GamingModeCheck.IsChecked = gamingMode;
        }
    }

    private void PauseClick(object sender, RoutedEventArgs e)\n    {\n        telemetryPaused = !telemetryPaused;\n        StatusText.Text = telemetryPaused ? "PAUSED • Cảm biến đang tạm dừng" : $"LIVE • {DateTime.Now:HH:mm:ss}";\n    }\n\n    private void CompactClick(object sender, RoutedEventArgs e)
    {
        DisplayModeBox.SelectedIndex = (DisplayModeBox.SelectedIndex + 1) % 3;
        ApplyDisplayMode();
    }

    private void DisplayModeButton_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton button || !int.TryParse(button.Tag?.ToString(), out var index)) return;
        DisplayModeBox.SelectedIndex = index;
    }

    private void PlacementButton_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton button || !int.TryParse(button.Tag?.ToString(), out var index)) return;
        PlacementBox.SelectedIndex = index;
    }

    private void DisplayModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) { SyncChoiceButtons(); ApplyDisplayMode(); }
    }

    private void SyncChoiceButtons()
    {
        if (!IsLoaded) return;
        RadioButton[] modes = { ModeFullButton, ModeCompactButton, ModeMiniButton };
        RadioButton[] places = { PlaceTopButton, PlaceBottomButton, PlaceTLButton, PlaceTRButton, PlaceBLButton, PlaceBRButton };
        if (DisplayModeBox.SelectedIndex >= 0 && DisplayModeBox.SelectedIndex < modes.Length) modes[DisplayModeBox.SelectedIndex].IsChecked = true;
        if (PlacementBox.SelectedIndex >= 0 && PlacementBox.SelectedIndex < places.Length) places[PlacementBox.SelectedIndex].IsChecked = true;
    }

    private void ApplyDisplayMode()
    {
        if (DisplayModeBox.SelectedIndex == 0) { Width = 680; Height = 390; MinWidth = 520; MinHeight = 250; }
        else if (DisplayModeBox.SelectedIndex == 1) { Width = 720; Height = 92; MinWidth = 480; MinHeight = 70; }
        else { Width = 480; Height = 68; MinWidth = 330; MinHeight = 58; }
        SensorScroll.VerticalScrollBarVisibility = DisplayModeBox.SelectedIndex == 0 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        PlaceHud();
        RefreshSensors();
    }

    private void OpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (GlassRoot != null)
            GlassRoot.Background = new SolidColorBrush(Color.FromArgb((byte)(OpacitySlider.Value / 100 * 255), 27, 54, 72));
    }

    private void RefractionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)\n    {\n        if (GlassRoot == null || RefractionSlider == null) return;\n        refraction = RefractionSlider.Value;\n        GlassRoot.BorderBrush = new SolidColorBrush(Color.FromArgb((byte)(80 + refraction * 1.55), 120, 220, 245));\n        GlassRoot.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16 + refraction * 0.18, ShadowDepth = 3, Direction = 270, Opacity = 0.25 + refraction / 250.0, Color = Color.FromRgb(0, 210, 245) };\n    }\n\n    private void AlertSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)\n    {\n        if (AlertValue != null) AlertValue.Text = $"{AlertSlider.Value:0}°C";\n        if (IsLoaded) RefreshSensors();\n    }\n\n    private void GamingModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        gamingMode = GamingModeCheck.IsChecked == true;
        timer.Interval = TimeSpan.FromSeconds(gamingMode ? 2 : 1);
        Topmost = gamingMode ? true : TopmostCheck.IsChecked == true;
        ApplyClickThrough();
        try { Process.GetCurrentProcess().PriorityClass = gamingMode ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal; } catch { }
        RefreshSensors();
    }

    private void ClickThroughChanged(object sender, RoutedEventArgs e) => ApplyClickThrough();

    private void ApplyClickThrough()
    {
        if (!IsLoaded || hwndSource == null) return;
        var hwnd = hwndSource.Handle;
        long style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        style |= WsExToolWindow;
        if (ClickThroughCheck.IsChecked == true || gamingMode) style |= WsExTransparent | WsExNoActivate;
        else style &= ~(WsExTransparent | WsExNoActivate);
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
    }

    private void ApplyGamingVisibility()
    {
        if (!gamingMode || AutoHideCheck.IsChecked != true) return;
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == new WindowInteropHelper(this).Handle) return;
        if (!GetWindowRect(foreground, out var r)) return;
        var fullScreen = r.Left <= 1 && r.Top <= 1 &&
            r.Right >= (int)SystemParameters.PrimaryScreenWidth - 1 &&
            r.Bottom >= (int)SystemParameters.PrimaryScreenHeight - 1;
        if (fullScreen && IsVisible) Hide();
        else if (!fullScreen && !IsVisible) Show();
    }

    private void TopmostChanged(object sender, RoutedEventArgs e)
    {
        if (!gamingMode) Topmost = TopmostCheck.IsChecked == true;
    }

    private void StartupChanged(object sender, RoutedEventArgs e)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (StartupCheck.IsChecked == true) key.SetValue("TempflowHUD", $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue("TempflowHUD", false);
        }
        catch { }
    }

    private bool StartupEnabled() { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue("TempflowHUD") != null; }
    private void PlacementChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { SyncChoiceButtons(); PlaceHud(); } }

    private void PlaceHud()
    {
        var area = SystemParameters.WorkArea;
        switch (PlacementBox.SelectedIndex)
        {
            case 1: Left = area.Left + (area.Width - Width) / 2; Top = area.Bottom - Height - 10; break;
            case 2: Left = area.Left + 10; Top = area.Top + 10; break;
            case 3: Left = area.Right - Width - 10; Top = area.Top + 10; break;
            case 4: Left = area.Left + 10; Top = area.Bottom - Height - 10; break;
            case 5: Left = area.Right - Width - 10; Top = area.Bottom - Height - 10; break;
            default: Left = area.Left + (area.Width - Width) / 2; Top = area.Top + 10; break;
        }
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void HideClick(object sender, RoutedEventArgs e) => Hide();
    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        timer.Stop();
        if (hwndSource != null) { UnregisterHotKey(hwndSource.Handle, HotkeyId); hwndSource.RemoveHook(WndProc); }
        monitor.Dispose();
        base.OnClosed(e);
    }
}
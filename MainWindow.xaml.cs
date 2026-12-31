using Microsoft.Win32;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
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
    private readonly TelemetryWebSocketServer bridge = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Dictionary<string, MetricStats> stats = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<SensorReading> lastReadings = Array.Empty<SensorReading>();
    private bool settingsOpen, gamingMode, telemetryPaused, headerHidden, manuallyHidden, applyingSettings;
    private string iconPack = "liquid";
    private string activeColorTarget = "Normal";
    private Color normalColor = Color.FromRgb(0, 229, 255), warmColor = Color.FromRgb(255, 145, 0), hotColor = Color.FromRgb(255, 61, 0);
    private HwndSource? hwndSource;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string SettingsDirectory = "TempflowHUD";
    private const int HotkeyId = 0x5446, WmHotkey = 0x0312, GwlExStyle = -20;
    private const uint ModAlt = 0x0001, ModControl = 0x0002;
    private const long WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    private sealed class MetricStats
    {
        public double Min { get; private set; } = double.PositiveInfinity;
        public double Max { get; private set; } = double.NegativeInfinity;
        public double Sum { get; private set; }
        public long Count { get; private set; }
        public void Add(double value) { Min = Math.Min(Min, value); Max = Math.Max(Max, value); Sum += value; Count++; }
        public double Average => Count == 0 ? 0 : Sum / Count;
        public void Reset() { Min = double.PositiveInfinity; Max = double.NegativeInfinity; Sum = 0; Count = 0; }
    }

    private sealed class HudSettings
    {
        public int DisplayMode { get; set; } = 0;
        public int Placement { get; set; } = 3;
        public double Transparency { get; set; } = 45;
        public double Blur { get; set; } = 75;
        public double Refraction { get; set; } = 60;
        public double WindowWidth { get; set; } = 1120;
        public double WindowHeight { get; set; } = 700;
        public string Normal { get; set; } = "#00E5FF";
        public string Warm { get; set; } = "#FF9100";
        public string Hot { get; set; } = "#FF3D00";
        public string IconPack { get; set; } = "liquid";
        public bool ClickThrough { get; set; }
        public bool AlwaysOnTop { get; set; } = true;
        public bool GamingMode { get; set; }
        public bool AutoHideFullscreen { get; set; } = true;
    }

    private HudSettings settings = new();

    public MainWindow()
    {
        InitializeComponent();
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); SaveSettings(); };
        timer.Tick += async (_, _) =>
        {
            if (!telemetryPaused) RefreshSensors();
            ApplyGamingVisibility();
            if (bridge.IsRunning && lastReadings.Count > 0)
                await bridge.BroadcastAsync(BuildTelemetryJson(lastReadings));
            if (BridgeStatusText != null && bridge.IsRunning)
                BridgeStatusText.Text = $"LIVE • {bridge.ClientCount} CLIENT";
        };
        Loaded += (_, _) => InitializeHud();
        timer.Start();
    }

    private void InitializeHud()
    {
        applyingSettings = true;
        settings = LoadSettings();
        gamingMode = settings.GamingMode;
        Width = Math.Clamp(settings.WindowWidth, 760, 1600);
        Height = Math.Clamp(settings.WindowHeight, 300, 1100);
        DisplayModeBox.SelectedIndex = Math.Clamp(settings.DisplayMode, 0, 2);
        PlacementBox.SelectedIndex = Math.Clamp(settings.Placement, 0, 5);
        OpacitySlider.Value = settings.Transparency;
        BlurSlider.Value = settings.Blur;
        RefractionSlider.Value = settings.Refraction;
        NormalColorBox.Text = settings.Normal;
        WarmColorBox.Text = settings.Warm;
        HotColorBox.Text = settings.Hot;
        NormalColorButton.Content = settings.Normal; NormalColorButton.Background = new SolidColorBrush(ParseAccent(settings.Normal));
        WarmColorButton.Content = settings.Warm; WarmColorButton.Background = new SolidColorBrush(ParseAccent(settings.Warm));
        HotColorButton.Content = settings.Hot; HotColorButton.Background = new SolidColorBrush(ParseAccent(settings.Hot));
        IconPackBox.SelectedIndex = settings.IconPack switch { "neon" => 1, "metallic" => 2, _ => 0 };
        ClickThroughCheck.IsChecked = settings.ClickThrough;
        TopmostCheck.IsChecked = settings.AlwaysOnTop;
        GamingModeCheck.IsChecked = settings.GamingMode;
        AutoHideCheck.IsChecked = settings.AutoHideFullscreen;
        StartupCheck.IsChecked = StartupEnabled();
        applyingSettings = false;

        var handle = new WindowInteropHelper(this).Handle;
        hwndSource = HwndSource.FromHwnd(handle);
        hwndSource?.AddHook(WndProc);
        RegisterHotKey(handle, HotkeyId, ModControl | ModAlt, (uint)KeyInterop.VirtualKeyFromKey(Key.H));
        for (int i = 0; i < 4; i++) RegisterHotKey(handle, HotkeyId + i + 1, ModControl | ModAlt, (uint)(0x31 + i));
        RegisterHotKey(handle, HotkeyId + 5, ModControl | ModAlt, (uint)KeyInterop.VirtualKeyFromKey(Key.S));
        ApplyAllSettings();
        RefreshSensors();
        ApplyClickThrough();
        if (gamingMode) timer.Interval = TimeSpan.FromSeconds(2);
    }

    private HudSettings LoadSettings()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SettingsDirectory, "settings.json");
            if (File.Exists(path)) return JsonSerializer.Deserialize<HudSettings>(File.ReadAllText(path)) ?? new HudSettings();
        }
        catch { }
        return new HudSettings();
    }

    private void QueueSaveSettings()
    {
        if (applyingSettings) return;
        saveTimer.Stop();
        saveTimer.Start();
    }

    private void SaveSettings()
    {
        try
        {
            settings.DisplayMode = Math.Max(0, DisplayModeBox.SelectedIndex);
            settings.Placement = Math.Max(0, PlacementBox.SelectedIndex);
            settings.Transparency = OpacitySlider.Value;
            settings.Blur = BlurSlider.Value;
            settings.Refraction = RefractionSlider.Value;
            settings.WindowWidth = Width;
            settings.WindowHeight = Height;
            settings.Normal = NormalColorBox.Text;
            settings.Warm = WarmColorBox.Text;
            settings.Hot = HotColorBox.Text;
            settings.IconPack = iconPack;
            settings.ClickThrough = ClickThroughCheck.IsChecked == true;
            settings.AlwaysOnTop = TopmostCheck.IsChecked == true;
            settings.GamingMode = GamingModeCheck.IsChecked == true;
            settings.AutoHideFullscreen = AutoHideCheck.IsChecked == true;
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SettingsDirectory);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "settings.json"), JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void ApplyAllSettings()
    {
        SyncChoiceButtons();
        ApplyDisplayMode();
        ApplyGlassAppearance();
        ApplyColors(false);
        iconPack = (IconPackBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "liquid";
        Topmost = TopmostCheck.IsChecked == true;
        ApplyClickThrough();
        timer.Interval = TimeSpan.FromSeconds(gamingMode ? 2 : 1);
        PlaceHud();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyId)
            {
                manuallyHidden = false;
                if (WindowState == WindowState.Minimized) { WindowState = WindowState.Normal; Activate(); }
                else WindowState = WindowState.Minimized;
                handled = true;
            }
            else if (id == HotkeyId + 5)
            {
                manuallyHidden = false;
                if (!IsVisible) Show();
                settingsOpen = !settingsOpen;
                SettingsPanel.Visibility = settingsOpen ? Visibility.Visible : Visibility.Collapsed;
                ApplyClickThrough();
                handled = true;
            }
            else if (id >= HotkeyId + 1 && id <= HotkeyId + 4)
            {
                PlacementBox.SelectedIndex = id - HotkeyId + 1;
                Show();
                manuallyHidden = false;
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void RefreshSensors()
    {
        try
        {
            var data = monitor.Read();
            lastReadings = data;
            foreach (var reading in data)
                if (TryNumber(reading.Value, out var numeric)) GetStats(reading.Name).Add(numeric);

            SensorGrid.Children.Clear();
            int mode = Math.Clamp(DisplayModeBox.SelectedIndex, 0, 2);
            var visible = mode == 2
                ? new[] { Find(data, "CPU Temp"), Find(data, "GPU Temp"), Find(data, "CPU Load"), Find(data, "GPU Load") }
                : mode == 1
                    ? new[] { Find(data, "CPU Temp"), Find(data, "GPU Temp"), Find(data, "CPU Load"), Find(data, "GPU Load"), Find(data, "RAM"), Find(data, "VRAM") }
                    : data.ToArray();
            foreach (var reading in visible.Where(x => x != null)) SensorGrid.Children.Add(Card(reading!));
            SensorGrid.Columns = mode == 0 ? 3 : mode == 1 ? 6 : 4;
            StatusText.Text = telemetryPaused ? "PAUSED" : $"LIVE • {DateTime.Now:HH:mm:ss} • {(gamingMode ? "GAMING" : "1s")}" + (monitor.InitializationWarning != null ? " • SENSOR WARNING" : "");
            StatusText.ToolTip = monitor.InitializationWarning;
        }
        catch (Exception ex) { StatusText.Text = "Sensor error: " + ex.Message; }
    }

    private static SensorReading? Find(IReadOnlyList<SensorReading> data, string name) => data.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    private MetricStats GetStats(string name) { if (!stats.TryGetValue(name, out var value)) stats[name] = value = new MetricStats(); return value; }

    private UIElement Card(SensorReading reading)
    {
        var isTemperature = reading.Name.Contains("Temp", StringComparison.OrdinalIgnoreCase) || reading.Name.Equals("VRM", StringComparison.OrdinalIgnoreCase);
        Brush valueBrush = BrushFor(reading, isTemperature);
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 8, 8, 8) };
        var heading = new DockPanel();
        heading.Children.Add(new TextBlock { Text = IconFor(reading.Name), FontSize = 19, Foreground = valueBrush, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 9, ShadowDepth = 1, Color = ((SolidColorBrush)valueBrush).Color, Opacity = 0.55 } });
        heading.Children.Add(new TextBlock { Text = reading.Name.ToUpperInvariant(), FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(191, 220, 235)), FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(heading);

        var value = new TextBlock { Text = reading.Value, FontSize = DisplayModeBox.SelectedIndex == 0 ? 22 : 16, FontWeight = FontWeights.ExtraBold, Foreground = valueBrush, Margin = new Thickness(0, 3, 0, 1) };
        panel.Children.Add(value);
        panel.Children.Add(new TextBlock { Text = reading.Detail, FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(164, 196, 212)), TextTrimming = TextTrimming.CharacterEllipsis });
        var metric = GetStats(reading.Name);
        string unit = reading.Value.Contains("°C") ? "°" : reading.Value.Contains("RPM") ? "" : reading.Value.Contains("%") ? "%" : "";
        string statsText = metric.Count == 0 ? "Min —  •  Max —  •  Avg —" :
            $"Min {metric.Min:0.#}{unit}  •  Max {metric.Max:0.#}{unit}  •  Avg {metric.Average:0.#}{unit}";
        panel.Children.Add(new TextBlock { Text = statsText, FontSize = 8, Foreground = new SolidColorBrush(Color.FromRgb(119, 170, 191)), Margin = new Thickness(0, 3, 0, 0) });

        var metallic = iconPack == "metallic";
        var neon = iconPack == "neon";
        var border = new Border
        {
            CornerRadius = new CornerRadius(13),
            BorderBrush = new SolidColorBrush(Color.FromArgb((byte)(metallic ? 95 : 135), metallic ? (byte)180 : (byte)135, metallic ? (byte)195 : (byte)220, metallic ? (byte)215 : (byte)245)),
            BorderThickness = new Thickness(1),
            Background = new LinearGradientBrush(
                Color.FromArgb((byte)(neon ? 105 : 78), metallic ? (byte)54 : (byte)41, metallic ? (byte)65 : (byte)77, metallic ? (byte)83 : (byte)103),
                Color.FromArgb(65, 12, 25, 43), 90),
            Margin = new Thickness(4),
            Child = panel,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = neon ? 16 : 11, ShadowDepth = 3, Direction = 270, Opacity = 0.26, Color = valueBrush is SolidColorBrush sb ? sb.Color : Colors.Cyan }
        };
        return border;
    }

    private Brush BrushFor(SensorReading reading, bool isTemperature)
    {
        if (!reading.Available) return new SolidColorBrush(Color.FromRgb(116, 145, 160));
        if (isTemperature && TryNumber(reading.Value, out var temp))
        {
            if (temp >= 80) return new SolidColorBrush(hotColor);
            if (temp >= 65) return new SolidColorBrush(warmColor);
            return new SolidColorBrush(normalColor);
        }
        return new SolidColorBrush(ParseAccent(reading.Accent));
    }

    private string IconFor(string name)
    {
        if (iconPack == "metallic")
            return name.StartsWith("CPU") ? "▣" : name.StartsWith("GPU") ? "▰" : name.StartsWith("SSD") ? "▱" : name.StartsWith("RAM") ? "▤" : name.StartsWith("FAN") ? "✥" : "⌁";
        if (iconPack == "neon")
            return name.StartsWith("CPU") ? "⌘" : name.StartsWith("GPU") ? "◈" : name.StartsWith("SSD") ? "◇" : name.StartsWith("RAM") ? "▥" : name.StartsWith("FAN") ? "✳" : "⌁";
        return name.StartsWith("CPU") ? "◈" : name.StartsWith("GPU") ? "▧" : name.StartsWith("SSD") ? "▱" : name.StartsWith("RAM") ? "▤" : name.StartsWith("FAN") ? "✥" : "⌁";
    }

    private static Color ParseAccent(string value)
    {
        try { return (Color)ColorConverter.ConvertFromString(value)!; }
        catch { return Color.FromRgb(0, 229, 255); }
    }
    private static bool TryNumber(string value, out double number)
    {
        var leading = new string(value.Trim().TakeWhile((c, i) => char.IsDigit(c) || c == '.' || c == ',' || (i == 0 && c == '-')).ToArray());
        return double.TryParse(leading.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out number);
    }

    private void WindowDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && !settingsOpen && !gamingMode && e.OriginalSource is not Button) DragMove();
    }
    private void WindowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (headerHidden) { HeaderPanel.Visibility = Visibility.Visible; headerHidden = false; }
    }

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        settingsOpen = !settingsOpen;
        SettingsPanel.Visibility = settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        ApplyClickThrough();
        if (settingsOpen)
        {
            StartupCheck.IsChecked = StartupEnabled();
            TopmostCheck.IsChecked = Topmost;
            GamingModeCheck.IsChecked = gamingMode;
        }
    }
    private void PauseClick(object sender, RoutedEventArgs e)
    {
        telemetryPaused = !telemetryPaused;
        StatusText.Text = telemetryPaused ? "PAUSED • Cảm biến đang tạm dừng" : $"LIVE • {DateTime.Now:HH:mm:ss}";
    }
    private void CompactClick(object sender, RoutedEventArgs e)
    {
        DisplayModeBox.SelectedIndex = (DisplayModeBox.SelectedIndex + 1) % 3;
        ApplyDisplayMode();
    }
    private void HideHeaderClick(object sender, RoutedEventArgs e)
    {
        headerHidden = true;
        HeaderPanel.Visibility = Visibility.Collapsed;
    }
    private void DisplayModeButton_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || applyingSettings || sender is not RadioButton button || !int.TryParse(button.Tag?.ToString(), out var index)) return;
        DisplayModeBox.SelectedIndex = index;
    }
    private void PlacementButton_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || applyingSettings || sender is not RadioButton button || !int.TryParse(button.Tag?.ToString(), out var index)) return;
        PlacementBox.SelectedIndex = index;
    }
    private void DisplayModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !applyingSettings) { SyncChoiceButtons(); ApplyDisplayMode(); QueueSaveSettings(); }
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
        int mode = Math.Clamp(DisplayModeBox.SelectedIndex, 0, 2);
        if (mode == 0) { Width = 720; Height = 430; MinWidth = 520; MinHeight = 250; }
        else if (mode == 1) { Width = 1000; Height = 142; MinWidth = 650; MinHeight = 110; }
        else { Width = 640; Height = 88; MinWidth = 420; MinHeight = 76; }
        SensorScroll.VerticalScrollBarVisibility = mode == 0 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        PlaceHud();
        RefreshSensors();
    }
    private void OpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // WPF raises ValueChanged while InitializeComponent is still constructing
        // the XAML tree. Do not access controls that may not exist yet.
        if (!IsLoaded || OpacityValue == null || OpacitySlider == null || GlassRoot == null) return;
        OpacityValue.Text = $"{OpacitySlider.Value:0}%";
        ApplyGlassAppearance();
        QueueSaveSettings();
    }
    private void BlurChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || BlurValue == null || BlurSlider == null || GlassRoot == null) return;
        BlurValue.Text = $"{BlurSlider.Value:0}%";
        ApplyGlassAppearance();
        QueueSaveSettings();
    }
    private void RefractionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || RefractionValue == null || RefractionSlider == null || GlassRoot == null) return;
        RefractionValue.Text = $"{RefractionSlider.Value:0}%";
        ApplyGlassAppearance();
        QueueSaveSettings();
    }
    private void ApplyGlassAppearance()
    {
        // All named controls are created by XAML before appearance is applied.
        // Guard every dependency because slider events can fire during XAML loading.
        if (!IsLoaded || GlassRoot == null || OpacitySlider == null ||
            BlurSlider == null || RefractionSlider == null) return;

        double opacity = Math.Clamp(OpacitySlider.Value, 0, 100);
        double blur = Math.Clamp(BlurSlider.Value, 0, 100);
        double reflection = Math.Clamp(RefractionSlider.Value, 0, 100) / 100.0;
        byte alpha = (byte)Math.Round(opacity / 100.0 * 255);
        GlassRoot.Background = new SolidColorBrush(Color.FromArgb(alpha, 18, 30, 48));
        GlassRoot.BorderBrush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Clamp(65 + reflection * 165, 0, 255), 120, 220, 245));
        GlassRoot.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 12 + blur * 0.22 + reflection * 10,
            ShadowDepth = 3,
            Direction = 270,
            Opacity = 0.22 + reflection * 0.28,
            Color = Color.FromRgb(0, 210, 245)
        };
    }
    private void ColorPickerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        activeColorTarget = button.Tag?.ToString() ?? "Normal";
        ColorPalettePopup.PlacementTarget = button;
        ColorPalettePopup.IsOpen = true;
    }

    private void PaletteColorClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string color) return;
        switch (activeColorTarget)
        {
            case "Warm": WarmColorButton.Content = color; WarmColorButton.Background = new SolidColorBrush(ParseAccent(color)); break;
            case "Hot": HotColorButton.Content = color; HotColorButton.Background = new SolidColorBrush(ParseAccent(color)); break;
            default: NormalColorButton.Content = color; NormalColorButton.Background = new SolidColorBrush(ParseAccent(color)); break;
        }
        NormalColorBox.Text = NormalColorButton.Content?.ToString() ?? "#00E5FF";
        WarmColorBox.Text = WarmColorButton.Content?.ToString() ?? "#FF9100";
        HotColorBox.Text = HotColorButton.Content?.ToString() ?? "#FF3D00";
        ApplyColors(true);
        ColorPalettePopup.IsOpen = false;
    }

    private void SizeDownClick(object sender, RoutedEventArgs e)
    {
        Width = Math.Max(760, Width - 100);
        Height = Math.Max(300, Height - 60);
        PlaceHud();
        QueueSaveSettings();
    }

    private void SizeUpClick(object sender, RoutedEventArgs e)
    {
        Width = Math.Min(1600, Width + 100);
        Height = Math.Min(1100, Height + 60);
        PlaceHud();
        QueueSaveSettings();
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void ApplyColorsClick(object sender, RoutedEventArgs e) => ApplyColors(true);
    private void ApplyColors(bool save)
    {
        try
        {
            normalColor = ParseAccent(NormalColorBox.Text);
            warmColor = ParseAccent(WarmColorBox.Text);
            hotColor = ParseAccent(HotColorBox.Text);
            NormalColorBox.Text = normalColor.ToString();
            WarmColorBox.Text = warmColor.ToString();
            HotColorBox.Text = hotColor.ToString();
            RefreshSensors();
            if (save) QueueSaveSettings();
        }
        catch { StatusText.Text = "Mã màu không hợp lệ"; }
    }
    private void IconPackChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IconPackBox == null) return;
        iconPack = (IconPackBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "liquid";
        if (IsLoaded && !applyingSettings) { RefreshSensors(); QueueSaveSettings(); }
    }
    private void AlertSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { }
    private void GamingModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || applyingSettings) return;
        gamingMode = GamingModeCheck.IsChecked == true;
        timer.Interval = TimeSpan.FromSeconds(gamingMode ? 2 : 1);
        Topmost = gamingMode || TopmostCheck.IsChecked == true;
        ApplyClickThrough();
        try { Process.GetCurrentProcess().PriorityClass = gamingMode ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal; } catch { }
        RefreshSensors(); QueueSaveSettings();
    }
    private void ClickThroughChanged(object sender, RoutedEventArgs e) { if (IsLoaded && !applyingSettings) { ApplyClickThrough(); QueueSaveSettings(); } }
    private void ApplyClickThrough()
    {
        if (!IsLoaded || hwndSource == null) return;
        long style = GetWindowLongPtr(hwndSource.Handle, GwlExStyle).ToInt64() & ~WsExToolWindow;
        if (ClickThroughCheck.IsChecked == true && !settingsOpen) style |= WsExTransparent | WsExNoActivate;
        else style &= ~(WsExTransparent | WsExNoActivate);
        SetWindowLongPtr(hwndSource.Handle, GwlExStyle, new IntPtr(style));
    }
    private void ApplyGamingVisibility()
    {
        if (!gamingMode || AutoHideCheck.IsChecked != true || manuallyHidden) return;
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == new WindowInteropHelper(this).Handle) return;
        if (!GetWindowRect(foreground, out var r)) return;
        var area = SystemParameters.WorkArea;
        bool fullScreen = r.Left <= 1 && r.Top <= 1 && r.Right >= (int)SystemParameters.PrimaryScreenWidth - 1 && r.Bottom >= (int)SystemParameters.PrimaryScreenHeight - 1;
        if (fullScreen && IsVisible) Hide();
        else if (!fullScreen && !IsVisible) Show();
    }
    private void AutoHideChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !applyingSettings) QueueSaveSettings();
    }
    private void TopmostChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || applyingSettings) return;
        Topmost = TopmostCheck.IsChecked == true || gamingMode;
        QueueSaveSettings();
    }
    private void StartupChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || applyingSettings) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (StartupCheck.IsChecked == true) key?.SetValue("TempflowHUD", $"\"{Environment.ProcessPath}\"");
            else key?.DeleteValue("TempflowHUD", false);
        }
        catch { }
    }
    private bool StartupEnabled() { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue("TempflowHUD") != null; }
    private void PlacementChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !applyingSettings) { SyncChoiceButtons(); PlaceHud(); QueueSaveSettings(); }
    }
    private void PlaceHud()
    {
        if (PlacementBox == null) return;
        var area = SystemParameters.WorkArea;
        switch (PlacementBox.SelectedIndex)
        {
            case 1: Left = area.Left + (area.Width - Width) / 2; Top = area.Bottom - Height - 8; break;
            case 2: Left = area.Left + 10; Top = area.Top + 10; break;
            case 3: Left = area.Right - Width - 10; Top = area.Top + 10; break;
            case 4: Left = area.Left + 10; Top = area.Bottom - Height - 10; break;
            case 5: Left = area.Right - Width - 10; Top = area.Bottom - Height - 10; break;
            default: Left = area.Left + (area.Width - Width) / 2; Top = area.Top + 8; break;
        }
    }
    private void ResetSettingsClick(object sender, RoutedEventArgs e)
    {
        applyingSettings = true;
        DisplayModeBox.SelectedIndex = 0; PlacementBox.SelectedIndex = 3;
        OpacitySlider.Value = 45; BlurSlider.Value = 75; RefractionSlider.Value = 60;
        NormalColorBox.Text = "#00E5FF"; WarmColorBox.Text = "#FF9100"; HotColorBox.Text = "#FF3D00";
        NormalColorButton.Content = "#00E5FF"; NormalColorButton.Background = new SolidColorBrush(ParseAccent("#00E5FF"));
        WarmColorButton.Content = "#FF9100"; WarmColorButton.Background = new SolidColorBrush(ParseAccent("#FF9100"));
        HotColorButton.Content = "#FF3D00"; HotColorButton.Background = new SolidColorBrush(ParseAccent("#FF3D00"));
        IconPackBox.SelectedIndex = 0;
        ClickThroughCheck.IsChecked = false; TopmostCheck.IsChecked = true; GamingModeCheck.IsChecked = false; AutoHideCheck.IsChecked = true;
        applyingSettings = false;
        gamingMode = false; ApplyAllSettings(); ApplyColors(false); QueueSaveSettings();
        StatusText.Text = "Đã khôi phục cài đặt mặc định";
    }
    private void BridgeToggleClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (bridge.IsRunning)
            {
                _ = bridge.DisposeAsync();
                BridgeStatusText.Text = "STOPPED";
                BridgeStatusText.Foreground = new SolidColorBrush(Color.FromRgb(255, 182, 107));
                BridgeToggleButton.Content = "BẬT BRIDGE";
            }
            else
            {
                bridge.Start();
                BridgeStatusText.Text = "LISTENING • 127.0.0.1:8085";
                BridgeStatusText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                BridgeToggleButton.Content = "TẮT BRIDGE";
            }
        }
        catch (Exception ex)
        {
            BridgeStatusText.Text = "LỖI: " + ex.Message;
            StatusText.Text = "Không thể mở WebSocket Bridge";
        }
    }
    private void CopyJsonClick(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText("{\n  \"cpu\": { \"temp\": 58, \"clock\": 4.6, \"power\": 72 },\n  \"gpu\": { \"temp\": 64, \"hotspot\": 72 },\n  \"ssd\": { \"temp\": 41, \"read\": 3.2 },\n  \"ram\": { \"usagePct\": 47 },\n  \"fan\": { \"rpm\": 1320 },\n  \"vrm\": { \"temp\": 53 }\n}"); StatusText.Text = "Đã sao chép JSON mẫu"; } catch { }
    }
    private static double NumberOf(IReadOnlyList<SensorReading> rows, string name)
    {
        var row = Find(rows, name);
        return row != null && TryNumber(row.Value, out var number) ? number : 0;
    }
    private string BuildTelemetryJson(IReadOnlyList<SensorReading> rows)
    {
        double cpuClockMhz = NumberOf(rows, "CPU Clock");
        var payload = new
        {
            timestamp = DateTimeOffset.Now,
            cpu = new { temp = NumberOf(rows, "CPU Temp"), clock = cpuClockMhz / 1000.0, power = NumberOf(rows, "CPU Power"), load = NumberOf(rows, "CPU Load") },
            gpu = new { temp = NumberOf(rows, "GPU Temp"), load = NumberOf(rows, "GPU Load"), clockMhz = NumberOf(rows, "GPU Clock"), power = NumberOf(rows, "GPU Power") },
            ssd = new { temp = NumberOf(rows, "SSD Temp"), read = NumberOf(rows, "SSD Read") / 1000.0, write = NumberOf(rows, "SSD Write") / 1000.0 },
            ram = new { usagePct = NumberOf(rows, "RAM") },
            fan = new { rpm = NumberOf(rows, "FAN") },
            vrm = new { temp = NumberOf(rows, "VRM") }
        };
        return JsonSerializer.Serialize(payload);
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void HideClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    protected override async void OnClosed(EventArgs e)
    {
        timer.Stop(); saveTimer.Stop(); SaveSettings();
        if (hwndSource != null)
        {
            UnregisterHotKey(hwndSource.Handle, HotkeyId);
            for (int i = 1; i <= 5; i++) UnregisterHotKey(hwndSource.Handle, HotkeyId + i);
            hwndSource.RemoveHook(WndProc);
        }
        await bridge.DisposeAsync();
        monitor.Dispose();
        base.OnClosed(e);
    }
}
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace SmoothScroll;

public partial class SettingsWindow : Window
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    readonly Action onSettingsChanged;
    readonly Func<uint, uint, bool> applyHotkey;
    readonly Action suspendHotkey;
    readonly DispatcherTimer saveTimer;
    bool syncing;
    bool capturing;

    static System.Windows.Media.Color Rgb(byte r, byte g, byte b) => System.Windows.Media.Color.FromRgb(r, g, b);
    static System.Windows.Media.Color Argb(byte a, byte r, byte g, byte b) => System.Windows.Media.Color.FromArgb(a, r, g, b);

    // Windows 11 dark-theme accent (default blue) and control fills.
    static readonly System.Windows.Media.Color AccentColor = Rgb(0x4C, 0xC2, 0xFF);
    static readonly SolidColorBrush AccentBrush = Freeze(new SolidColorBrush(AccentColor));
    static readonly SolidColorBrush OnAccentBrush = Freeze(new SolidColorBrush(Colors.Black));
    static readonly SolidColorBrush ControlFillBrush = Freeze(new SolidColorBrush(Argb(0x0F, 255, 255, 255)));
    static readonly SolidColorBrush ControlStrokeBrush = Freeze(new SolidColorBrush(Argb(0x17, 255, 255, 255)));
    static readonly SolidColorBrush AccentStrokeBrush = Freeze(new SolidColorBrush(Argb(0x14, 255, 255, 255)));
    static readonly SolidColorBrush TextBrush = Freeze(new SolidColorBrush(Colors.White));
    static readonly SolidColorBrush SecondaryBrush = Freeze(new SolidColorBrush(Argb(0xC5, 255, 255, 255)));
    static readonly SolidColorBrush TertiaryBrush = Freeze(new SolidColorBrush(Argb(0x87, 255, 255, 255)));
    static readonly SolidColorBrush GridBrush = Freeze(new SolidColorBrush(Argb(0x14, 255, 255, 255)));
    static readonly SolidColorBrush PausedBrush = Freeze(new SolidColorBrush(Argb(0x87, 255, 255, 255)));
    static readonly SolidColorBrush ErrorBrush = Freeze(new SolidColorBrush(Rgb(0xFF, 0x99, 0xA4)));

    static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    // Glide curve graph
    const double AxisMs = 1500;
    Ellipse? curveDot;
    readonly Stopwatch dotClock = new();
    bool dotRunning;

    public SettingsWindow(Action onSettingsChanged, Func<uint, uint, bool> applyHotkey, Action suspendHotkey)
    {
        this.onSettingsChanged = onSettingsChanged;
        this.applyHotkey = applyHotkey;
        this.suspendHotkey = suspendHotkey;

        // Prevent XAML slider Minimum/Maximum initialization from firing ValueChanged before all controls exist.
        syncing = true;
        InitializeComponent();

        saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); Engine.S.Save(); };

        BuildTestRows();
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) PlayIntro(); };
        Deactivated += (_, _) => { if (capturing) CancelCapture(); };

        SyncFromEngine();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;

        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));

        // Windows 11 Mica backdrop behind the whole window (title row included).
        int mica = 2;
        if (DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, ref mica, sizeof(int)) == 0)
        {
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
                target.BackgroundColor = Colors.Transparent;
            Background = System.Windows.Media.Brushes.Transparent;
        }
        else
        {
            // No Mica (Windows 10): use the normal system title bar on a solid background.
            WindowChrome.SetWindowChrome(this, null);
            TitleBar.Visibility = Visibility.Collapsed;
        }
    }

    // Fade + slide the content in every time the window is shown.
    void PlayIntro()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        PageRoot.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        PageShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
    }

    // Rows with clear edges so you can see how smooth the motion is.
    void BuildTestRows()
    {
        var landmark = new SolidColorBrush(Argb(0x38, 0x4C, 0xC2, 0xFF));
        var normal = new SolidColorBrush(Argb(0x0D, 255, 255, 255));
        var stroke = new SolidColorBrush(Argb(0x1A, 0, 0, 0));
        for (int i = 1; i <= 40; i++)
        {
            bool mark = i % 5 == 0;
            var row = new Grid();
            row.Children.Add(new TextBlock
            {
                Text = $"Row {i:00}",
                Foreground = TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0)
            });
            row.Children.Add(new TextBlock
            {
                Text = mark ? "Landmark" : "Scroll to test",
                FontSize = 12,
                Foreground = mark ? SecondaryBrush : TertiaryBrush,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0)
            });
            TestPanel.Children.Add(new Border
            {
                Height = 44,
                Margin = new Thickness(0, 0, 0, 4),
                CornerRadius = new CornerRadius(4),
                Background = mark ? landmark : normal,
                BorderBrush = stroke,
                BorderThickness = new Thickness(1),
                Child = row
            });
        }
    }

    // WPF's ScrollViewer ignores wheel magnitude (every event = one fixed step), which would make
    // tiny smoothed events scroll far too fast. Scroll by the actual delta so this area shows the real feel.
    void TestScroll_Wheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        double next = TestScroll.VerticalOffset - e.Delta * 0.8;
        TestScroll.ScrollToVerticalOffset(Math.Clamp(next, 0, TestScroll.ScrollableHeight));
        // Our own smoothed output arrives as many tiny events; only restart the dot on bigger jumps or when idle.
        if (!dotRunning || dotClock.ElapsedMilliseconds > 150)
            StartCurveDot();
    }

    void UpdateStatus()
    {
        bool on = Engine.S.Enabled;
        StatusDot.Fill = on ? AccentBrush : PausedBrush;
        StatusText.Text = on ? "Active" : "Paused";
        ToggleLabel.Text = on ? "On" : "Off";
    }

    public void SyncFromEngine()
    {
        syncing = true;
        EnabledToggle.IsChecked = Engine.S.Enabled;
        UpdateStatus();

        GlideSlider.Value = Math.Clamp(Engine.S.GlideMs, GlideSlider.Minimum, GlideSlider.Maximum);
        GlideValue.Text = $"{Engine.S.GlideMs:0} ms";

        DistanceSlider.Value = Math.Clamp(Engine.S.Distance * 10, DistanceSlider.Minimum, DistanceSlider.Maximum);
        DistanceValue.Text = $"{Engine.S.Distance:0.0}x";

        AccelSlider.Value = Math.Clamp(Engine.S.MaxAcceleration * 10, AccelSlider.Minimum, AccelSlider.Maximum);
        AccelValue.Text = $"{Engine.S.MaxAcceleration:0.0}x";

        UpdatePresetHighlights();

        CurveCombo.SelectedItem = CurveCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => (string)i.Tag == Engine.S.Curve) ?? CurveCombo.Items[0];
        UpdateCurveDesc();
        DrawCurve();

        ExcludedList.Items.Clear();
        foreach (var app in Engine.S.ExcludedApps)
            ExcludedList.Items.Add(app);
        ExcludedEmpty.Visibility = ExcludedList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!capturing)
            ShowCurrentHotkey();

        syncing = false;
    }

    void UpdatePresetHighlights()
    {
        HighlightPreset(SnappyBtn, 140, 1.2);
        HighlightPreset(BalancedBtn, 250, 1.5);
        HighlightPreset(ButteryBtn, 420, 1.8);
    }

    static void HighlightPreset(System.Windows.Controls.Button btn, double glideMs, double distance)
    {
        bool active = Math.Abs(Engine.S.GlideMs - glideMs) < 0.5
                   && Math.Abs(Engine.S.Distance - distance) < 0.05;
        btn.Background = active ? AccentBrush : ControlFillBrush;
        btn.BorderBrush = active ? AccentStrokeBrush : ControlStrokeBrush;
        btn.Foreground = active ? OnAccentBrush : TextBrush;
    }

    void EnabledToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (syncing || !IsInitialized)
            return;
        Engine.S.Enabled = EnabledToggle.IsChecked == true;
        Engine.S.Save();
        UpdateStatus();
        onSettingsChanged();
    }

    void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string tag })
            return;
        var parts = tag.Split(',');
        Engine.S.GlideMs = double.Parse(parts[0], CultureInfo.InvariantCulture);
        Engine.S.Distance = double.Parse(parts[1], CultureInfo.InvariantCulture);
        Engine.S.Save();
        SyncFromEngine();
        StartCurveDot();
        onSettingsChanged();
    }

    void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (syncing || !IsInitialized)
            return;
        Engine.S.GlideMs = Math.Round(GlideSlider.Value);
        GlideValue.Text = $"{Engine.S.GlideMs:0} ms";

        Engine.S.Distance = Math.Round(DistanceSlider.Value) / 10.0;
        DistanceValue.Text = $"{Engine.S.Distance:0.0}x";

        Engine.S.MaxAcceleration = Math.Round(AccelSlider.Value) / 10.0;
        AccelValue.Text = $"{Engine.S.MaxAcceleration:0.0}x";

        UpdatePresetHighlights();
        if (sender == GlideSlider)
            DrawCurve();
        saveTimer.Stop();
        saveTimer.Start();
    }

    // ---------- Glide curve ----------

    void CurveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || !IsInitialized)
            return;
        if (CurveCombo.SelectedItem is not ComboBoxItem { Tag: string curve })
            return;
        Engine.S.Curve = curve;
        Engine.S.Save();
        UpdateCurveDesc();
        DrawCurve();
        StartCurveDot();
    }

    void UpdateCurveDesc()
    {
        CurveDesc.Text = Engine.S.Curve switch
        {
            "EaseOut" => "Jumps off instantly, then a long soft fade",
            "Linear" => "Constant speed, then a clean stop",
            _ => "Springs up gently and settles softly",
        };
    }

    void CurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawCurve();

    // Plot area inside the canvas (leaves room for the dot and the time labels).
    Rect PlotRect()
    {
        const double pad = 6, labels = 20;
        return new Rect(pad, pad, Math.Max(0, CurveCanvas.ActualWidth - pad * 2),
                        Math.Max(0, CurveCanvas.ActualHeight - pad - labels));
    }

    System.Windows.Point CurvePoint(Rect r, double tMs)
    {
        double p = Engine.CurveProgress(Engine.S.Curve, Engine.S.GlideMs, tMs);
        return new System.Windows.Point(r.Left + tMs / AxisMs * r.Width, r.Bottom - p * r.Height);
    }

    void DrawCurve()
    {
        if (CurveCanvas == null || CurveCanvas.ActualWidth <= 0)
            return;
        CurveCanvas.Children.Clear();
        var r = PlotRect();

        // Horizontal grid lines at 0, 25, 50, 75, 100% of the distance.
        for (int i = 0; i <= 4; i++)
        {
            double y = Math.Round(r.Top + r.Height * i / 4) + 0.5;
            CurveCanvas.Children.Add(new Line
            {
                X1 = r.Left,
                X2 = r.Right,
                Y1 = y,
                Y2 = y,
                Stroke = GridBrush,
                StrokeThickness = 1,
                StrokeDashArray = i is 0 or 4 ? null : new DoubleCollection { 3, 3 }
            });
        }

        // Time labels along the bottom.
        foreach (double ms in new[] { 0.0, 500, 1000, 1500 })
        {
            var label = new TextBlock
            {
                Text = ms == 0 ? "0" : $"{ms / 1000:0.#} s",
                FontSize = 11,
                Foreground = TertiaryBrush
            };
            label.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            double x = r.Left + ms / AxisMs * r.Width - label.DesiredSize.Width / 2;
            Canvas.SetLeft(label, Math.Clamp(x, 0, CurveCanvas.ActualWidth - label.DesiredSize.Width));
            Canvas.SetTop(label, r.Bottom + 4);
            CurveCanvas.Children.Add(label);
        }

        // Curve + soft fill underneath.
        var pts = new PointCollection();
        const int steps = 160;
        for (int i = 0; i <= steps; i++)
            pts.Add(CurvePoint(r, AxisMs * i / steps));

        var fillPts = new PointCollection(pts)
        {
            new System.Windows.Point(r.Right, r.Bottom),
            new System.Windows.Point(r.Left, r.Bottom)
        };
        CurveCanvas.Children.Add(new Polygon
        {
            Points = fillPts,
            Fill = new LinearGradientBrush(Argb(0x50, 0x4C, 0xC2, 0xFF), Argb(0x00, 0x4C, 0xC2, 0xFF), 90)
        });
        CurveCanvas.Children.Add(new Polyline
        {
            Points = pts,
            Stroke = AccentBrush,
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round
        });

        curveDot = new Ellipse
        {
            Width = 12,
            Height = 12,
            Fill = AccentBrush,
            Stroke = TextBrush,
            StrokeThickness = 2,
            Visibility = dotRunning ? Visibility.Visible : Visibility.Hidden,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = AccentColor,
                BlurRadius = 12,
                ShadowDepth = 0,
                Opacity = 0.9
            }
        };
        CurveCanvas.Children.Add(curveDot);
        PlaceDot();
    }

    // Animate a dot along the curve so you can see the motion of one scroll.
    void StartCurveDot()
    {
        dotClock.Restart();
        if (!dotRunning)
        {
            dotRunning = true;
            CompositionTarget.Rendering += OnRenderDot;
        }
        if (curveDot != null)
            curveDot.Visibility = Visibility.Visible;
    }

    void OnRenderDot(object? sender, EventArgs e)
    {
        if (dotClock.ElapsedMilliseconds > AxisMs + 250)
        {
            dotRunning = false;
            CompositionTarget.Rendering -= OnRenderDot;
            if (curveDot != null)
                curveDot.Visibility = Visibility.Hidden;
            return;
        }
        PlaceDot();
    }

    void PlaceDot()
    {
        if (curveDot == null)
            return;
        double t = Math.Min(dotClock.Elapsed.TotalMilliseconds, AxisMs);
        var p = CurvePoint(PlotRect(), t);
        Canvas.SetLeft(curveDot, p.X - curveDot.Width / 2);
        Canvas.SetTop(curveDot, p.Y - curveDot.Height / 2);
    }

    // ---------- Hotkey ----------

    void ShowCurrentHotkey()
    {
        RenderKeycaps(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey, pending: false);
        BannerHotkey.Text = Hotkeys.Format(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey);
        EditHotkeyBtn.Content = "";
        EditHotkeyBtn.ToolTip = "Change shortcut";
        ResetHotkeyBtn.IsEnabled = !Hotkeys.IsDefault(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey);

        if (!Hotkeys.Active)
            ShowHotkeyMessage("This shortcut couldn't be registered. Another app may be using it.", error: true);
        else
            HotkeyMessage.Visibility = Visibility.Collapsed;
    }

    void RenderKeycaps(uint mods, uint vk, bool pending)
    {
        HotkeyKeys.Children.Clear();
        var parts = Hotkeys.Parts(mods, vk).ToList();
        if (parts.Count == 0)
            parts.Add("…");
        foreach (var part in parts)
        {
            HotkeyKeys.Children.Add(new Border
            {
                MinWidth = 28,
                Padding = new Thickness(8, 4, 8, 5),
                Margin = new Thickness(4, 0, 0, 0),
                CornerRadius = new CornerRadius(4),
                Background = pending ? ControlFillBrush : AccentBrush,
                BorderBrush = pending ? AccentBrush : AccentStrokeBrush,
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = part,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = pending ? TextBrush : OnAccentBrush,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center
                }
            });
        }
    }

    void ShowHotkeyMessage(string text, bool error)
    {
        HotkeyMessage.Text = text;
        HotkeyMessage.Foreground = error ? ErrorBrush : SecondaryBrush;
        HotkeyMessage.Visibility = Visibility.Visible;
    }

    void EditHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (capturing)
        { CancelCapture(); return; }
        capturing = true;
        suspendHotkey(); // so pressing the current shortcut reaches this window instead of toggling
        RenderKeycaps(0, 0, pending: true);
        EditHotkeyBtn.Content = "";
        EditHotkeyBtn.ToolTip = "Cancel";
        ShowHotkeyMessage("Press a new shortcut, like Ctrl + Alt + S. Esc to cancel.", error: false);
        Keyboard.ClearFocus();
    }

    void ResetHotkey_Click(object sender, RoutedEventArgs e)
    {
        capturing = false;
        if (!applyHotkey(Hotkeys.DefaultModifiers, Hotkeys.DefaultKey))
        {
            ShowCurrentHotkey();
            ShowHotkeyMessage("Ctrl + Alt + S is in use by another app.", error: true);
            return;
        }
        ShowCurrentHotkey();
    }

    void CancelCapture()
    {
        capturing = false;
        applyHotkey(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey); // restore the old one
        ShowCurrentHotkey();
    }

    static bool IsModifierKey(Key k) => k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    // WPF ModifierKeys flags (Alt=1, Control=2, Shift=4, Windows=8) match RegisterHotKey's MOD_* values.
    static uint CurrentMods() => (uint)Keyboard.Modifiers & 0xF;

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (!capturing)
        { base.OnPreviewKeyDown(e); return; }
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        uint mods = CurrentMods();

        if (key == Key.Escape && mods == 0)
        { CancelCapture(); return; }
        if (IsModifierKey(key))
        { RenderKeycaps(mods, 0, pending: true); return; }

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
            return;

        bool functionKey = vk is >= 0x70 and <= 0x87;
        if (!functionKey && (mods & (1 | 2 | 8)) == 0) // need Ctrl, Alt or Win (Shift alone would eat typing)
        {
            RenderKeycaps(mods, vk, pending: true);
            ShowHotkeyMessage("Include Ctrl, Alt or Win in the shortcut.", error: true);
            return;
        }

        if (applyHotkey(mods, vk))
        {
            capturing = false;
            ShowCurrentHotkey();
            onSettingsChanged();
        }
        else
        {
            RenderKeycaps(mods, vk, pending: true);
            ShowHotkeyMessage($"{Hotkeys.Format(mods, vk)} is already used by another app. Try another.", error: true);
        }
    }

    protected override void OnPreviewKeyUp(System.Windows.Input.KeyEventArgs e)
    {
        if (!capturing)
        { base.OnPreviewKeyUp(e); return; }
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (IsModifierKey(key))
            RenderKeycaps(CurrentMods(), 0, pending: true);
    }

    // ---------- Excluded apps ----------

    void AddExcludedFromInput()
    {
        string raw = ExcludedInput.Text.Trim();
        if (string.IsNullOrEmpty(raw))
            return;
        Engine.SetExcluded(raw, true);
        ExcludedInput.Clear();
        SyncFromEngine();
        onSettingsChanged();
    }

    void Add_Click(object sender, RoutedEventArgs e) => AddExcludedFromInput();

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (ExcludedList.SelectedItem is string app)
        {
            Engine.SetExcluded(app, false);
            SyncFromEngine();
            onSettingsChanged();
        }
    }

    void ExcludedInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            AddExcludedFromInput();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Hide instead of closing so the tray app keeps running in the background.
        e.Cancel = true;
        if (capturing)
            CancelCapture();
        Hide();
    }
}

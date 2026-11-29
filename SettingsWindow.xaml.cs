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
using WpfColor = System.Windows.Media.Color;

namespace ScrollSmooth;

public partial class SettingsWindow : Window
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    readonly Action onSettingsChanged;
    readonly Func<uint, uint, bool> applyHotkey;
    readonly Action suspendHotkey;
    readonly DispatcherTimer saveTimer;
    IntPtr hwnd;
    bool hasMica;
    bool syncing;
    bool capturing;

    // Glide curve graph
    const double AxisMs = 1500;
    Ellipse? curveDot;
    readonly Stopwatch dotClock = new();
    bool dotRunning;
    double dotEndMs;

    public SettingsWindow(Action onSettingsChanged, Func<uint, uint, bool> applyHotkey, Action suspendHotkey)
    {
        this.onSettingsChanged = onSettingsChanged;
        this.applyHotkey = applyHotkey;
        this.suspendHotkey = suspendHotkey;

        // Prevent XAML slider Minimum/Maximum initialization from firing ValueChanged before all controls exist.
        syncing = true;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height; // content scrolls if the screen is too short

        saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        saveTimer.Tick += (_, _) =>
        {
            saveTimer.Stop();
            Engine.S.Save();
        };

        ApplyTheme();
        Theme.Changed += ApplyTheme;

        BuildTestRows();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
                PlayIntro();
        };
        Deactivated += (_, _) =>
        {
            if (capturing)
                CancelCapture();
        };

        SyncFromEngine();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        hwnd = new WindowInteropHelper(this).Handle;
        ApplyCaptionTheme();

        // Windows 11 Mica backdrop behind the whole window (title row included).
        int mica = 2;
        hasMica = DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, ref mica, sizeof(int)) == 0;
        if (hasMica)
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

    // ---------- Theme ----------

    static readonly Dictionary<string, (string Dark, string Light)> Tokens = new()
    {
        ["WindowBg"] = ("#202020", "#F3F3F3"),
        ["TextPrimary"] = ("#FFFFFF", "#E4000000"),
        ["TextSecondary"] = ("#C5FFFFFF", "#9E000000"),
        ["TextTertiary"] = ("#87FFFFFF", "#72000000"),
        ["ErrorText"] = ("#FF99A4", "#C42B1C"),
        ["CardBg"] = ("#0DFFFFFF", "#B3FFFFFF"),
        ["CardBgHover"] = ("#12FFFFFF", "#E6FFFFFF"),
        ["CardStroke"] = ("#1A000000", "#0F000000"),
        ["DividerBrush"] = ("#33000000", "#0F000000"),
        ["ControlFill"] = ("#0FFFFFFF", "#B3FFFFFF"),
        ["ControlFillHover"] = ("#15FFFFFF", "#80F9F9F9"),
        ["ControlFillPressed"] = ("#08FFFFFF", "#4DF9F9F9"),
        ["ControlStroke"] = ("#17FFFFFF", "#1A000000"),
        ["AccentStroke"] = ("#14FFFFFF", "#14FFFFFF"),
        ["HoverOverlay"] = ("#0CFFFFFF", "#08000000"),
        ["InsetBg"] = ("#26000000", "#0A000000"),
        ["InsetStroke"] = ("#0DFFFFFF", "#0F000000"),
        ["StrongFill"] = ("#8BFFFFFF", "#72000000"),
        ["ToggleRailStroke"] = ("#C5FFFFFF", "#9E000000"),
        ["ToggleRailFill"] = ("#19000000", "#05000000"),
        ["ToggleRailHover"] = ("#0FFFFFFF", "#0F000000"),
        ["ToggleKnob"] = ("#C5FFFFFF", "#9E000000"),
        ["SliderThumb"] = ("#454545", "#FFFFFF"),
        ["SliderThumbStroke"] = ("#18FFFFFF", "#1A000000"),
        ["PopupBg"] = ("#2C2C2C", "#F9F9F9"),
        ["PopupStroke"] = ("#1AFFFFFF", "#0F000000"),
        ["InputFocusBg"] = ("#B31E1E1E", "#FFFFFF"),
        ["InputUnderline"] = ("#8BFFFFFF", "#72000000"),
        ["ScrollThumb"] = ("#5AFFFFFF", "#72000000"),
        ["ScrollThumbHover"] = ("#8BFFFFFF", "#9E000000"),
        ["GridLine"] = ("#14FFFFFF", "#14000000"),
        ["RowStroke"] = ("#1A000000", "#0F000000"),
    };

    static WpfColor Hex(string hex) => (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);

    static WpfColor ToWpf(System.Drawing.Color c, byte alpha = 255) => WpfColor.FromArgb(alpha, c.R, c.G, c.B);

    void SetBrush(string key, WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Resources[key] = brush;
    }

    System.Windows.Media.Brush R(string key) => (System.Windows.Media.Brush)Resources[key];

    // Swaps every theme brush; DynamicResource references in the XAML update on their own.
    void ApplyTheme()
    {
        bool dark = Theme.IsDark;
        foreach (var (key, value) in Tokens)
            SetBrush(key, Hex(dark ? value.Dark : value.Light));

        SetBrush("Accent", ToWpf(Theme.Accent));
        SetBrush("OnAccent", ToWpf(Theme.OnAccent));
        SetBrush("AccentSubtle", ToWpf(Theme.Accent, (byte)(dark ? 0x38 : 0x30)));

        if (hwnd != IntPtr.Zero)
            ApplyCaptionTheme();
        DrawCurve();
    }

    // Light or dark caption buttons and Mica tint.
    void ApplyCaptionTheme()
    {
        int dark = Theme.IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        if (hasMica)
            Background = System.Windows.Media.Brushes.Transparent;
    }

    void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || !IsInitialized || ThemeCombo.SelectedItem is not ComboBoxItem { Tag: string theme })
            return;
        Engine.S.Theme = theme;
        Engine.S.Save();
        Theme.Refresh();
    }

    void AccentToggle_Changed(object sender, RoutedEventArgs e)
    {
        AccentLabel.Text = AccentToggle.IsChecked == true ? "On" : "Off";
        if (syncing || !IsInitialized)
            return;
        Engine.S.UseSystemAccent = AccentToggle.IsChecked == true;
        Engine.S.Save();
        Theme.Refresh();
    }

    // ---------- Intro ----------

    // Cards rise and fade in one after another each time the window opens.
    void PlayIntro()
    {
        var items = new List<FrameworkElement> { Banner };
        int rows = Math.Max(LeftColumn.Children.Count, RightColumn.Children.Count);
        for (int i = 0; i < rows; i++)
        {
            if (i < LeftColumn.Children.Count)
                items.Add((FrameworkElement)LeftColumn.Children[i]);
            if (i < RightColumn.Children.Count)
                items.Add((FrameworkElement)RightColumn.Children[i]);
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        for (int i = 0; i < items.Count; i++)
        {
            var el = items[i];
            if (el.RenderTransform is not TranslateTransform shift)
                el.RenderTransform = shift = new TranslateTransform();
            var delay = TimeSpan.FromMilliseconds(i * 45);
            el.Opacity = 0;
            el.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { BeginTime = delay });
            shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(420)) { BeginTime = delay, EasingFunction = ease });
        }
    }

    // ---------- Live test ----------

    // Rows with clear edges so you can see how smooth the motion is.
    void BuildTestRows()
    {
        for (int i = 1; i <= 40; i++)
        {
            bool mark = i % 5 == 0;
            var row = new Grid();
            row.Children.Add(new TextBlock
            {
                Text = $"Row {i:00}",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0)
            });
            var hint = new TextBlock
            {
                Text = mark ? "Landmark" : "Scroll to test",
                FontSize = 12,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0)
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, mark ? "TextSecondary" : "TextTertiary");
            row.Children.Add(hint);

            var border = new Border
            {
                Height = 44,
                Margin = new Thickness(0, 0, 0, 4),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Child = row
            };
            border.SetResourceReference(Border.BackgroundProperty, mark ? "AccentSubtle" : "ControlFill");
            border.SetResourceReference(Border.BorderBrushProperty, "RowStroke");
            TestPanel.Children.Add(border);
        }
    }

    // WPF's ScrollViewer ignores wheel magnitude (every event = one fixed step), which would make
    // tiny smoothed events scroll far too fast. Scroll by the actual delta so this area shows the real feel.
    void TestScroll_Wheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        double next = TestScroll.VerticalOffset - e.Delta * 0.8;
        TestScroll.ScrollToVerticalOffset(Math.Clamp(next, 0, TestScroll.ScrollableHeight));
        StartCurveDot();
    }

    // Same delta-based scrolling for the page itself (only matters on short screens).
    void PageScroll_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (IsInside(e.OriginalSource, TestScroll) || IsInside(e.OriginalSource, ExcludedList))
            return; // those scroll themselves
        if (PageScroll.ScrollableHeight <= 0)
            return;
        e.Handled = true;
        double next = PageScroll.VerticalOffset - e.Delta * 0.8;
        PageScroll.ScrollToVerticalOffset(Math.Clamp(next, 0, PageScroll.ScrollableHeight));
    }

    static bool IsInside(object source, DependencyObject container)
    {
        for (var d = source as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
        {
            if (d == container)
                return true;
        }
        return false;
    }

    // ---------- Sync ----------

    void UpdateStatus()
    {
        bool on = Engine.S.Enabled;
        StatusDot.SetResourceReference(Shape.FillProperty, on ? "Accent" : "TextTertiary");
        StatusText.Text = on ? "Active" : "Paused";
        ToggleLabel.Text = on ? "On" : "Off";
    }

    void UpdateFeelText()
    {
        GlideValue.Text = BannerGlide.Text = $"{Engine.S.GlideMs:0} ms";
        DistanceValue.Text = BannerDistance.Text = $"{Engine.S.Distance:0.0}x";
        AccelValue.Text = BannerAccel.Text = $"{Engine.S.MaxAcceleration:0.0}x";
    }

    public void SyncFromEngine()
    {
        syncing = true;
        EnabledToggle.IsChecked = Engine.S.Enabled;
        UpdateStatus();

        GlideSlider.Value = Math.Clamp(Engine.S.GlideMs, GlideSlider.Minimum, GlideSlider.Maximum);
        DistanceSlider.Value = Math.Clamp(Engine.S.Distance * 10, DistanceSlider.Minimum, DistanceSlider.Maximum);
        AccelSlider.Value = Math.Clamp(Engine.S.MaxAcceleration * 10, AccelSlider.Minimum, AccelSlider.Maximum);
        UpdateFeelText();
        RememberCustom(); // e.g. values typed into settings.json
        UpdatePresetHighlights();

        CurveCombo.SelectedItem = FindItem(CurveCombo, Engine.S.Curve);
        UpdateCurveDesc();
        DrawCurve();

        ThemeCombo.SelectedItem = FindItem(ThemeCombo, Engine.S.Theme);
        AccentToggle.IsChecked = Engine.S.UseSystemAccent;
        AccentLabel.Text = Engine.S.UseSystemAccent ? "On" : "Off";

        ExcludedList.Items.Clear();
        foreach (var app in Engine.S.ExcludedApps)
            ExcludedList.Items.Add(app);
        ExcludedEmpty.Visibility = ExcludedList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!capturing)
            ShowCurrentHotkey();

        syncing = false;
    }

    static object FindItem(System.Windows.Controls.ComboBox combo, string tag) =>
        combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? combo.Items[0];

    System.Windows.Controls.Button[] PresetButtons => new[] { SnappyBtn, BalancedBtn, ButteryBtn };

    static (double GlideMs, double Distance) PresetValues(System.Windows.Controls.Button btn)
    {
        var parts = ((string)btn.Tag).Split(',');
        return (double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    static bool Matches((double GlideMs, double Distance) preset) =>
        Math.Abs(Engine.S.GlideMs - preset.GlideMs) < 0.5 && Math.Abs(Engine.S.Distance - preset.Distance) < 0.05;

    // Lights up the matching preset, or Custom when the sliders don't match any of them.
    void UpdatePresetHighlights()
    {
        bool anyPreset = false;
        foreach (var btn in PresetButtons)
        {
            bool active = Matches(PresetValues(btn));
            anyPreset |= active;
            Highlight(btn, active);
        }
        Highlight(CustomBtn, !anyPreset);
        CustomBtn.IsEnabled = !anyPreset || Engine.S.CustomGlideMs != null;
        CustomBtn.ToolTip = Engine.S.CustomGlideMs is { } ms && Engine.S.CustomDistance is { } dist
            ? $"Your own settings: {ms:0} ms, {dist:0.0}x"
            : "Move a slider to make your own setting";
    }

    static void Highlight(System.Windows.Controls.Button btn, bool active)
    {
        btn.SetResourceReference(BackgroundProperty, active ? "Accent" : "ControlFill");
        btn.SetResourceReference(BorderBrushProperty, active ? "AccentStroke" : "ControlStroke");
        btn.SetResourceReference(ForegroundProperty, active ? "OnAccent" : "TextPrimary");
    }

    // Remembers slider values that aren't a preset, so Custom can bring them back later.
    void RememberCustom()
    {
        if (PresetButtons.Any(b => Matches(PresetValues(b))))
            return;
        Engine.S.CustomGlideMs = Engine.S.GlideMs;
        Engine.S.CustomDistance = Engine.S.Distance;
    }

    void Custom_Click(object sender, RoutedEventArgs e)
    {
        if (Engine.S.CustomGlideMs is not { } ms || Engine.S.CustomDistance is not { } dist)
            return;
        Engine.S.GlideMs = ms;
        Engine.S.Distance = dist;
        Engine.S.Save();
        SyncFromEngine();
        StartCurveDot();
        onSettingsChanged();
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
        Engine.S.Distance = Math.Round(DistanceSlider.Value) / 10.0;
        Engine.S.MaxAcceleration = Math.Round(AccelSlider.Value) / 10.0;
        RememberCustom();
        UpdateFeelText();
        UpdatePresetHighlights();
        if (sender == GlideSlider)
            DrawCurve();
        saveTimer.Stop();
        saveTimer.Start();
    }

    // ---------- Glide curve ----------

    void CurveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || !IsInitialized || CurveCombo.SelectedItem is not ComboBoxItem { Tag: string curve })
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
        var accent = ToWpf(Theme.Accent);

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
                Stroke = R("GridLine"),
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
                Foreground = R("TextTertiary")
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
            Fill = new LinearGradientBrush(WpfColor.FromArgb(0x50, accent.R, accent.G, accent.B),
                                           WpfColor.FromArgb(0x00, accent.R, accent.G, accent.B), 90)
        });
        CurveCanvas.Children.Add(new Polyline
        {
            Points = pts,
            Stroke = R("Accent"),
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round
        });

        curveDot = new Ellipse
        {
            Width = 12,
            Height = 12,
            Fill = R("Accent"),
            Stroke = Theme.IsDark ? System.Windows.Media.Brushes.White : R("SliderThumb"),
            StrokeThickness = 2,
            Visibility = dotRunning ? Visibility.Visible : Visibility.Hidden,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = accent,
                BlurRadius = 12,
                ShadowDepth = 0,
                Opacity = 0.9
            }
        };
        CurveCanvas.Children.Add(curveDot);
        PlaceDot();
    }

    // Animate a dot along the curve to show one scroll's motion.
    // Once started it always runs to the end; new scrolls during the run don't restart it.
    void StartCurveDot()
    {
        if (dotRunning)
            return;

        // Finish when the curve has settled (or the graph ends), then linger briefly.
        dotEndMs = AxisMs;
        for (double t = 0; t <= AxisMs; t += 10)
        {
            if (Engine.CurveProgress(Engine.S.Curve, Engine.S.GlideMs, t) >= 0.995)
            {
                dotEndMs = t;
                break;
            }
        }

        dotClock.Restart();
        dotRunning = true;
        CompositionTarget.Rendering += OnRenderDot;
        if (curveDot != null)
            curveDot.Visibility = Visibility.Visible;
    }

    void OnRenderDot(object? sender, EventArgs e)
    {
        if (dotClock.ElapsedMilliseconds > dotEndMs + 300)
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
        double t = Math.Min(dotClock.Elapsed.TotalMilliseconds, dotEndMs);
        var p = CurvePoint(PlotRect(), t);
        Canvas.SetLeft(curveDot, p.X - curveDot.Width / 2);
        Canvas.SetTop(curveDot, p.Y - curveDot.Height / 2);
    }

    // ---------- Hotkey ----------

    void ShowCurrentHotkey()
    {
        RenderKeycaps(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey, pending: false);
        BannerHotkey.Text = Hotkeys.Format(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey) + " to toggle";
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
            var text = new TextBlock
            {
                Text = part,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, pending ? "TextPrimary" : "OnAccent");

            var cap = new Border
            {
                MinWidth = 28,
                Padding = new Thickness(8, 4, 8, 5),
                Margin = new Thickness(4, 0, 0, 0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Child = text
            };
            cap.SetResourceReference(Border.BackgroundProperty, pending ? "ControlFill" : "Accent");
            cap.SetResourceReference(Border.BorderBrushProperty, pending ? "Accent" : "AccentStroke");
            HotkeyKeys.Children.Add(cap);
        }
    }

    void ShowHotkeyMessage(string text, bool error)
    {
        HotkeyMessage.Text = text;
        HotkeyMessage.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorText" : "TextSecondary");
        HotkeyMessage.Visibility = Visibility.Visible;
    }

    void EditHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (capturing)
        {
            CancelCapture();
            return;
        }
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
        {
            base.OnPreviewKeyDown(e);
            return;
        }
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        uint mods = CurrentMods();

        if (key == Key.Escape && mods == 0)
        {
            CancelCapture();
            return;
        }
        if (IsModifierKey(key))
        {
            RenderKeycaps(mods, 0, pending: true);
            return;
        }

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
        {
            base.OnPreviewKeyUp(e);
            return;
        }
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

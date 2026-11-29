using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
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

    // Navigation
    readonly Dictionary<string, FrameworkElement> pages;
    static readonly Dictionary<string, string> PageTitles = new()
    {
        ["Home"] = "Home",
        ["Feel"] = "Scroll feel",
        ["Shortcut"] = "Shortcut",
        ["Apps"] = "Excluded apps",
        ["Personalize"] = "Personalization",
        ["About"] = "About",
    };
    readonly Stack<string> history = new();
    string currentPage = "Home";
    bool navSyncing;
    bool feelNarrow;

    // Controls that appear on more than one page
    readonly List<ToggleButton> presetToggles = new();
    readonly List<System.Windows.Controls.RadioButton> themeTiles = new();

    // Find a setting
    sealed record SearchEntry(string Title, string Page, string Keywords, FrameworkElement Target);
    readonly List<SearchEntry> searchIndex = new();

    readonly Dictionary<string, ImageSource> iconCache = new(StringComparer.OrdinalIgnoreCase);

    // Glide curve graph
    const double AxisMs = 1500;
    Ellipse? curveDot;
    readonly Stopwatch dotClock = new();
    bool dotRunning;
    double dotEndMs;

    // The accent colors offered in Windows Settings > Personalization > Colors.
    static readonly string[] WindowsColors =
    {
        "#FFB900", "#FF8C00", "#F7630C", "#CA5010", "#DA3B01", "#EF6950", "#D13438", "#FF4343",
        "#E74856", "#E81123", "#EA005E", "#C30052", "#E3008C", "#BF0077", "#C239B3", "#9A0089",
        "#0078D4", "#0063B1", "#8E8CD8", "#6B69D6", "#8764B8", "#744DA9", "#B146C2", "#881798",
        "#0099BC", "#2D7D9A", "#00B7C3", "#038387", "#00B294", "#018574", "#00CC6A", "#10893E",
        "#7A7574", "#5D5A58", "#68768A", "#515C6B", "#567C73", "#486860", "#498205", "#107C10",
        "#767676", "#4C4A48", "#69797E", "#4A5459", "#647C64", "#525E54", "#847545", "#7E735F",
    };

    public SettingsWindow(Action onSettingsChanged, Func<uint, uint, bool> applyHotkey, Action suspendHotkey)
    {
        this.onSettingsChanged = onSettingsChanged;
        this.applyHotkey = applyHotkey;
        this.suspendHotkey = suspendHotkey;

        // Prevent XAML slider Minimum/Maximum initialization from firing ValueChanged before all controls exist.
        syncing = true;
        InitializeComponent();
        FitToWorkArea();

        pages = new()
        {
            ["Home"] = HomePage,
            ["Feel"] = FeelPage,
            ["Shortcut"] = ShortcutPage,
            ["Apps"] = AppsPage,
            ["Personalize"] = PersonalizePage,
            ["About"] = AboutPage,
        };

        saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        saveTimer.Tick += (_, _) =>
        {
            saveTimer.Stop();
            Engine.S.Save();
        };

        CollectSharedControls();
        BuildSwatches();
        BuildTestRows();
        BuildSearchIndex();
        ShowVersion();
        SettingsFileCard.Description = Settings.FilePath;

        ApplyTheme();
        Theme.Changed += ApplyTheme;

        Loaded += (_, _) => MovePill(NavHome, animate: false);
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

        NavHome.IsChecked = true;
        SyncFromEngine();
    }

    void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width - 48);
        Height = Math.Min(Height, area.Height - 48);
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
            RootGrid.RowDefinitions[0].Height = new GridLength(8);
        }
    }

    // A maximized window with a custom frame hangs over the screen edge by the frame width.
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        RootGrid.Margin = WindowState == WindowState.Maximized && hasMica ? new Thickness(8) : new Thickness(0);
    }

    // The mouse's back button goes back, like in Settings.
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (e.ChangedButton == MouseButton.XButton1)
        {
            GoBack();
            e.Handled = true;
        }
    }

    void CollectSharedControls()
    {
        foreach (var obj in LogicalDescendants(this))
        {
            if (obj is ToggleButton { Tag: string tag } toggle && obj is not System.Windows.Controls.CheckBox
                && obj is not System.Windows.Controls.RadioButton && (tag == "custom" || tag.Contains(',')))
                presetToggles.Add(toggle);
            else if (obj is System.Windows.Controls.RadioButton { GroupName: "HomeTheme" or "PageTheme" } tile)
                themeTiles.Add(tile);
        }
        foreach (var canvas in SparkCanvases())
            canvas.SizeChanged += (_, _) => DrawSparklines();
    }

    static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var d in LogicalDescendants(child))
                yield return d;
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
        ["CardBgSecondary"] = ("#08FFFFFF", "#80F6F6F6"),
        ["CardStroke"] = ("#1A000000", "#0F000000"),
        ["DividerBrush"] = ("#33000000", "#0F000000"),
        ["ControlFill"] = ("#0FFFFFFF", "#B3FFFFFF"),
        ["ControlFillHover"] = ("#15FFFFFF", "#80F9F9F9"),
        ["ControlFillPressed"] = ("#08FFFFFF", "#4DF9F9F9"),
        ["ControlStroke"] = ("#17FFFFFF", "#1A000000"),
        ["AccentStroke"] = ("#14FFFFFF", "#14FFFFFF"),
        ["HoverOverlay"] = ("#0CFFFFFF", "#08000000"),
        ["NavSelected"] = ("#0FFFFFFF", "#0A000000"),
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
        ["InfoBg"] = ("#08FFFFFF", "#80F6F6F6"),
        ["InfoErrorBg"] = ("#442726", "#FDE7E9"),
        ["BezelStand"] = ("#3A3A3A", "#C4C4C4"),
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
        SetBrush("AccentText", ToWpf(Theme.AccentText));
        SetBrush("OnAccent", ToWpf(Theme.OnAccent));
        SetBrush("AccentSubtle", ToWpf(Theme.Accent, (byte)(dark ? 0x30 : 0x28)));

        if (hwnd != IntPtr.Zero)
            ApplyCaptionTheme();
        DrawCurve();
        DrawSparklines();
    }

    // Light or dark caption buttons and Mica tint.
    void ApplyCaptionTheme()
    {
        int dark = Theme.IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));

        // With "Show accent color on title bars" on, Windows paints its accent over the title row.
        // Keep the title row the same as the rest of the window, and the border a neutral theme gray.
        int noCaptionColor = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(hwnd, 35 /* DWMWA_CAPTION_COLOR */, ref noCaptionColor, sizeof(int));
        int border = Theme.IsDark ? 0x003A3A3A : 0x00D6D6D6; // COLORREF (0x00BBGGRR)
        DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, ref border, sizeof(int));

        if (hasMica)
            Background = System.Windows.Media.Brushes.Transparent;
    }

    void ThemeTile_Checked(object sender, RoutedEventArgs e)
    {
        if (syncing || sender is not System.Windows.Controls.RadioButton { Tag: string theme })
            return;
        Engine.S.Theme = theme;
        Engine.S.Save();
        SyncThemeTiles(); // the matching tile on the other page
        Theme.Refresh();
    }

    void SyncThemeTiles()
    {
        bool was = syncing;
        syncing = true;
        foreach (var tile in themeTiles)
            tile.IsChecked = (string)tile.Tag == Engine.S.Theme;
        syncing = was;
    }

    void BuildSwatches()
    {
        var swatchStyle = (Style)FindResource("Swatch");
        foreach (var hex in WindowsColors)
        {
            var color = Hex(hex);
            double luma = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255;
            var swatch = new System.Windows.Controls.RadioButton
            {
                Style = swatchStyle,
                Tag = hex,
                Background = new SolidColorBrush(color),
                Foreground = luma > 0.6 ? System.Windows.Media.Brushes.Black : System.Windows.Media.Brushes.White,
                ToolTip = hex
            };
            swatch.Checked += Swatch_Checked;
            SwatchPanel.Children.Add(swatch);
        }
    }

    void Swatch_Checked(object sender, RoutedEventArgs e)
    {
        if (syncing || sender is not System.Windows.Controls.RadioButton { Tag: string hex })
            return;
        Engine.S.UseSystemAccent = false;
        Engine.S.AccentColor = hex;
        Engine.S.Save();
        SyncAccent();
        Theme.Refresh();
    }

    void AccentModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || AccentModeCombo.SelectedItem is not ComboBoxItem { Tag: string mode })
            return;
        Engine.S.UseSystemAccent = mode == "System";
        Engine.S.Save();
        SyncAccent();
        Theme.Refresh();
    }

    void SyncAccent()
    {
        bool was = syncing;
        syncing = true;
        bool auto = Engine.S.UseSystemAccent;
        AccentModeCombo.SelectedIndex = auto ? 0 : 1;
        string current = Engine.S.AccentColor ?? Theme.WindowsBlueHex;
        foreach (var swatch in SwatchPanel.Children.OfType<System.Windows.Controls.RadioButton>())
            swatch.IsChecked = !auto && string.Equals((string)swatch.Tag, current, StringComparison.OrdinalIgnoreCase);
        AccentHint.Text = auto
            ? "Following your Windows accent color. Pick a color to use your own instead."
            : "Using your own color. Switch to Automatic to follow Windows again.";
        syncing = was;
    }

    // ---------- Navigation ----------

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!navSyncing && sender is System.Windows.Controls.RadioButton { Uid: { Length: > 0 } page })
            Navigate(page);
    }

    void Navigate(string page, bool remember = true)
    {
        if (page == currentPage || !pages.ContainsKey(page))
            return;
        if (remember)
            history.Push(currentPage);

        pages[currentPage].Visibility = Visibility.Collapsed;
        currentPage = page;
        var target = pages[page];
        target.Visibility = Visibility.Visible;
        PageTitle.Text = PageTitles[page];
        BackBtn.IsEnabled = history.Count > 0;

        var nav = NavItems.Children.OfType<System.Windows.Controls.RadioButton>().First(r => r.Uid == page);
        navSyncing = true;
        nav.IsChecked = true;
        navSyncing = false;
        MovePill(nav, animate: true);

        PageScroll.ScrollToVerticalOffset(0);
        Slide(PageTitle, 0, 0, 12, 260);
        PlayEntrance(target, 30);
        if (page == "About")
            RefreshStartup();
    }

    void GoBack()
    {
        if (history.Count > 0)
            Navigate(history.Pop(), remember: false);
    }

    void Back_Click(object sender, RoutedEventArgs e) => GoBack();
    void GoFeel_Click(object sender, RoutedEventArgs e) => Navigate("Feel");
    void GoShortcut_Click(object sender, RoutedEventArgs e) => Navigate("Shortcut");
    void GoApps_Click(object sender, RoutedEventArgs e) => Navigate("Apps");
    void GoPersonalize_Click(object sender, RoutedEventArgs e) => Navigate("Personalize");

    // Slides the accent pill to the selected item, stretching it on the way like WinUI does.
    void MovePill(FrameworkElement item, bool animate)
    {
        if (!item.IsLoaded || item.ActualHeight == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => MovePill(item, false));
            return;
        }
        double y = item.TranslatePoint(new System.Windows.Point(0, (item.ActualHeight - NavPill.Height) / 2), NavHost).Y;
        if (!animate)
        {
            NavPillShift.BeginAnimation(TranslateTransform.YProperty, null);
            NavPillShift.Y = y;
            return;
        }
        var duration = TimeSpan.FromMilliseconds(380);
        NavPillShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, duration)
        {
            EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseInOut, Exponent = 5 }
        });
        var stretch = new DoubleAnimationUsingKeyFrames { Duration = duration };
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0)));
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame(2.2, KeyTime.FromPercent(0.45)));
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(1)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        NavPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, stretch);
    }

    // ---------- Motion ----------

    static void Slide(FrameworkElement el, int delayMs, double dx, double dy, int durationMs = 420)
    {
        if (el.RenderTransform is not TranslateTransform shift)
            el.RenderTransform = shift = new TranslateTransform();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        el.BeginAnimation(OpacityProperty, Ramp(0, 1, delayMs, Math.Min(260, durationMs), null));
        shift.BeginAnimation(TranslateTransform.XProperty, Ramp(dx, 0, delayMs, durationMs, ease));
        shift.BeginAnimation(TranslateTransform.YProperty, Ramp(dy, 0, delayMs, durationMs, ease));
    }

    // Holds the start value from the very first frame through the stagger delay, then animates.
    // (A plain animation with a BeginTime leaves the element fully visible until the delay ends,
    // so it would flash in, vanish, then fade in.)
    static DoubleAnimationUsingKeyFrames Ramp(double from, double to, int delayMs, int durationMs, IEasingFunction? ease)
    {
        var ramp = new DoubleAnimationUsingKeyFrames();
        ramp.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (delayMs > 0)
            ramp.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delayMs))));
        ramp.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delayMs + durationMs)), ease));
        return ramp;
    }

    // Page content rises into place a piece at a time.
    void PlayEntrance(FrameworkElement page, int delayMs)
    {
        var parts = new List<FrameworkElement>();
        void Add(FrameworkElement el)
        {
            if (el == FeelLeft)
                foreach (var child in FeelLeft.Children.OfType<FrameworkElement>())
                    parts.Add(child);
            else if (el.Visibility == Visibility.Visible)
                parts.Add(el);
        }
        if (page is System.Windows.Controls.Panel panel)
            foreach (var child in panel.Children.OfType<FrameworkElement>())
                Add(child);
        else
            parts.Add(page);

        for (int i = 0; i < parts.Count; i++)
            Slide(parts[i], delayMs + Math.Min(i, 10) * 28, 0, 28);
    }

    void PlayIntro()
    {
        int i = 0;
        foreach (var el in NavPane.Children.OfType<FrameworkElement>())
            Slide(el, i++ * 50, -18, 0, 460);
        Slide(PageTitle, 40, 0, 14, 380);
        PlayEntrance(pages[currentPage], 80);
    }

    static void Pulse(FrameworkElement el)
    {
        var pulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1200) };
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.35, KeyTime.FromPercent(0.2)));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0.45)));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.35, KeyTime.FromPercent(0.7)));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(1)));
        el.BeginAnimation(OpacityProperty, pulse);
    }

    // ---------- Find a setting ----------

    void BuildSearchIndex()
    {
        void Add(string title, string page, FrameworkElement target, string keywords) =>
            searchIndex.Add(new SearchEntry(title, page, keywords, target));

        Add("Smooth scrolling", "Home", MasterCard, "on off enable disable pause resume toggle");
        Add("Presets", "Feel", PresetGrid, "snappy balanced buttery custom feel");
        Add("Glide smoothness", "Feel", GlideCard, "duration time length buttery smooth");
        Add("Scroll distance", "Feel", DistanceCard, "speed far lines notch amount");
        Add("Max acceleration", "Feel", AccelCard, "fast flick speed boost");
        Add("Glide curve", "Feel", CurveExpander, "spring ease linear natural steady quick start graph");
        Add("Live test", "Feel", TestCard, "try preview test");
        Add("Toggle shortcut", "Shortcut", HotkeyCard, "hotkey keyboard keys ctrl alt");
        Add("Add an excluded app", "Apps", AddAppCard, "exclude games skip ignore block disable");
        Add("Choose from open apps", "Apps", PickAppCard, "running exclude process games");
        Add("App mode", "Personalize", ThemeCard, "theme dark light mode system");
        Add("Accent color", "Personalize", AccentExpander, "colour color highlight blue");
        Add("Start with Windows", "About", StartupCard, "startup boot sign in login launch");
        Add("Edit settings file", "About", SettingsFileCard, "json config file");
        Add("Mouse settings", "About", MouseCard, "windows wheel lines mouse");
        Add("Version", "About", AboutHero, "about version build");
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSearch();

    void SearchBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (SearchBox.Text.Length > 0)
            UpdateSearch();
    }

    void UpdateSearch()
    {
        string query = SearchBox.Text.Trim();
        SearchResults.Items.Clear();
        if (query.Length == 0)
        {
            SearchPopup.IsOpen = false;
            return;
        }

        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = searchIndex
            .Where(s => words.All(w => $"{s.Title} {s.Keywords} {PageTitles[s.Page]}".Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => s.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        if (hits.Count == 0)
        {
            var none = new TextBlock { Text = "No results" };
            none.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            SearchResults.Items.Add(new ListBoxItem { Content = none, IsEnabled = false });
        }
        foreach (var hit in hits)
        {
            var where = new TextBlock { Text = PageTitles[hit.Page], FontSize = 12 };
            where.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = hit.Title });
            content.Children.Add(where);
            SearchResults.Items.Add(new ListBoxItem { Content = content, Tag = hit });
        }
        if (hits.Count > 0)
            SearchResults.SelectedIndex = 0;
        SearchPopup.IsOpen = true;
    }

    void SearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!SearchPopup.IsOpen)
            return;
        int count = SearchResults.Items.Count;
        switch (e.Key)
        {
            case Key.Down:
                SearchResults.SelectedIndex = Math.Min(count - 1, SearchResults.SelectedIndex + 1);
                e.Handled = true;
                break;
            case Key.Up:
                SearchResults.SelectedIndex = Math.Max(0, SearchResults.SelectedIndex - 1);
                e.Handled = true;
                break;
            case Key.Enter:
                if (SearchResults.SelectedItem is ListBoxItem { Tag: SearchEntry hit })
                    GoToSetting(hit);
                e.Handled = true;
                break;
            case Key.Escape:
                SearchPopup.IsOpen = false;
                e.Handled = true;
                break;
        }
    }

    void SearchResults_Click(object sender, MouseButtonEventArgs e)
    {
        if (ItemFrom(e.OriginalSource) is { Tag: SearchEntry hit })
            GoToSetting(hit);
    }

    static ListBoxItem? ItemFrom(object source)
    {
        for (var d = source as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is ListBoxItem item)
                return item;
        }
        return null;
    }

    // Opens the page, scrolls the setting into view and outlines it.
    void GoToSetting(SearchEntry hit)
    {
        SearchPopup.IsOpen = false;
        SearchBox.Clear();
        Keyboard.ClearFocus();
        Navigate(hit.Page);
        if (hit.Target is SettingsExpander expander)
            expander.IsExpanded = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            hit.Target.BringIntoView();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (hit.Target is SettingsCard card)
                    card.Flash();
                else
                    Pulse(hit.Target);
            });
        });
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

    // Same delta-based scrolling for the pages themselves.
    void PageScroll_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (IsInside(e.OriginalSource, TestScroll))
            return; // scrolls itself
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

    // The live test sits beside the settings on wide windows and below them on narrow ones.
    void FeelPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = FeelPage.ActualWidth < 820;
        if (narrow == feelNarrow)
            return;
        feelNarrow = narrow;
        Grid.SetColumn(TestCard, narrow ? 0 : 2);
        Grid.SetRow(TestCard, narrow ? 1 : 0);
        Grid.SetColumnSpan(TestCard, narrow ? 3 : 1);
        Grid.SetColumnSpan(FeelLeft, narrow ? 3 : 1);
        FeelRightCol.Width = narrow ? new GridLength(0) : new GridLength(360);
        TestCard.Margin = narrow ? new Thickness(0, 24, 0, 0) : new Thickness(0);
        if (narrow)
            TestCard.Height = 440;
        else // as tall as the settings beside it (its rows would otherwise stretch the page)
            TestCard.SetBinding(HeightProperty, new System.Windows.Data.Binding(nameof(ActualHeight)) { Source = FeelLeft });
    }

    // ---------- Sync ----------

    void UpdateStatus()
    {
        bool on = Engine.S.Enabled;
        NavStatusDot.SetResourceReference(Shape.FillProperty, on ? "Accent" : "TextTertiary");
        HeroStatusDot.SetResourceReference(Shape.FillProperty, on ? "Accent" : "TextTertiary");
        NavStatusText.Text = on ? "Active" : "Paused";
        HeroStatusText.Text = on ? "Active" : "Paused";
        ToggleLabel.Text = on ? "On" : "Off";
    }

    void UpdateFeelText()
    {
        GlideValue.Text = HeroGlide.Text = $"{Engine.S.GlideMs:0} ms";
        DistanceValue.Text = HeroDistance.Text = $"{Engine.S.Distance:0.0}x";
        AccelValue.Text = HeroAccel.Text = $"{Engine.S.MaxAcceleration:0.0}x";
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
        DrawSparklines();

        SyncThemeTiles();
        SyncAccent();
        RebuildExcluded();
        RefreshStartup();

        if (!capturing)
            ShowCurrentHotkey();

        syncing = false;
    }

    static object FindItem(System.Windows.Controls.ComboBox combo, string tag) =>
        combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? combo.Items[0];

    static (double GlideMs, double Distance) PresetValues(string tag)
    {
        var parts = tag.Split(',');
        return (double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    static bool IsPresetTag(string tag) => tag.Contains(',');

    static bool Matches((double GlideMs, double Distance) preset) =>
        Math.Abs(Engine.S.GlideMs - preset.GlideMs) < 0.5 && Math.Abs(Engine.S.Distance - preset.Distance) < 0.05;

    static bool AnyPresetMatches() =>
        new[] { "140,1.2", "250,1.5", "420,1.8" }.Any(t => Matches(PresetValues(t)));

    // Lights up the matching preset, or Custom when the sliders don't match any of them.
    void UpdatePresetHighlights()
    {
        bool anyPreset = AnyPresetMatches();
        bool hasCustom = Engine.S.CustomGlideMs is not null && Engine.S.CustomDistance is not null;
        string customTip = hasCustom
            ? $"Your own settings: {Engine.S.CustomGlideMs:0} ms, {Engine.S.CustomDistance:0.0}x"
            : "Move a slider to make your own setting";
        foreach (var toggle in presetToggles)
        {
            string tag = (string)toggle.Tag;
            if (IsPresetTag(tag))
            {
                toggle.IsChecked = Matches(PresetValues(tag));
            }
            else
            {
                toggle.IsChecked = !anyPreset;
                toggle.IsEnabled = !anyPreset || hasCustom;
                toggle.ToolTip = customTip;
            }
        }
        CustomTileValues.Text = hasCustom ? $"{Engine.S.CustomGlideMs:0} ms · {Engine.S.CustomDistance:0.0}x" : "Move a slider";
    }

    // Remembers slider values that aren't a preset, so Custom can bring them back later.
    static void RememberCustom()
    {
        if (AnyPresetMatches())
            return;
        Engine.S.CustomGlideMs = Engine.S.GlideMs;
        Engine.S.CustomDistance = Engine.S.Distance;
    }

    void Custom_Click(object sender, RoutedEventArgs e)
    {
        if (Engine.S.CustomGlideMs is not { } ms || Engine.S.CustomDistance is not { } dist)
        {
            UpdatePresetHighlights();
            return;
        }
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
        if (sender is not FrameworkElement { Tag: string tag } || !IsPresetTag(tag))
            return;
        (Engine.S.GlideMs, Engine.S.Distance) = PresetValues(tag);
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
        {
            DrawCurve();
            DrawSparklines();
        }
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
        DrawSparklines();
        StartCurveDot();
    }

    void UpdateCurveDesc()
    {
        CurveExpander.Description = Engine.S.Curve switch
        {
            "EaseOut" => "Quick start: jumps off instantly, then a long soft fade",
            "Linear" => "Steady: constant speed, then a clean stop",
            _ => "Natural: springs up gently and settles softly",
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

    LinearGradientBrush AccentFade(byte alpha)
    {
        var accent = ToWpf(Theme.Accent);
        var brush = new LinearGradientBrush(WpfColor.FromArgb(alpha, accent.R, accent.G, accent.B),
                                            WpfColor.FromArgb(0, accent.R, accent.G, accent.B), 90);
        brush.Freeze();
        return brush;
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
        CurveCanvas.Children.Add(new Polygon { Points = fillPts, Fill = AccentFade(0x50) });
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

    IEnumerable<Canvas> SparkCanvases() =>
        PresetGrid.Children.OfType<ToggleButton>()
            .Select(t => (t.Content as StackPanel)?.Children.OfType<Canvas>().FirstOrDefault())
            .OfType<Canvas>();

    // A tiny glide curve on each preset tile, drawn with that preset's glide time.
    void DrawSparklines()
    {
        if (PresetGrid == null)
            return;
        foreach (var tile in PresetGrid.Children.OfType<ToggleButton>())
        {
            if ((tile.Content as StackPanel)?.Children.OfType<Canvas>().FirstOrDefault() is not { ActualWidth: > 0 } canvas)
                continue;
            string tag = (string)tile.Tag;
            double glide = IsPresetTag(tag) ? PresetValues(tag).GlideMs : Engine.S.CustomGlideMs ?? Engine.S.GlideMs;

            canvas.Children.Clear();
            double w = canvas.ActualWidth, h = canvas.ActualHeight;
            const double spanMs = 900;
            var pts = new PointCollection();
            for (int i = 0; i <= 60; i++)
            {
                double t = spanMs * i / 60;
                double p = Engine.CurveProgress(Engine.S.Curve, glide, t);
                pts.Add(new System.Windows.Point(w * i / 60, h - 1 - p * (h - 2)));
            }
            var fill = new PointCollection(pts) { new System.Windows.Point(w, h), new System.Windows.Point(0, h) };
            canvas.Children.Add(new Polygon { Points = fill, Fill = AccentFade(0x40) });
            canvas.Children.Add(new Polyline
            {
                Points = pts,
                Stroke = R("Accent"),
                StrokeThickness = 1.6,
                StrokeLineJoin = PenLineJoin.Round
            });
        }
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
        RenderKeycaps(HotkeyKeys, Engine.S.HotkeyModifiers, Engine.S.HotkeyKey, pending: false);
        RenderKeycaps(HomeKeys, Engine.S.HotkeyModifiers, Engine.S.HotkeyKey, pending: false, large: true);
        HeroHotkey.Text = Hotkeys.Format(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey) + " to toggle";
        EditHotkeyBtn.Content = "";
        EditHotkeyBtn.ToolTip = "Change shortcut";
        ResetHotkeyBtn.IsEnabled = !Hotkeys.IsDefault(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey);

        if (!Hotkeys.Active)
            ShowHotkeyMessage("This shortcut couldn't be registered. Another app may be using it.", error: true);
        else
            HotkeyInfo.Visibility = Visibility.Collapsed;
    }

    static void RenderKeycaps(System.Windows.Controls.Panel host, uint mods, uint vk, bool pending, bool large = false)
    {
        host.Children.Clear();
        var parts = Hotkeys.Parts(mods, vk).ToList();
        if (parts.Count == 0)
            parts.Add("…");
        foreach (var part in parts)
        {
            var text = new TextBlock
            {
                Text = part,
                FontSize = large ? 14 : 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, pending ? "TextPrimary" : "OnAccent");

            var cap = new Border
            {
                MinWidth = large ? 40 : 28,
                Padding = large ? new Thickness(12, 7, 12, 8) : new Thickness(8, 4, 8, 5),
                Margin = new Thickness(4, 0, 0, 0),
                CornerRadius = new CornerRadius(large ? 6 : 4),
                BorderThickness = new Thickness(1, 1, 1, large ? 3 : 2),
                Child = text
            };
            cap.SetResourceReference(Border.BackgroundProperty, pending ? "ControlFill" : "Accent");
            cap.SetResourceReference(Border.BorderBrushProperty, pending ? "Accent" : "AccentStroke");
            host.Children.Add(cap);
        }
    }

    void ShowHotkeyMessage(string text, bool error)
    {
        HotkeyMessage.Text = text;
        HotkeyInfo.SetResourceReference(Border.BackgroundProperty, error ? "InfoErrorBg" : "InfoBg");
        HotkeyInfoDot.SetResourceReference(Shape.FillProperty, error ? "ErrorText" : "Accent");
        HotkeyInfoGlyph.Text = error ? "!" : "i";
        HotkeyInfo.Visibility = Visibility.Visible;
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
        RenderKeycaps(HotkeyKeys, 0, 0, pending: true);
        EditHotkeyBtn.Content = "";
        EditHotkeyBtn.ToolTip = "Cancel";
        ShowHotkeyMessage("Press a new shortcut, like Ctrl + Alt + S. Esc cancels.", error: false);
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
            RenderKeycaps(HotkeyKeys, mods, 0, pending: true);
            return;
        }

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
            return;

        bool functionKey = vk is >= 0x70 and <= 0x87;
        if (!functionKey && (mods & (1 | 2 | 8)) == 0) // need Ctrl, Alt or Win (Shift alone would eat typing)
        {
            RenderKeycaps(HotkeyKeys, mods, vk, pending: true);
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
            RenderKeycaps(HotkeyKeys, mods, vk, pending: true);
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
            RenderKeycaps(HotkeyKeys, CurrentMods(), 0, pending: true);
    }

    // ---------- Excluded apps ----------

    void RebuildExcluded()
    {
        var apps = Engine.S.ExcludedApps;
        ExcludedPanel.Children.Clear();
        var iconButton = (Style)FindResource("IconButton");
        foreach (var app in apps)
        {
            var remove = new System.Windows.Controls.Button { Content = "", Style = iconButton, ToolTip = "Remove", Tag = app };
            remove.Click += RemoveApp_Click;
            var icon = AppIcon(app, out bool running);
            ExcludedPanel.Children.Add(new SettingsCard
            {
                Header = app,
                Description = running ? "Running now · normal scrolling" : "Normal scrolling when it runs",
                Icon = icon,
                Glyph = icon == null ? "" : null,
                Content = remove
            });
        }

        int count = apps.Count;
        ExcludedEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExcludedHeader.Text = count == 0 ? "Excluded apps" : $"Excluded apps ({count})";

        HomeAppsSummary.Text = count switch
        {
            0 => "None yet, so smoothing is on in every app.",
            1 => "1 app keeps its normal scrolling.",
            _ => $"{count} apps keep their normal scrolling.",
        };
        HomeAppsChips.Children.Clear();
        foreach (var app in apps.Take(5))
            HomeAppsChips.Children.Add(Chip(app, AppIcon(app, out _)));
        if (count > 5)
            HomeAppsChips.Children.Add(Chip($"+{count - 5} more", null));
    }

    static Border Chip(string text, ImageSource? icon)
    {
        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        if (icon != null)
            row.Children.Add(new System.Windows.Controls.Image { Source = icon, Width = 14, Height = 14, Margin = new Thickness(0, 0, 6, 0) });
        row.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var chip = new Border
        {
            Padding = new Thickness(10, 4, 10, 5),
            Margin = new Thickness(0, 0, 6, 6),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Child = row
        };
        chip.SetResourceReference(Border.BackgroundProperty, "ControlFill");
        chip.SetResourceReference(Border.BorderBrushProperty, "ControlStroke");
        return chip;
    }

    // The app's own icon, taken from its exe while it's running (remembered after that).
    ImageSource? AppIcon(string app, out bool running)
    {
        string name = app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app[..^4] : app;
        running = false;
        ImageSource? found = null;
        try
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    running = true;
                    if (found == null && !iconCache.ContainsKey(name))
                        found = TryIcon(p);
                }
            }
        }
        catch { }
        if (found != null)
            iconCache[name] = found;
        return iconCache.TryGetValue(name, out var cached) ? cached : null;
    }

    static ImageSource? TryIcon(Process p)
    {
        try
        {
            return p.MainModule?.FileName is { } path ? IconFromFile(path) : null;
        }
        catch { return null; } // e.g. elevated or protected processes
    }

    static ImageSource? IconFromFile(string path)
    {
        using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
        if (icon == null)
            return null;
        var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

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

    void RemoveApp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string app })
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

    static readonly HashSet<string> SystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost", "TextInputHost", "SystemSettings", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost",
    };

    // Lists open windowed apps that aren't excluded yet.
    void RunningBtn_Click(object sender, RoutedEventArgs e)
    {
        RunningList.Items.Clear();
        var apps = new List<(string Name, string Title, ImageSource? Icon)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int me = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id == me || p.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(p.MainWindowTitle))
                        continue;
                    if (SystemProcesses.Contains(p.ProcessName) || Engine.IsAppExcluded(p.ProcessName) || !seen.Add(p.ProcessName))
                        continue;
                    apps.Add((p.ProcessName, p.MainWindowTitle, TryIcon(p)));
                }
                catch { }
            }
        }

        foreach (var (name, title, icon) in apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            FrameworkElement glyph = icon != null
                ? new System.Windows.Controls.Image { Source = icon, Width = 20, Height = 20 }
                : new TextBlock { Text = "", FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16 };
            glyph.Margin = new Thickness(0, 0, 12, 0);
            glyph.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(glyph);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = name });
            var sub = new TextBlock { Text = title, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280 };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            text.Children.Add(sub);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            RunningList.Items.Add(new ListBoxItem { Content = row, Tag = name });
        }
        if (apps.Count == 0)
        {
            var none = new TextBlock { Text = "No other open apps" };
            none.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            RunningList.Items.Add(new ListBoxItem { Content = none, IsEnabled = false });
        }
        RunningPopup.IsOpen = true;
    }

    void RunningList_Click(object sender, MouseButtonEventArgs e)
    {
        if (ItemFrom(e.OriginalSource) is not { Tag: string name })
            return;
        RunningPopup.IsOpen = false;
        Engine.SetExcluded(name, true);
        SyncFromEngine();
        onSettingsChanged();
    }

    // ---------- About ----------

    void ShowVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(SettingsWindow).Assembly;
        string version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                         ?? asm.GetName().Version?.ToString() ?? "";
        int plus = version.IndexOf('+'); // drop the commit hash the SDK appends
        if (plus >= 0)
            version = version[..plus];
        bool preview = version.Contains('-');
#if PREVIEW
        preview = true;
#endif
        VersionText.Text = $"Version {version}";
        PreviewBadge.Visibility = AboutBadge.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
    }

    void RefreshStartup()
    {
        bool was = syncing;
        syncing = true;
        bool on = TrayContext.IsStartupOn();
        StartupToggle.IsChecked = on;
        StartupLabel.Text = on ? "On" : "Off";
        syncing = was;
    }

    void StartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool on = StartupToggle.IsChecked == true;
        StartupLabel.Text = on ? "On" : "Off";
        if (syncing || !IsInitialized)
            return;
        TrayContext.SetStartup(on);
    }

    void OpenSettingsFile_Click(object sender, RoutedEventArgs e)
    {
        if (!System.IO.File.Exists(Settings.FilePath))
            Engine.S.Save();
        Process.Start(new ProcessStartInfo(Settings.FilePath) { UseShellExecute = true });
    }

    void OpenMouseSettings_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("ms-settings:mousetouchpad") { UseShellExecute = true });

    protected override void OnClosing(CancelEventArgs e)
    {
        // Hide instead of closing so the tray app keeps running in the background.
        e.Cancel = true;
        if (capturing)
            CancelCapture();
        SearchPopup.IsOpen = false;
        RunningPopup.IsOpen = false;
        Hide();
    }
}

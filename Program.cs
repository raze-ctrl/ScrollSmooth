using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using Microsoft.Win32;

namespace ScrollSmooth;

// Settings are read and written with generated code: no reflection, so it keeps working in the
// trimmed release build (where reflection-based JSON is switched off) and starts up faster.
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Settings))]
partial class SettingsJson : JsonSerializerContext { }

// ---------- Presets (tray menu and Settings) ----------
public static class Presets
{
    public static readonly (string Name, double GlideMs, double Distance)[] All =
    {
        ("Snappy", 140, 1.2),
        ("Balanced", 250, 1.5),
        ("Buttery", 420, 1.8),
    };

    public static (string Name, double GlideMs, double Distance)? Find(string name) =>
        All.FirstOrDefault(p => p.Name == name) is { Name: not null } p ? p : null;

    public static bool IsCurrent(double glideMs, double distance) =>
        Math.Abs(Engine.S.GlideMs - glideMs) < 0.5 && Math.Abs(Engine.S.Distance - distance) < 0.05;

    public static bool AnyCurrent() => All.Any(p => IsCurrent(p.GlideMs, p.Distance));
}

// ---------- Settings (%AppData%\ScrollSmooth\settings.json) ----------
public class Settings
{
    public bool Enabled { get; set; } = true;
    public double Distance { get; set; } = 1.5;        // multiplier on each wheel notch
    public double GlideMs { get; set; } = 250;         // roughly how long a glide lasts (higher = buttery)
    public double MaxAcceleration { get; set; } = 3;   // 1 = no acceleration
    public int AccelWindowMs { get; set; } = 120;      // spinning faster than 1 notch per this many ms speeds up
    public double? CustomGlideMs { get; set; }         // last glide/distance set with the sliders
    public double? CustomDistance { get; set; }        // (not a preset), restored by the Custom button
    public string Curve { get; set; } = "Spring";      // glide curve: "Spring", "EaseOut" or "Linear"
    public string Theme { get; set; } = "System";      // "System", "Light" or "Dark"
    public bool UseSystemAccent { get; set; } = true;  // false = AccentColor (or Windows blue)
    public string? AccentColor { get; set; }           // e.g. "#0078D4", one of the Windows accent colors
    public uint HotkeyModifiers { get; set; } = Hotkeys.DefaultModifiers; // MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8
    public uint HotkeyKey { get; set; } = Hotkeys.DefaultKey;             // virtual-key code (0x53 = S)
    public List<string> ExcludedApps { get; set; } = new(); // e.g. ["valorant", "game.exe"]

#if PREVIEW
    const string FolderName = "ScrollSmooth.Preview"; // dev builds never touch the real settings
#else
    const string FolderName = "ScrollSmooth";
#endif
    static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), FolderName);
    public static readonly string FilePath = Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        if (File.Exists(FilePath))
        {
            try
            { return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJson.Default.Settings) ?? new(); }
            catch { return new(); } // bad JSON: use defaults but don't overwrite the user's file
        }
        var s = new Settings();
        s.Save();
        return s;
    }

    public void Save()
    {
        try
        { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SettingsJson.Default.Settings)); }
        catch { }
    }

    // Opens settings.json in the user's editor (from the tray menu or the About page).
    public static void OpenInEditor()
    {
        if (!File.Exists(FilePath))
            Engine.S.Save();
        Process.Start(new ProcessStartInfo(FilePath) { UseShellExecute = true });
    }
}

// ---------- Win32 ----------
static class Native
{
    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public MOUSEINPUT mi; }

    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint tid);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern short GetKeyState(int vk);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr handle);
    [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(IntPtr name);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Gives back memory that's no longer in use: a full compacting GC, then lets Windows take back
    // pages the app isn't touching (they return on their own if they're needed again).
    public static void ReleaseMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
    }
}

// ---------- Hotkey naming ----------
public static class Hotkeys
{
    public const uint DefaultModifiers = 0x0002 | 0x0001; // Ctrl + Alt
    public const uint DefaultKey = 0x53;                  // S
    public static bool Active;                            // whether the current shortcut is registered

    public static bool IsDefault(uint mods, uint vk) => mods == DefaultModifiers && vk == DefaultKey;

    public static IEnumerable<string> Parts(uint mods, uint vk)
    {
        if ((mods & 8) != 0)
            yield return "Win";
        if ((mods & 2) != 0)
            yield return "Ctrl";
        if ((mods & 1) != 0)
            yield return "Alt";
        if ((mods & 4) != 0)
            yield return "Shift";
        if (vk != 0)
            yield return KeyName(vk);
    }

    public static string Format(uint mods, uint vk) => string.Join(" + ", Parts(mods, vk));

    public static string KeyName(uint vk) => vk switch
    {
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => $"Num {vk - 0x60}",
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x13 => "Pause",
        0x1B => "Esc",
        0x20 => "Space",
        0x21 => "Page Up",
        0x22 => "Page Down",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0x2C => "Print Screen",
        0x2D => "Insert",
        0x2E => "Delete",
        0x91 => "Scroll Lock",
        0x6A => "Num *",
        0x6B => "Num +",
        0x6D => "Num -",
        0x6E => "Num .",
        0x6F => "Num /",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => ((Keys)vk).ToString()
    };
}

// ---------- Global hotkey listener ----------
sealed class HotkeyWindow : NativeWindow, IDisposable
{
    const int WM_HOTKEY = 0x0312;
    const int HOTKEY_ID = 1;
    const uint MOD_NOREPEAT = 0x4000;
    readonly Action onPressed;
    bool registered;

    public HotkeyWindow(Action onPressed)
    {
        this.onPressed = onPressed;
        CreateHandle(new CreateParams());
    }

    // Replaces the current shortcut. Returns false if another app already owns that combination.
    public bool Register(uint modifiers, uint vk)
    {
        Unregister();
        registered = Native.RegisterHotKey(Handle, HOTKEY_ID, modifiers | MOD_NOREPEAT, vk);
        Hotkeys.Active = registered;
        return registered;
    }

    public void Unregister()
    {
        if (registered)
            Native.UnregisterHotKey(Handle, HOTKEY_ID);
        registered = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam == (IntPtr)HOTKEY_ID)
            onPressed();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            Unregister();
            DestroyHandle();
        }
    }
}

// ---------- Smoothing engine ----------
// The hook swallows real wheel ticks and adds them to `remaining`.
// A worker thread then drips that distance back out as small synthetic wheel
// events along the chosen glide curve.
static class Engine
{
    public static Settings S = new();

    const double EaseOutRate = 1.5;   // "EaseOut": decay rate is this / glide time
    const double LinearSpan = 1.6;    // "Linear": a glide lasts this * glide time

    // Direction changes stop the old glide at once and start the new direction already moving
    // (0 = from rest like a fresh scroll, 1 = full speed). Letting the old glide fade out instead
    // was tried: it keeps moving the wrong way for a moment, which feels like more lag, not less.
    const double ReversalKick = 0.85;
    const double ReversalWindowSec = 1.0; // only counts as a reversal if the last notch was this recent

    // Acceleration follows wheel speed: boost starts above 1000 / AccelWindowMs notches per second
    // and reaches MaxAcceleration at this many times that speed.
    const double FullBoostFactor = 3.0;

    // Fraction (0..1) of one scroll's distance covered after tMs — used to draw the curve in Settings.
    public static double CurveProgress(string curve, double glideMs, double tMs)
    {
        double T = Math.Max(0.02, glideMs / 1000.0), t = Math.Max(0, tMs / 1000.0);
        switch (curve)
        {
            case "EaseOut":
                return 1 - Math.Exp(-EaseOutRate / T * t);
            case "Linear":
                return Math.Min(1, t / (LinearSpan * T));
            default:
                double w = 2.0 / T; // critically damped spring
                return 1 - (1 + w * t) * Math.Exp(-w * t);
        }
    }
    static HashSet<string> excluded = new();
    static readonly Dictionary<uint, string> nameCache = new();

    static readonly object L = new();
    static readonly ManualResetEventSlim wake = new(false);
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static double remaining, carry, vel, linRate;
    static double notchRate; // smoothed wheel speed in notches per second (current direction only)
    static int lastDir;
    static long lastWheelMs = -100000;

    public static void Apply(Settings s)
    {
        S = s;
        excluded = s.ExcludedApps
            .Select(NormalizeApp)
            .Where(a => a.Length > 0)
            .ToHashSet();
        lock (nameCache)
            nameCache.Clear();
    }

    public static string NormalizeApp(string app)
    {
        var clean = app.Trim().ToLowerInvariant();
        return clean.EndsWith(".exe") ? clean[..^4] : clean;
    }

    public static bool IsAppExcluded(string app) => excluded.Contains(NormalizeApp(app));

    public static void SetExcluded(string app, bool exclude)
    {
        var clean = NormalizeApp(app);
        if (string.IsNullOrEmpty(clean))
            return;

        S.ExcludedApps.RemoveAll(a => NormalizeApp(a) == clean);
        if (exclude)
            S.ExcludedApps.Add(clean);

        Apply(S);
        S.Save();
    }

    public static string? GetForegroundProcessName()
    {
        var hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return null;
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
            return null;
        try
        {
            var name = Process.GetProcessById((int)pid).ProcessName;
            return string.Equals(name, "ScrollSmooth", StringComparison.OrdinalIgnoreCase) ? null : name;
        }
        catch { return null; }
    }

    public static bool IsExcluded(Native.POINT pt)
    {
        if (excluded.Count == 0)
            return false;
        var hwnd = Native.WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero)
            return false;
        Native.GetWindowThreadProcessId(Native.GetAncestor(hwnd, 2), out uint pid);
        string name;
        lock (nameCache)
        {
            if (!nameCache.TryGetValue(pid, out name!))
            {
                try
                { name = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant(); }
                catch { name = ""; }
                nameCache[pid] = name;
            }
        }
        return excluded.Contains(name);
    }

    public static void Push(int delta)
    {
        if (delta == 0)
            return;
        lock (L)
        {
            long now = clock.ElapsedMilliseconds;
            double sinceLast = (now - lastWheelMs) / 1000.0;
            double T = Math.Max(0.02, S.GlideMs / 1000.0);
            int dir = Math.Sign(delta);
            bool reversed = dir != lastDir && lastDir != 0 && sinceLast < ReversalWindowSec;

            if (dir != lastDir)
            {
                remaining = 0;
                carry = 0;
                vel = 0;
                notchRate = 0;          // wheel speed is measured per direction
                sinceLast = double.MaxValue;
            }

            double accel = UpdateAcceleration(Math.Abs(delta) / 120.0, sinceLast);
            lastWheelMs = now;
            lastDir = dir;
            remaining += delta * S.Distance * accel;

            // Start the new direction already moving so it responds immediately.
            // For the spring, an initial speed of k * omega * distance blends from its usual
            // slow start (k = 0) toward an instant ease-out (k = 1) without overshooting.
            if (reversed)
                vel = ReversalKick * (2.0 / T) * remaining;

            linRate = Math.Abs(remaining) / (LinearSpan * T);
        }
        wake.Set();
    }

    // Boost each notch based on how fast the wheel is spinning, not just the gap since the last notch.
    static double UpdateAcceleration(double notches, double sinceLastSec)
    {
        if (sinceLastSec > 0.4)
            notchRate = 0; // a pause (or a new direction) starts the measurement over
        else
        {
            double instant = notches / Math.Max(sinceLastSec, 0.004);
            notchRate = notchRate == 0 ? instant : notchRate * 0.5 + instant * 0.5;
        }

        double startRate = 1000.0 / Math.Max(20, S.AccelWindowMs);
        double fullRate = startRate * FullBoostFactor;
        double t = Math.Clamp((notchRate - startRate) / (fullRate - startRate), 0, 1);
        double eased = t * t * (3 - 2 * t); // smoothstep: no sudden jumps in boost
        return 1 + (Math.Max(1, S.MaxAcceleration) - 1) * eased;
    }

    public static void Run()
    {
        Native.timeBeginPeriod(1);
        while (true)
        {
            wake.Wait();

            // One step per frame of the monitor under the cursor, sent mid-frame (see FramePacer).
            double dt = Math.Min(FramePacer.WaitForFrame(), 0.05);

            int send;
            lock (L)
            {
                double T = Math.Max(0.02, S.GlideMs / 1000.0);
                double moved;
                switch (S.Curve)
                {
                    case "EaseOut":
                        // Exponential decay: full speed immediately, long soft tail.
                        moved = remaining * (1 - Math.Exp(-EaseOutRate / T * dt));
                        vel = 0;
                        break;
                    case "Linear":
                        // Constant speed until the distance is used up.
                        moved = Math.Sign(remaining) * Math.Min(Math.Abs(remaining), linRate * dt);
                        vel = 0;
                        break;
                    default:
                        // Critically damped spring: velocity stays continuous, so a new
                        // wheel tick bends the motion smoothly instead of jerking it.
                        double omega = 2.0 / T;
                        double x = omega * dt;
                        double e = 1.0 / (1 + x + 0.48 * x * x + 0.235 * x * x * x);
                        double change = -remaining;
                        double temp = (vel + omega * change) * dt;
                        vel = (vel - omega * temp) * e;
                        double newChange = (change + temp) * e;
                        moved = newChange - change;
                        break;
                }
                carry += moved; // distance moved this frame
                remaining -= moved;

                if (Math.Abs(remaining) < 0.5 && Math.Abs(vel) < 5)
                {
                    carry += remaining;
                    remaining = 0;
                    vel = 0;
                    send = (int)Math.Round(carry);
                    carry = 0;
                    wake.Reset();
                }
                else
                {
                    send = (int)carry;
                    carry -= send;
                }
            }
            if (send != 0)
                SendWheel(send);
        }
    }

    // Reused for every step (only the engine thread sends), so scrolling allocates nothing.
    static readonly Native.INPUT[] wheelInput = { new() { type = 0 /* INPUT_MOUSE */, mi = { dwFlags = 0x0800 /* MOUSEEVENTF_WHEEL */ } } };
    static readonly int inputSize = Marshal.SizeOf<Native.INPUT>();

    static void SendWheel(int units)
    {
        wheelInput[0].mi.mouseData = unchecked((uint)units);
        Native.SendInput(1, wheelInput, inputSize);
    }
}

// ---------- Tray app ----------
class TrayContext : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
#if PREVIEW
    const string RunName = "ScrollSmooth.Preview"; // dev builds never touch the real startup entry
#else
    const string RunName = "ScrollSmooth";
#endif

    readonly NotifyIcon icon;
    readonly Native.HookProc proc; // keep a reference so the GC doesn't collect the delegate
    readonly ToolStripMenuItem enabledItem;
    readonly ToolStripMenuItem excludeActiveItem;
    readonly HotkeyWindow hotkey;
    readonly Icon activeIcon;
    readonly Icon pausedIcon;
    string? activeAppForMenu;
    SettingsWindow? settingsWindow;
    SynchronizationContext? uiContext;
    RegisteredWaitHandle? quitWait;
    IntPtr hook;

    public TrayContext(bool showSettings = false, EventWaitHandle? quit = null, bool tookOver = false)
    {
        Engine.Apply(Settings.Load());
        new Thread(Engine.Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();

        proc = HookCallback;
        hook = Native.SetWindowsHookEx(14 /* WH_MOUSE_LL */, proc, Native.GetModuleHandle(IntPtr.Zero), 0);

        activeIcon = CreateTrayIcon(active: true);
        pausedIcon = CreateTrayIcon(active: false);

        Theme.Refresh();
        var menu = new ContextMenuStrip();
        FluentMenuRenderer.Style(menu);
        uiContext = SynchronizationContext.Current; // WinForms UI context, installed by the menu control

        // Re-theme when Windows switches light/dark or the accent color changes.
        SystemEvents.UserPreferenceChanged += (_, _) =>
        {
            if (uiContext != null)
                uiContext.Post(_ => Theme.Refresh(), null);
            else
                Theme.Refresh();
        };

        var openSettings = new ToolStripMenuItem("Settings", null, (_, _) => OpenSettings())
        {
            Tag = "", // Settings glyph
            Font = new Font("Segoe UI Semibold", 10f)
        };
        menu.Items.Add(openSettings);
        menu.Items.Add(new ToolStripSeparator());

        enabledItem = new ToolStripMenuItem("Smooth scrolling")
        {
            Checked = Engine.S.Enabled,
            CheckOnClick = true,
            ShowShortcutKeys = true
        };
        enabledItem.CheckedChanged += (_, _) =>
        {
            Engine.S.Enabled = enabledItem.Checked;
            Engine.S.Save();
            UpdateTrayStatus();
            settingsWindow?.SyncFromEngine();
        };
        menu.Items.Add(enabledItem);

        excludeActiveItem = new ToolStripMenuItem("Exclude active app");
        excludeActiveItem.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(activeAppForMenu))
                return;
            bool currentlyExcluded = Engine.IsAppExcluded(activeAppForMenu);
            Engine.SetExcluded(activeAppForMenu, !currentlyExcluded);
            settingsWindow?.SyncFromEngine();
        };
        menu.Items.Add(excludeActiveItem);

        menu.Opening += (_, _) =>
        {
            activeAppForMenu = Engine.GetForegroundProcessName();
            if (string.IsNullOrEmpty(activeAppForMenu))
            {
                excludeActiveItem.Text = "Exclude active app";
                excludeActiveItem.Checked = false;
                excludeActiveItem.Enabled = false;
            }
            else
            {
                excludeActiveItem.Text = $"Exclude \"{activeAppForMenu}\"";
                excludeActiveItem.Checked = Engine.IsAppExcluded(activeAppForMenu);
                excludeActiveItem.Enabled = true;
            }
        };

        var feel = new ToolStripMenuItem("Feel") { Tag = "" }; // Lightning bolt
        foreach (var (name, ms, dist) in Presets.All)
            feel.DropDownItems.Add(Preset(name, ms, dist));
        menu.Items.Add(feel);

        var startup = new ToolStripMenuItem("Start with Windows") { Checked = IsStartupOn(), CheckOnClick = true };
        startup.CheckedChanged += (_, _) => SetStartup(startup.Checked);
        menu.Opening += (_, _) => // may have changed in the settings window
        {
            bool on = IsStartupOn();
            if (startup.Checked != on)
                startup.Checked = on;
        };
        menu.Items.Add(startup);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Edit settings.json", null, (_, _) => Settings.OpenInEditor())
        { Tag = "" }); // Edit
        menu.Items.Add(new ToolStripMenuItem("Reload settings", null, (_, _) =>
        {
            Engine.Apply(Settings.Load());
            enabledItem.Checked = Engine.S.Enabled;
            ApplyHotkey(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey);
            UpdateTrayStatus();
            Theme.Refresh();
            settingsWindow?.SyncFromEngine();
        })
        { Tag = "" }); // Refresh
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()) { Tag = "" }); // Power

        icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_, _) => OpenSettings();
        UpdateTrayStatus();

        // Global hotkey (default Ctrl + Alt + S) toggles smooth scrolling anywhere, including inside games.
        hotkey = new HotkeyWindow(() => enabledItem.Checked = !enabledItem.Checked);
        hotkey.Register(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey);
        UpdateHotkeyLabel();

        // A newer copy starting up sets this signal; close cleanly so it can take over.
        if (quit != null)
        {
            quitWait = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) =>
            {
                if (uiContext != null)
                    uiContext.Post(_ => ExitThread(), null);
                else
                    Environment.Exit(0);
            }, null, Timeout.Infinite, executeOnlyOnce: true);
        }

        if (tookOver)
            icon.ShowBalloonTip(3000, "ScrollSmooth", "Replaced the copy that was already running.", ToolTipIcon.None);

        if (showSettings)
            OpenSettings();
        else
            ReleaseMemoryLater(); // startup work (loading, JIT) leaves memory behind that isn't needed again
    }

    // Runs once things have settled, so the memory freed is really unused.
    static void ReleaseMemoryLater(int delayMs = 2000)
    {
        var timer = new System.Windows.Forms.Timer { Interval = delayMs };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            Native.ReleaseMemory();
        };
        timer.Start();
    }

    // Registers a new toggle shortcut; on success it's saved and shown in the menu.
    bool ApplyHotkey(uint mods, uint vk)
    {
        if (!hotkey.Register(mods, vk))
            return false;
        Engine.S.HotkeyModifiers = mods;
        Engine.S.HotkeyKey = vk;
        Engine.S.Save();
        UpdateHotkeyLabel();
        return true;
    }

    void UpdateHotkeyLabel() =>
        enabledItem.ShortcutKeyDisplayString =
            string.Join("+", Hotkeys.Parts(Engine.S.HotkeyModifiers, Engine.S.HotkeyKey));

    void UpdateTrayStatus()
    {
        icon.Icon = Engine.S.Enabled ? activeIcon : pausedIcon;
        icon.Text = Engine.S.Enabled ? "ScrollSmooth (Active)" : "ScrollSmooth (Paused)";
    }

    // Same artwork as app.ico, drawn at the exact tray size for the current DPI so it stays crisp.
    static Icon CreateTrayIcon(bool active)
    {
        using var bmp = IconArt.Render(SystemInformation.SmallIconSize.Width, active);
        IntPtr hIcon = bmp.GetHicon();
        using var temp = Icon.FromHandle(hIcon);
        var cloned = (Icon)temp.Clone();
        Native.DestroyIcon(hIcon);
        return cloned;
    }

    // The window is created when it's opened and thrown away when it's closed, so its memory
    // isn't held while the app sits in the tray.
    void OpenSettings()
    {
        if (settingsWindow == null)
        {
            settingsWindow = new SettingsWindow(() =>
            {
                enabledItem.Checked = Engine.S.Enabled;
                UpdateTrayStatus();
            }, ApplyHotkey, hotkey.Unregister);
            ElementHost.EnableModelessKeyboardInterop(settingsWindow);
            settingsWindow.Closed += (_, _) =>
            {
                settingsWindow = null;
                ReleaseMemoryLater(1000);
            };
        }

        settingsWindow.SyncFromEngine();
        settingsWindow.Show();
        settingsWindow.Activate();
    }

    ToolStripMenuItem Preset(string name, double ms, double dist)
    {
        var item = new ToolStripMenuItem(name);
        item.Click += (_, _) =>
        {
            Engine.S.GlideMs = ms;
            Engine.S.Distance = dist;
            Engine.S.Save();
            settingsWindow?.SyncFromEngine();
        };
        return item;
    }

    // MSLLHOOKSTRUCT: POINT pt (0), DWORD mouseData (8), DWORD flags (12). Read in place, no copy.
    IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam == (IntPtr)0x020A /* WM_MOUSEWHEEL */ && Engine.S.Enabled)
        {
            bool injected = (Marshal.ReadInt32(lParam, 12) & 1) != 0; // our own SendInput events (and other software's) pass through
            bool modifier = (Native.GetKeyState(0x11) & 0x8000) != 0   // Ctrl = zoom
                         || (Native.GetKeyState(0x10) & 0x8000) != 0   // Shift = horizontal scroll
                         || (Native.GetKeyState(0x12) & 0x8000) != 0;  // Alt
            var pt = new Native.POINT { X = Marshal.ReadInt32(lParam, 0), Y = Marshal.ReadInt32(lParam, 4) };
            if (!injected && !modifier && !Engine.IsExcluded(pt))
            {
                Engine.Push((short)(Marshal.ReadInt32(lParam, 8) >> 16));
                return (IntPtr)1; // swallow the original tick
            }
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    internal static bool IsStartupOn()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunName) != null;
    }

    internal static void SetStartup(bool on)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (k == null)
            return;
        if (on)
            k.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
        else
            k.DeleteValue(RunName, false);
    }

    protected override void ExitThreadCore()
    {
        quitWait?.Unregister(null);
        hotkey.Dispose();
        if (hook != IntPtr.Zero)
            Native.UnhookWindowsHookEx(hook);
        icon.Visible = false;
        icon.Dispose();
        activeIcon.Dispose();
        pausedIcon.Dispose();
        base.ExitThreadCore();
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // The copy you start always wins: an already-running copy (any version, any file name) is
        // asked to close, or closed, and this one takes its place.
        using var quit = new EventWaitHandle(false, EventResetMode.ManualReset, Takeover.QuitEventName);
        using var mutex = new Mutex(false, Takeover.InstanceName);
        bool owned = false, tookOver = false;
        if (Takeover.OtherCopyRunning(mutex, ref owned))
        {
            tookOver = true;
            if (!Takeover.Run(mutex, quit, ref owned))
            {
                MessageBox.Show(
                    "ScrollSmooth is already running and couldn't be closed automatically.\n\n" +
                    "Exit it from its tray icon, then start this one again.",
                    "ScrollSmooth", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (owned)
                    mutex.ReleaseMutex();
                return;
            }
        }
        quit.Reset(); // the signal was for the old copy, not for us

        Application.Run(new TrayContext(
            showSettings: args.Contains("--settings", StringComparer.OrdinalIgnoreCase), quit, tookOver));
        mutex.ReleaseMutex();
    }
}

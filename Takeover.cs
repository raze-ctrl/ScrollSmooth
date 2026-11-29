using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScrollSmooth;

// Makes the copy you just started replace any copy that's already running, whatever its exe is
// called (a renamed download like "ScrollSmooth (1).exe", or the old SmoothScroll name).
//
//  1. Copies from this version on listen for a "quit" signal and close cleanly when it's set.
//  2. Older copies don't listen, so if one is still running after a moment it is found by the
//     name built into its exe (which renaming the file doesn't change) and closed, and its tray
//     icon is removed so no dead icon is left behind.
static class Takeover
{
#if PREVIEW
    // Dev builds use their own names so testing never touches the installed app.
    public const string InstanceName = "ScrollSmooth.SingleInstance.Preview";
    public const string QuitEventName = "ScrollSmooth.Quit.Preview";
    static readonly string[] OldInstanceNames = { "SmoothScroll.SingleInstance.Preview" };
#else
    public const string InstanceName = "ScrollSmooth.SingleInstance";
    public const string QuitEventName = "ScrollSmooth.Quit";
    static readonly string[] OldInstanceNames = { "SmoothScroll.SingleInstance" };
#endif

    // Names built into the exe's version info by every build of this app, old and new.
    static readonly string[] BuiltInNames = { "ScrollSmooth.dll", "SmoothScroll.dll" };

    public static bool OtherCopyRunning(Mutex mine, ref bool owned)
    {
        owned = owned || TryAcquire(mine, 0);
        return !owned || OldNameRunning();
    }

    // Returns true once this process owns the instance and no old-named copy is left running.
    public static bool Run(Mutex mine, EventWaitHandle quit, ref bool owned)
    {
        quit.Set(); // copies from this version close themselves cleanly
        if (WaitUntilAlone(mine, ref owned, 2500))
            return true;

        // Older copies that don't know the quit signal: close them directly.
        foreach (var process in FindOtherCopies())
        {
            using (process)
            {
                var windows = WindowsOf(process.Id);
                try
                {
                    process.Kill();
                    process.WaitForExit(3000);
                }
                catch { continue; } // e.g. running as administrator; can't close it
                RemoveTrayIcons(windows);
            }
        }
        return WaitUntilAlone(mine, ref owned, 3000);
    }

    static bool WaitUntilAlone(Mutex mine, ref bool owned, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            owned = owned || TryAcquire(mine, 50);
            if (owned && !OldNameRunning())
                return true;
            Thread.Sleep(50);
        }
        while (sw.ElapsedMilliseconds < timeoutMs);
        return false;
    }

    static bool TryAcquire(Mutex m, int timeoutMs)
    {
        try
        { return m.WaitOne(timeoutMs); }
        catch (AbandonedMutexException) { return true; } // previous owner was closed abruptly
    }

    static bool OldNameRunning()
    {
        foreach (var name in OldInstanceNames)
        {
            if (Mutex.TryOpenExisting(name, out var m))
            {
                m.Dispose();
                return true;
            }
        }
        return false;
    }

    static IEnumerable<Process> FindOtherCopies()
    {
        int me = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            bool match = false;
            try
            {
                string? path = p.Id == me ? null : p.MainModule?.FileName;
                if (path != null)
                {
#if PREVIEW
                    // Dev builds only ever close other test copies (under the temp folder), never the installed app.
                    if (!path.StartsWith(System.IO.Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException();
#endif
                    var info = FileVersionInfo.GetVersionInfo(path);
                    match = BuiltInNames.Any(n => string.Equals(info.InternalName, n, StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(info.OriginalFilename, n, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch { } // protected system processes etc.

            if (match)
                yield return p;
            else
                p.Dispose();
        }
    }

    // ---------- Tray icon cleanup ----------
    // A closed process leaves its tray icon behind until the mouse passes over it. The shell keys
    // icons by (window, id), so deleting with the old window handle removes it right away.

    static List<IntPtr> WindowsOf(int pid)
    {
        var list = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint owner);
            if (owner == pid)
                list.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    static void RemoveTrayIcons(List<IntPtr> windows)
    {
        foreach (var hwnd in windows)
        {
            for (uint id = 0; id <= 4; id++) // WinForms numbers its tray icons from 1
            {
                var data = new NOTIFYICONDATA { cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = id };
                Shell_NotifyIcon(2 /* NIM_DELETE */, ref data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szTip;
    }

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);
}

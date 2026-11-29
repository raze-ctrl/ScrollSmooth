using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScrollSmooth;

// Times the engine's output to the monitor you're scrolling on.
//
// Each frame it waits for that monitor's real vertical blank (so a 75 Hz screen gets 75 steps a
// second and a 120 Hz screen gets 120), then waits a further half frame before letting the engine
// send. Apps like Chromium start drawing a frame right at the vertical blank; sending mid-frame
// means every step arrives well before the next frame starts, so each frame gets exactly one step
// instead of sometimes two and sometimes none (which looks like tearing).
//
// If the monitor's vertical blank can't be waited on (remote desktop, unusual drivers), it falls
// back to DwmFlush, which follows the compositor.
static class FramePacer
{
    const double SendPhase = 0.5; // fraction of a frame after the vertical blank

    sealed class Output
    {
        public uint Adapter;
        public uint Source;
        public double Period;        // seconds per frame, refined from measured vertical blanks
        public double LastVblank = -1;
    }

    static readonly Dictionary<IntPtr, Output> outputs = new();
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static IntPtr timer;
    static bool timerTried;
    static double fallbackPeriod = 1 / 60.0, fallbackLast = -1;

    public static double Now => clock.Elapsed.TotalSeconds;

    // When the last vertical blank happened (for diagnostics) and whether it came from the
    // monitor itself rather than the DwmFlush fallback.
    public static double LastVblankTime { get; private set; }
    public static bool UsingMonitorVblank { get; private set; }

    // Blocks until mid-way through the next frame of the monitor under the cursor and returns how
    // much time the motion should advance by: whole frames of that monitor, so steps are even.
    public static double WaitForFrame()
    {
        GetCursorPos(out var pt);
        return WaitForFrame(MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */));
    }

    public static double WaitForFrame(IntPtr monitor)
    {
        var output = GetOutput(monitor);
        if (output != null)
        {
            var wait = new D3DKMT_WAITFORVERTICALBLANKEVENT { hAdapter = output.Adapter, VidPnSourceId = output.Source };
            if (D3DKMTWaitForVerticalBlankEvent(ref wait) == 0)
            {
                double vblank = Now;
                LastVblankTime = vblank;
                UsingMonitorVblank = true;
                double frame = FrameTime(ref output.LastVblank, ref output.Period, vblank);
                SleepUntil(vblank + output.Period * SendPhase);
                return frame;
            }
            Forget(monitor); // display changed or driver refused; reopen next frame
        }

        // Fallback: follow the compositor.
        DwmFlush();
        double now = Now;
        if (fallbackLast >= 0 && now - fallbackLast < 0.002)
        {
            Thread.Sleep(1); // DwmFlush returned early; don't spin
            now = Now;
        }
        LastVblankTime = now;
        UsingMonitorVblank = false;
        double dt = FrameTime(ref fallbackLast, ref fallbackPeriod, now);
        SleepUntil(now + fallbackPeriod * SendPhase);
        return dt;
    }

    // Updates the period estimate from the latest vertical blank and returns the elapsed time
    // rounded to whole frames (so timer jitter never makes one step bigger than the next).
    static double FrameTime(ref double last, ref double period, double vblank)
    {
        double interval = vblank - last;
        last = vblank;
        if (interval <= 0 || interval > period * 3.5)
            return period; // first frame after a pause or a monitor switch

        double frames = Math.Max(1, Math.Round(interval / period));
        if (frames == 1 && Math.Abs(interval - period) < period * 0.25)
            period = period * 0.95 + interval * 0.05;
        return frames * period;
    }

    static Output? GetOutput(IntPtr monitor)
    {
        if (monitor == IntPtr.Zero)
            return null;
        if (outputs.TryGetValue(monitor, out var cached))
            return cached;

        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfo(monitor, ref info))
            return null;

        IntPtr dc = CreateDC(info.szDevice, null, null, IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return null;
        try
        {
            var open = new D3DKMT_OPENADAPTERFROMHDC { hDc = dc };
            if (D3DKMTOpenAdapterFromHdc(ref open) != 0)
                return null;

            int hz = GetDeviceCaps(dc, 116 /* VREFRESH */);
            var output = new Output
            {
                Adapter = open.hAdapter,
                Source = open.VidPnSourceId,
                Period = 1.0 / (hz > 1 ? hz : 60)
            };
            outputs[monitor] = output;
            return output;
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    static void Forget(IntPtr monitor)
    {
        if (!outputs.Remove(monitor, out var output))
            return;
        var close = new D3DKMT_CLOSEADAPTER { hAdapter = output.Adapter };
        D3DKMTCloseAdapter(ref close);
    }

    // Precise wait: a high-resolution waitable timer for most of it, then a short spin.
    static void SleepUntil(double target)
    {
        if (!timerTried)
        {
            timerTried = true;
            timer = CreateWaitableTimerEx(IntPtr.Zero, null, 0x2 /* HIGH_RESOLUTION */, 0x1F0003 /* TIMER_ALL_ACCESS */);
        }

        double left = target - Now;
        if (left > 0.0012)
        {
            if (timer != IntPtr.Zero)
            {
                long due = -(long)((left - 0.0005) * 1e7); // relative, in 100 ns units
                if (SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                    WaitForSingleObject(timer, 0xFFFFFFFF);
            }
            else
            {
                Thread.Sleep((int)((left - 0.001) * 1000));
            }
        }
        while (Now < target)
            Thread.SpinWait(20);
    }

    // ---------- Win32 ----------

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    struct D3DKMT_OPENADAPTERFROMHDC { public IntPtr hDc; public uint hAdapter; public LUID AdapterLuid; public uint VidPnSourceId; }

    [StructLayout(LayoutKind.Sequential)]
    struct D3DKMT_WAITFORVERTICALBLANKEVENT { public uint hAdapter; public uint hDevice; public uint VidPnSourceId; }

    [StructLayout(LayoutKind.Sequential)]
    struct D3DKMT_CLOSEADAPTER { public uint hAdapter; }

    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateDCW")]
    static extern IntPtr CreateDC(string driver, string? device, string? output, IntPtr init);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromHdc(ref D3DKMT_OPENADAPTERFROMHDC args);
    [DllImport("gdi32.dll")] static extern int D3DKMTWaitForVerticalBlankEvent(ref D3DKMT_WAITFORVERTICALBLANKEVENT args);
    [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER args);

    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWaitableTimerExW")]
    static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint ms);
}

using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Rdpeek.Client;

/// <summary>One open mstsc (RDP client) window = one connection context.</summary>
public sealed record RdpWindow(IntPtr Hwnd, int Pid, string Title, string Host);

/// <summary>Enumerates the RDP client windows currently open on this machine.</summary>
public static class RdpWindows
{
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lparam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lparam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc proc, IntPtr lparam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO mi);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    private const byte VK_CONTROL = 0x11, VK_MENU = 0x12, VK_CANCEL = 0x03;   // Ctrl, Alt, Break
    private const uint KEYEVENTF_KEYUP = 0x0002;

    /// <summary>True when the window covers its monitor (already in RDP fullscreen), so we don't toggle
    /// it back out.</summary>
    public static bool CoversMonitor(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        IntPtr mon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(mon, ref mi)) return false;
        return r.Left <= mi.rcMonitor.Left + 1 && r.Top <= mi.rcMonitor.Top + 1
            && r.Right >= mi.rcMonitor.Right - 1 && r.Bottom >= mi.rcMonitor.Bottom - 1;
    }

    /// <summary>Bring an RDP session forward and put it into true client fullscreen by injecting the
    /// client's own Ctrl+Alt+Break toggle — exactly what the in-process plugin does, but from here, so
    /// it works for mstsc AND msrdc whether or not the plugin is loaded. keybd_event is global input to
    /// the foreground window, so we foreground first and wait until the client actually has focus, then
    /// only toggle if it isn't already fullscreen. BLOCKS (~0.5s of polling) — call off the UI thread.</summary>
    public static void EnterFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        ForceForeground(hwnd);
        // The toggle must land on the client, not on whatever had focus — wait for it to be foreground.
        for (int i = 0; i < 12 && GetForegroundWindow() != hwnd; i++) System.Threading.Thread.Sleep(30);
        // Give a session still settling (e.g. animating back from minimized-fullscreen) a chance to be
        // seen as already-fullscreen, so we don't toggle it straight back out.
        bool full = false;
        for (int i = 0; i < 8 && !(full = CoversMonitor(hwnd)); i++) System.Threading.Thread.Sleep(60);
        if (full) return;
        keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
        keybd_event(VK_CANCEL, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(30);
        keybd_event(VK_CANCEL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>Pull a window to the foreground from another process. Windows blocks a plain
    /// SetForegroundWindow across the foreground-lock, so we briefly attach our input queue to the
    /// current foreground thread (and the target's) — the standard trick. Lets the switcher focus a
    /// session even when the in-process window plugin isn't loaded (which is what gives fullscreen).</summary>
    public static void ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        const int SW_RESTORE = 9;
        IntPtr fg = GetForegroundWindow();
        uint fgThread = GetWindowThreadProcessId(fg, out _);
        uint targetThread = GetWindowThreadProcessId(hwnd, out _);
        uint thisThread = GetCurrentThreadId();

        if (fgThread != 0 && fgThread != thisThread) AttachThreadInput(thisThread, fgThread, true);
        if (targetThread != 0 && targetThread != thisThread && targetThread != fgThread)
            AttachThreadInput(thisThread, targetThread, true);
        try
        {
            ShowWindow(hwnd, SW_RESTORE);   // un-minimize if needed
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (fgThread != 0 && fgThread != thisThread) AttachThreadInput(thisThread, fgThread, false);
            if (targetThread != 0 && targetThread != thisThread && targetThread != fgThread)
                AttachThreadInput(thisThread, targetThread, false);
        }
    }

    // How we find sessions, most reliable first:
    //
    //  1. The session SURFACE. Every Microsoft RDP client renders through the same ActiveX core
    //     (mstscax.dll in mstsc, rdclientax.dll in msrdc / Windows App), and that core always creates an
    //     input-handler child window of class "IHWindowClass" for a live session. Its owning PID is the
    //     process that runs the session — the one our plugins are loaded into, the one the broker reports
    //     as ClientPid, and the one serving \\.\pipe\rdpeek-window-<pid>. The session's frame is that
    //     window's top-level root, WHOEVER owns it: newer Windows App builds can parent the session into
    //     a frame owned by a different process, and may run sessions under a process that isn't called
    //     msrdc at all. Anchoring on the surface makes us independent of both.
    //  2. Fallback, for clients whose session isn't live yet (connecting, credential prompt): by process
    //     name. mstsc's stable "TscShellContainerClass"; for msrdc the largest titled non-chrome window.
    private static readonly System.Collections.Generic.HashSet<string> ClientProcesses =
        new(StringComparer.OrdinalIgnoreCase) { "mstsc", "msrdc" };

    /// <summary>Child-window classes the RDP ActiveX core creates for a live session.</summary>
    public static readonly System.Collections.Generic.HashSet<string> SurfaceClasses =
        new(StringComparer.Ordinal) { "IHWindowClass" };

    // The one class we key mstsc off precisely; other mstsc windows (BBar, tooltips) are not connections.
    private const string MstscSessionClass = "TscShellContainerClass";

    // Never a session window, whatever the client: credential/other dialogs, the fullscreen connection
    // bar, and RDPeek's own overlay chip.
    private static readonly System.Collections.Generic.HashSet<string> ChromeClasses =
        new(StringComparer.Ordinal) { "#32770", "BBarWindowClass", "TscConnBarWndClass", "RdpeekOverlay" };

    /// <summary>A top-level window as seen by <see cref="Snapshot"/>: enough to pick sessions without
    /// touching Win32 again (so <see cref="Pick"/> is unit-testable).</summary>
    public sealed record TopWindow(
        IntPtr Hwnd, int Pid, string Process, string Class, string Title, bool Visible, long Area,
        IReadOnlyList<int> SurfacePids);

    public static List<RdpWindow> Enumerate() => Pick(Snapshot());

    /// <summary>All visible top-level windows, each with the PIDs of any RDP session surfaces
    /// (<see cref="SurfaceClasses"/>) found among its descendants — including ones owned by another
    /// process (cross-process parenting).</summary>
    public static List<TopWindow> Snapshot()
    {
        var tops = new List<TopWindow>();
        var names = new Dictionary<int, string>();
        string ProcName(int pid)
        {
            if (names.TryGetValue(pid, out var n)) return n;
            try { using var p = Process.GetProcessById(pid); n = p.ProcessName; } catch { n = ""; }
            return names[pid] = n;
        }

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);

            var surfaces = new List<int>();
            EnumChildWindows(hwnd, (child, _) =>
            {
                var c = new StringBuilder(64);
                GetClassName(child, c, c.Capacity);
                if (SurfaceClasses.Contains(c.ToString()))
                {
                    GetWindowThreadProcessId(child, out uint cpid);
                    if (!surfaces.Contains((int)cpid)) surfaces.Add((int)cpid);
                }
                return true;
            }, IntPtr.Zero);

            var cls = new StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            int len = GetWindowTextLength(hwnd);
            var title = new StringBuilder(len + 1);
            if (len > 0) GetWindowText(hwnd, title, title.Capacity);
            long area = 0;
            if (GetWindowRect(hwnd, out var r))
                area = (long)Math.Max(0, r.Right - r.Left) * Math.Max(0, r.Bottom - r.Top);

            tops.Add(new TopWindow(hwnd, (int)pid, ProcName((int)pid), cls.ToString(), title.ToString(),
                                   true, area, surfaces));
            return true;
        }, IntPtr.Zero);
        return tops;
    }

    /// <summary>Pick the RDP session windows out of a <see cref="Snapshot"/>. Pure.</summary>
    public static List<RdpWindow> Pick(IReadOnlyList<TopWindow> tops)
    {
        var windows = new List<RdpWindow>();
        var anchoredPids = new HashSet<int>();

        // 1) Surface-anchored: one window per (frame, session process). The PID reported is the surface
        //    owner (the RDP core's process), not the frame's owner.
        foreach (var t in tops)
        {
            if (!t.Visible || t.SurfacePids.Count == 0 || ChromeClasses.Contains(t.Class)) continue;
            foreach (var spid in t.SurfacePids)
            {
                string title = t.Title.Length > 0 ? t.Title
                    : tops.FirstOrDefault(o => o.Pid == spid && o.Title.Length > 0)?.Title ?? "";
                windows.Add(new RdpWindow(t.Hwnd, spid, title, ParseHost(title)));
                anchoredPids.Add(spid);
            }
        }

        // 2) Fallback by process name for clients with no live surface yet. One window per process:
        //    mstsc's exact session class, or msrdc's largest titled non-chrome window.
        var candidates = tops.Where(t =>
                t.Visible && t.Title.Length > 0 && !anchoredPids.Contains(t.Pid)
                && ClientProcesses.Contains(t.Process) && !ChromeClasses.Contains(t.Class)
                && (!t.Process.Equals("mstsc", StringComparison.OrdinalIgnoreCase)
                    || t.Class.Equals(MstscSessionClass, StringComparison.Ordinal))
                && !windows.Any(w => w.Hwnd == t.Hwnd))
            .GroupBy(t => t.Pid)
            .Select(g => g.OrderByDescending(t => t.Area).First());
        foreach (var t in candidates)
            windows.Add(new RdpWindow(t.Hwnd, t.Pid, t.Title, ParseHost(t.Title)));

        return windows;
    }

    /// <summary>Best-effort host name from a window title like "HOST - Remote Desktop Connection".</summary>
    public static string ParseHost(string title)
    {
        foreach (var sep in new[] { " - ", " – ", " — " }) // hyphen, en dash, em dash
        {
            int i = title.IndexOf(sep, StringComparison.Ordinal);
            if (i > 0) return title[..i].Trim();
        }
        return title.Trim();
    }
}

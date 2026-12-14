using Rdpeek.Client;
using Xunit;

namespace ClientLogic.Tests;

/// <summary>
/// Session-window detection (<see cref="RdpWindows.Pick"/>). The surface anchor (IHWindowClass child)
/// exists so detection survives RDP clients that host sessions under unfamiliar process names or in a
/// frame owned by another process — the "new Windows App isn't detected" report.
/// </summary>
public class RdpWindowPickTests
{
    private static RdpWindows.TopWindow Top(nint hwnd, int pid, string proc, string cls, string title,
                                            long area = 1000, params int[] surfacePids) =>
        new(hwnd, pid, proc, cls, title, true, area, surfacePids);

    [Fact]
    public void ClassicMstsc_ConnectedSession_IsFound_ViaSurface()
    {
        var w = RdpWindows.Pick(new[]
        {
            Top(1, 10, "mstsc", "TscShellContainerClass", "host1 - Remote Desktop Connection", 1000, 10),
            Top(2, 10, "mstsc", "BBarWindowClass", "host1"),
        });
        var s = Assert.Single(w);
        Assert.Equal((nint)1, s.Hwnd);
        Assert.Equal(10, s.Pid);
        Assert.Equal("host1", s.Host);
    }

    [Fact]
    public void Mstsc_NotYetConnected_FallsBackToSessionClass()
    {
        var w = RdpWindows.Pick(new[]
        {
            Top(1, 10, "mstsc", "TscShellContainerClass", "host1 - Remote Desktop Connection"),
            Top(2, 10, "mstsc", "#32770", "Windows Security"),
        });
        Assert.Equal((nint)1, Assert.Single(w).Hwnd);
    }

    [Fact]
    public void WindowsApp_UnknownProcessName_IsFound_ViaSurface()
    {
        // The session runs in a process we have no name rule for.
        var w = RdpWindows.Pick(new[]
        {
            Top(1, 30, "Windows365", "WinUIDesktopWin32WindowClass", "Windows App", 4000),
            Top(2, 31, "WindowsAppSession", "WinUIDesktopWin32WindowClass", "Cloud PC 1", 3000, 31),
        });
        var s = Assert.Single(w);
        Assert.Equal((nint)2, s.Hwnd);
        Assert.Equal(31, s.Pid);
    }

    [Fact]
    public void WindowsApp_SessionEmbeddedInForeignFrame_ReportsSurfacePid_AndFrameHwnd()
    {
        // Frame owned by the Windows App shell (pid 30); the session surface inside it belongs to the
        // process running the RDP core (pid 31) — that's the pid the plugin/broker/pipe use.
        var w = RdpWindows.Pick(new[]
        {
            Top(1, 30, "Windows365", "WinUIDesktopWin32WindowClass", "devbox - Windows App", 4000, 31),
        });
        var s = Assert.Single(w);
        Assert.Equal((nint)1, s.Hwnd);
        Assert.Equal(31, s.Pid);
        Assert.Equal("devbox", s.Host);
    }

    [Fact]
    public void SurfaceAnchored_Msrdc_DoesNotAlsoAddItsLargestWindow()
    {
        // msrdc's connection-center window is larger than the session; with a live surface we must
        // pick the session, not the largest window.
        var w = RdpWindows.Pick(new[]
        {
            Top(1, 20, "msrdc", "WinUIDesktopWin32WindowClass", "Remote Desktop", 9000),
            Top(2, 20, "msrdc", "RAIL_WINDOW", "vm1 - Remote Desktop", 2000, 20),
        });
        Assert.Equal((nint)2, Assert.Single(w).Hwnd);
    }

    [Fact]
    public void Msrdc_NoSurfaceYet_FallsBackToLargestTitled()
    {
        var w = RdpWindows.Pick(new[]
        {
            Top(1, 20, "msrdc", "WinUIDesktopWin32WindowClass", "Remote Desktop", 9000),
            Top(2, 20, "msrdc", "Other", "small", 100),
        });
        Assert.Equal((nint)1, Assert.Single(w).Hwnd);
    }

    [Fact]
    public void TwoSessionsInOneProcess_YieldTwoWindows()
    {
        var w = RdpWindows.Pick(new[]
        {
            Top(1, 40, "msrdc", "X", "a - Remote Desktop", 1000, 40),
            Top(2, 40, "msrdc", "X", "b - Remote Desktop", 1000, 40),
        });
        Assert.Equal(2, w.Count);
        Assert.All(w, x => Assert.Equal(40, x.Pid));
    }

    [Fact]
    public void UntitledFrame_BorrowsTitleFromSessionProcess()
    {
        var w = RdpWindows.Pick(new[]
        {
            Top(1, 30, "Windows365", "Frame", "", 4000, 31),
            Top(2, 31, "msrdc", "Other", "box7 - Remote Desktop", 10),
        });
        Assert.Contains(w, x => x.Hwnd == 1 && x.Pid == 31 && x.Host == "box7");
    }

    [Fact]
    public void UnrelatedApps_AreIgnored()
    {
        Assert.Empty(RdpWindows.Pick(new[]
        {
            Top(1, 50, "notepad", "Notepad", "Untitled - Notepad"),
            Top(2, 51, "Windows365", "Frame", "Windows App"),   // shell home, no session surface
        }));
    }
}

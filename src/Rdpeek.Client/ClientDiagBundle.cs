using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Rdpeek.Client;

/// <summary>
/// One-click client-side support bundle: everything needed to tell *why* RDPeek isn't working with a
/// given RDP client (mstsc, the MSI msrdc "Remote Desktop" client, or the Store "Windows App"),
/// without the user having to run any commands.
///
/// It answers, in order: is the client even installed/running, which process actually hosts the
/// session (the one that loads mstscax/rdclientax), did that process load our window plugin, did the
/// client start our out-of-proc diag plugin (rdpeek-plugin + its log), are both AddIns registered and
/// activatable, and what did the client / Windows log around it.
///
/// Everything is best-effort: each section catches its own failure and writes the error into the
/// bundle instead, so one denied handle can't cost the user the whole report. Read-only — it never
/// changes registration or kills anything. Blocking (seconds), so callers run it off the UI thread.
/// </summary>
public static class ClientDiagBundle
{
    // Process names that are (or host) an RDP client. Windows App's own shell is Windows365/WindowsApp;
    // its session windows have historically been msrdc, but we don't assume — the module scan below
    // identifies the real session host by what it loads.
    private static readonly string[] ClientNameHints =
        { "mstsc", "msrdc", "msrdcw", "windows365", "windowsapp", "rdclient", "remotedesktop" };

    // Packages (Store / MSIX) that ship an RDP client.
    private static readonly string[] PackageHints = { "Windows365", "RemoteDesktop", "RdClient", "msrdc" };

    // Modules that mark a process as the one actually running an RDP session (the ActiveX core).
    private static readonly string[] SessionModules = { "mstscax.dll", "rdclientax.dll", "msrdc" };

    private const long MaxLogBytes = 4L << 20;           // per-file tail kept for text logs
    private const long MaxClientLogBudget = 60L << 20;   // total for the client's own logs/traces

    public sealed record Result(string ZipPath, string Summary);

    /// <param name="outDir">Where the .zip goes (default: the user's Downloads folder).</param>
    /// <param name="extraFiles">Extra name→content files to include (e.g. the Companion's live state).</param>
    public static Result Collect(string? outDir = null, IReadOnlyDictionary<string, string>? extraFiles = null,
                                 Action<string>? progress = null)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string work = Path.Combine(Path.GetTempPath(), $"rdpeek-client-diag-{stamp}");
        Directory.CreateDirectory(work);

        var hints = new List<string>();
        var sessionHosts = new List<(int Pid, string Name, bool WindowPluginLoaded)>();

        void Section(string file, string what, Func<string> body)
        {
            progress?.Invoke($"Collecting {what}…");
            string text;
            try { text = body(); }
            catch (Exception ex) { text = $"(failed to collect {what}: {ex.GetType().Name}: {ex.Message})"; }
            File.WriteAllText(Path.Combine(work, file), text);
        }

        Section("packages.txt", "installed RDP client packages", () => Packages(hints));
        Section("processes.txt", "RDP client processes", () => Processes(hints, sessionHosts));
        Section("windows.txt", "RDP windows", () => Windows(hints, sessionHosts));
        Section("pipes.txt", "RDPeek pipes", () => Pipes(hints, sessionHosts));
        Section("registration.txt", "plugin registration", () => Registration(hints));
        Section("eventlog-rdpclient.txt", "RDP client event log", () => WevtUtil(
            "Microsoft-Windows-TerminalServices-RDPClient/Operational", null, 300));
        Section("eventlog-application-errors.txt", "application errors", () => WevtUtil(
            "Application", "*[System[(Level=1 or Level=2) and TimeCreated[timediff(@SystemTime) <= 172800000]]]", 200));
        Section("eventlog-appmodel.txt", "packaged-app runtime log", () => WevtUtil(
            "Microsoft-Windows-AppModel-Runtime/Admin", null, 150));

        progress?.Invoke("Collecting logs…");
        string logIndex;
        try { logIndex = Logs(Path.Combine(work, "logs"), hints); }
        catch (Exception ex) { logIndex = $"(failed to collect logs: {ex.Message})"; }
        File.WriteAllText(Path.Combine(work, "logs-index.txt"), logIndex);

        if (extraFiles is not null)
            foreach (var (name, content) in extraFiles)
                try { File.WriteAllText(Path.Combine(work, name), content); } catch { }

        string summary = Summary(hints);
        File.WriteAllText(Path.Combine(work, "SUMMARY.txt"), summary);

        progress?.Invoke("Zipping…");
        outDir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(outDir);
        string zip = Path.Combine(outDir, $"rdpeek-client-diag-{Environment.MachineName}-{stamp}.zip");
        if (File.Exists(zip)) File.Delete(zip);
        ZipFile.CreateFromDirectory(work, zip, CompressionLevel.Optimal, includeBaseDirectory: false);
        try { Directory.Delete(work, recursive: true); } catch { }

        return new Result(zip, summary);
    }

    // ---------------------------------------------------------------- summary

    private static string Summary(List<string> hints)
    {
        var sb = new StringBuilder();
        sb.AppendLine("RDPeek client diagnostics");
        sb.AppendLine($"Generated:  {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"RDPeek:     v{UpdateCheck.CurrentVersion()}");
        sb.AppendLine($"Windows:    {Environment.OSVersion.VersionString} (build {OsBuild()})");
        sb.AppendLine($"Machine:    {Environment.MachineName}   session {Process.GetCurrentProcess().SessionId}   elevated={IsElevated()}");
        sb.AppendLine();
        sb.AppendLine("Findings (automatic — the attached files have the detail):");
        if (hints.Count == 0) sb.AppendLine("  - Nothing obviously wrong was detected.");
        foreach (var h in hints) sb.AppendLine("  - " + h);
        sb.AppendLine();
        sb.AppendLine("Files: packages / processes / windows / pipes / registration / eventlog-* / logs\\");
        return sb.ToString();
    }

    private static string OsBuild()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return $"{k?.GetValue("CurrentBuildNumber")}.{k?.GetValue("UBR")} {k?.GetValue("DisplayVersion")}";
        }
        catch { return "?"; }
    }

    private static bool IsElevated()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // ---------------------------------------------------------------- packages

    private const string PackageRepo =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private static string Packages(List<string> hints)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Store/MSIX packages that contain an RDP client (per-user repository):");
        int n = 0;
        using var repo = Registry.CurrentUser.OpenSubKey(PackageRepo);
        foreach (var name in repo?.GetSubKeyNames() ?? Array.Empty<string>())
        {
            if (!PackageHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase))) continue;
            using var k = repo!.OpenSubKey(name);
            sb.AppendLine($"  {name}");
            sb.AppendLine($"      root: {k?.GetValue("PackageRootFolder")}");
            n++;
        }
        if (n == 0) sb.AppendLine("  (none — Windows App / Store Remote Desktop not installed for this user)");

        sb.AppendLine();
        sb.AppendLine("MSI/Win32 installs:");
        foreach (var exe in new[]
        {
            Path.Combine(Environment.SystemDirectory, "mstsc.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Remote Desktop", "msrdc.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Apps", "Remote Desktop", "msrdc.exe"),
        })
        {
            if (!File.Exists(exe)) continue;
            var v = FileVersionInfo.GetVersionInfo(exe);
            sb.AppendLine($"  {exe}  v{v.FileVersion}");
        }
        if (n > 0) hints.Add($"{n} Store/MSIX RDP client package(s) installed (see packages.txt) — e.g. Windows App.");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- processes

    private static string Processes(List<string> hints, List<(int, string, bool)> sessionHosts)
    {
        var sb = new StringBuilder();
        int mySession = Process.GetCurrentProcess().SessionId;
        bool diagPluginRunning = false;

        sb.AppendLine("Processes in this session that are RDP clients, host an RDP session, or are RDPeek:");
        sb.AppendLine();
        foreach (var p in Process.GetProcesses().OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase))
        {
            using (p)
            {
                if (p.SessionId != mySession || p.Id == 0) continue;
                string name = p.ProcessName;
                string path = ImagePath(p.Id);
                bool nameHit = ClientNameHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase))
                               || PackageHints.Any(h => path.Contains(h, StringComparison.OrdinalIgnoreCase));
                bool ours = name.StartsWith("rdpeek", StringComparison.OrdinalIgnoreCase);

                // Module scan only where it could matter (cheap filter first): RDP-named processes, anything
                // packaged (WindowsApps), and our own. That's what finds the real session host.
                bool packaged = path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
                if (!nameHit && !ours && !packaged) continue;

                var mods = new List<string>();
                string modErr = "";
                try { foreach (ProcessModule m in p.Modules) { mods.Add(m.FileName ?? m.ModuleName); m.Dispose(); } }
                catch (Exception ex) { modErr = ex.Message; }

                var sessionMods = mods.Where(m => SessionModules.Any(s =>
                    Path.GetFileName(m).StartsWith(s, StringComparison.OrdinalIgnoreCase) && m.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))).ToList();
                var ourMods = mods.Where(m => Path.GetFileName(m).Contains("rdpeek", StringComparison.OrdinalIgnoreCase)).ToList();

                if (!nameHit && !ours && sessionMods.Count == 0) continue;   // some unrelated packaged app

                if (name.Equals("rdpeek-plugin", StringComparison.OrdinalIgnoreCase)) diagPluginRunning = true;

                sb.AppendLine($"[{p.Id}] {name}");
                sb.AppendLine($"    path:    {path}");
                try { sb.AppendLine($"    started: {p.StartTime:yyyy-MM-dd HH:mm:ss}"); } catch { }
                try { if (p.MainWindowTitle.Length > 0) sb.AppendLine($"    title:   {p.MainWindowTitle}"); } catch { }
                if (modErr.Length > 0) sb.AppendLine($"    modules: (unreadable: {modErr})");
                foreach (var m in sessionMods) sb.AppendLine($"    RDP core: {m}  {Ver(m)}");
                foreach (var m in ourMods) sb.AppendLine($"    RDPeek:   {m}  {Ver(m)}");

                if (sessionMods.Count > 0)
                {
                    // rdpeek-window-plugin.dll is the in-proc AddIn; its presence proves the client read our AddIns.
                    bool loaded = ourMods.Any(m => Path.GetFileName(m).Contains("window", StringComparison.OrdinalIgnoreCase));
                    sessionHosts.Add((p.Id, name, loaded));
                    sb.AppendLine($"    => hosts an RDP session; RDPeek window plugin loaded in-process: {(loaded ? "YES" : "NO")}");
                }
                sb.AppendLine();
            }
        }

        if (sessionHosts.Count == 0)
            hints.Add("No process in this session has the RDP core loaded — no connection was open while collecting. " +
                      "Connect first (and leave it open), then collect again.");
        foreach (var (pid, name, loaded) in sessionHosts)
        {
            if (!loaded)
                hints.Add($"Session host {name} (pid {pid}) did NOT load the RDPeek window plugin. If it was started before " +
                          "RDPeek was installed/updated, fully quit the client (incl. its tray icon) and reconnect.");
            if (!name.Equals("mstsc", StringComparison.OrdinalIgnoreCase) && !name.Equals("msrdc", StringComparison.OrdinalIgnoreCase))
                hints.Add($"The RDP session is hosted by '{name}' (pid {pid}) — a process RDPeek's window detection doesn't know yet.");
        }
        if (sessionHosts.Count > 0 && !diagPluginRunning)
            hints.Add("rdpeek-plugin.exe is not running although a session is open — the client did not activate the " +
                      "RDPeek diag plugin (check registration.txt and logs\\rdpeek-plugin.log).");
        return sb.ToString();
    }

    private static string Ver(string file)
    {
        try { var v = FileVersionInfo.GetVersionInfo(file); return v.FileVersion is { Length: > 0 } s ? $"v{s}" : ""; }
        catch { return ""; }
    }

    // ---------------------------------------------------------------- windows

    private static string Windows(List<string> hints, List<(int Pid, string Name, bool)> sessionHosts)
    {
        var sb = new StringBuilder();
        var detected = RdpWindows.Enumerate();
        sb.AppendLine($"Windows the Companion recognises as RDP sessions: {detected.Count}");
        foreach (var w in detected)
            sb.AppendLine($"  pid={w.Pid}  hwnd=0x{w.Hwnd:X}  host='{w.Host}'  title='{w.Title}'");
        sb.AppendLine();

        var pids = sessionHosts.Select(h => h.Pid).ToHashSet();
        var names = new Dictionary<int, string>();
        sb.AppendLine("All visible top-level windows of RDP-related processes:");
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint upid);
            int pid = (int)upid;
            if (!names.TryGetValue(pid, out var pname))
            {
                try { using var pr = Process.GetProcessById(pid); pname = pr.ProcessName; } catch { pname = "?"; }
                names[pid] = pname;
            }
            bool rdpish = pids.Contains(pid) || ClientNameHints.Any(h => pname.Contains(h, StringComparison.OrdinalIgnoreCase));
            if (!rdpish) return true;

            var cls = new StringBuilder(256); GetClassName(hwnd, cls, cls.Capacity);
            var title = new StringBuilder(512); GetWindowText(hwnd, title, title.Capacity);
            GetWindowRect(hwnd, out var r);
            sb.AppendLine($"  [{pid}] {pname,-14} hwnd=0x{hwnd:X}  {r.Right - r.Left}x{r.Bottom - r.Top}  class='{cls}'  title='{title}'");
            return true;
        }, IntPtr.Zero);

        var detectedPids = detected.Select(w => w.Pid).ToHashSet();
        foreach (var h in sessionHosts.Where(h => !detectedPids.Contains(h.Pid)))
            hints.Add($"Session host {h.Name} (pid {h.Pid}) has no window the Companion recognises (see windows.txt).");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- pipes

    private static string Pipes(List<string> hints, List<(int Pid, string Name, bool)> sessionHosts)
    {
        var sb = new StringBuilder();
        var ours = Directory.GetFiles(@"\\.\pipe\")
            .Select(Path.GetFileName)
            .Where(n => n is not null && n.Contains("rdpeek", StringComparison.OrdinalIgnoreCase))
            .ToList();
        sb.AppendLine("RDPeek named pipes:");
        foreach (var p in ours) sb.AppendLine($"  \\\\.\\pipe\\{p}");
        if (ours.Count == 0) sb.AppendLine("  (none)");

        if (!ours.Contains(Broker.PipeName, StringComparer.OrdinalIgnoreCase))
            hints.Add($"The broker pipe '{Broker.PipeName}' isn't up — the Companion isn't running (or is elevated while the plugin isn't).");
        foreach (var h in sessionHosts)
            if (!ours.Contains($"rdpeek-window-{h.Pid}", StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"  (missing rdpeek-window-{h.Pid} for session host {h.Name})");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- registration

    private static string Registration(List<string> hints)
    {
        var sb = new StringBuilder();
        var reports = PluginDoctor.Run();
        sb.AppendLine(@"Terminal Server Client\Default\AddIns (HKCU + HKLM 64/32) with activation smoke test:");
        sb.AppendLine();
        foreach (var r in reports)
        {
            sb.AppendLine($"[{r.Worst}] {r.Source}  {r.PluginKey}  Name={r.Name}");
            sb.AppendLine($"    activation={r.Activation}  module={r.ModulePath}  bitness={r.Bitness}  clsid={r.Clsid}");
            foreach (var c in r.Checks) sb.AppendLine($"    {c.Severity,-4} {c.Message}");
            sb.AppendLine();
        }
        if (reports.Count == 0) sb.AppendLine("  (no AddIns registered at all)");

        bool diag = reports.Any(r => r.PluginKey.Equals("RDPeek", StringComparison.OrdinalIgnoreCase));
        bool win = reports.Any(r => r.PluginKey.Equals("RDPeekWindow", StringComparison.OrdinalIgnoreCase));
        if (!diag) hints.Add(@"The RDPeek diag plugin is NOT registered (no AddIns\RDPeek) — repair/reinstall RDPeek.");
        if (!win) hints.Add(@"The RDPeek window plugin is NOT registered (no AddIns\RDPeekWindow) — repair/reinstall RDPeek.");
        foreach (var r in reports.Where(r => r.PluginKey.StartsWith("RDPeek", StringComparison.OrdinalIgnoreCase) && r.Worst == "Fail"))
            hints.Add($"Registration check FAILED for {r.PluginKey} ({r.Source}) — see registration.txt.");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- event logs

    private static string WevtUtil(string log, string? xpath, int count)
    {
        var psi = new ProcessStartInfo("wevtutil.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("qe"); psi.ArgumentList.Add(log);
        if (xpath is not null) psi.ArgumentList.Add($"/q:{xpath}");
        psi.ArgumentList.Add($"/c:{count}"); psi.ArgumentList.Add("/rd:true"); psi.ArgumentList.Add("/f:text");
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { } return $"(wevtutil timed out reading {log})"; }
        string o = stdout.Result, e = stderr.Result;
        return $"# {log}  (newest first, max {count})\r\n\r\n" + (o.Length > 0 ? o : "(no events)") +
               (e.Length > 0 ? "\r\n\r\n# wevtutil stderr:\r\n" + e : "");
    }

    // ---------------------------------------------------------------- logs

    private static string Logs(string dest, List<string> hints)
    {
        Directory.CreateDirectory(dest);
        var index = new StringBuilder();
        string temp = Path.GetTempPath();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // 1) RDPeek's own logs. The window plugin runs INSIDE the client process and logs to %TEMP% — for a
        //    packaged client (Windows App) that write can be redirected into the package's LocalCache, so
        //    look there too.
        index.AppendLine("RDPeek logs:");
        var rdpeekLogs = new List<string>();
        rdpeekLogs.AddRange(SafeFiles(temp, "rdpeek-*.log", SearchOption.TopDirectoryOnly));
        foreach (var pkgDir in RdpPackageDataDirs(local))
            rdpeekLogs.AddRange(SafeFiles(pkgDir, "rdpeek-*.log", SearchOption.AllDirectories));
        foreach (var f in rdpeekLogs.Distinct(StringComparer.OrdinalIgnoreCase))
            index.AppendLine("  " + CopyTail(f, Path.Combine(dest, "rdpeek"), MaxLogBytes));
        if (rdpeekLogs.Count == 0) index.AppendLine("  (none found)");

        string pluginLog = Path.Combine(temp, "rdpeek-plugin.log");
        if (!File.Exists(pluginLog))
            hints.Add("No rdpeek-plugin.log — the RDP client has never started the RDPeek diag plugin on this machine.");
        else if (File.GetLastWriteTime(pluginLog) < DateTime.Now.AddHours(-6))
            hints.Add($"rdpeek-plugin.log was last written {File.GetLastWriteTime(pluginLog):g} — the plugin hasn't run for recent connections.");
        if (!rdpeekLogs.Any(f => Path.GetFileName(f).Contains("window", StringComparison.OrdinalIgnoreCase)))
            hints.Add("No rdpeek-window-plugin.log anywhere — the window plugin has never been loaded by an RDP client here.");
        foreach (var f in rdpeekLogs.Where(f => f.StartsWith(local + @"\Packages", StringComparison.OrdinalIgnoreCase)))
            hints.Add($"Found an RDPeek log inside a packaged client's private storage ({f}) — the client is virtualising our files.");

        // 2) The RDP client's own logs/traces (newest first, recent only, size-capped).
        index.AppendLine();
        index.AppendLine("RDP client logs (last 48h, newest first, capped):");
        var cutoff = DateTime.Now.AddHours(-48);
        var clientFiles = new List<FileInfo>();
        foreach (var dir in RdpPackageDataDirs(local).Append(Path.Combine(temp, "DiagOutputDir")))
            foreach (var f in SafeFiles(dir, "*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is not (".log" or ".txt" or ".etl" or ".json")) continue;
                if (Path.GetFileName(f).StartsWith("rdpeek", StringComparison.OrdinalIgnoreCase)) continue;
                try { var fi = new FileInfo(f); if (fi.LastWriteTime >= cutoff) clientFiles.Add(fi); } catch { }
            }
        long budget = MaxClientLogBudget;
        foreach (var fi in clientFiles.OrderByDescending(f => f.LastWriteTime))
        {
            if (fi.Length > budget) { index.AppendLine($"  skipped (budget): {fi.FullName} ({fi.Length:N0} B)"); continue; }
            budget -= fi.Length;
            string rel = fi.FullName.StartsWith(local, StringComparison.OrdinalIgnoreCase) ? fi.FullName[local.Length..] : fi.FullName[temp.Length..];
            string target = Path.Combine(dest, "client", rel.TrimStart('\\').Replace(':', '_'));
            index.AppendLine("  " + CopyTail(fi.FullName, Path.GetDirectoryName(target)!, long.MaxValue));
        }
        if (clientFiles.Count == 0) index.AppendLine("  (none found)");
        return index.ToString();
    }

    private static IEnumerable<string> RdpPackageDataDirs(string localAppData)
    {
        string root = Path.Combine(localAppData, "Packages");
        if (!Directory.Exists(root)) yield break;
        foreach (var d in SafeDirs(root))
            if (PackageHints.Any(h => Path.GetFileName(d).Contains(h, StringComparison.OrdinalIgnoreCase)))
                yield return d;
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.GetDirectories(dir); } catch { return Array.Empty<string>(); }
    }

    private static List<string> SafeFiles(string dir, string pattern, SearchOption opt)
    {
        if (!Directory.Exists(dir)) return new();
        try
        {
            return Directory.EnumerateFiles(dir, pattern, new EnumerationOptions
            {
                RecurseSubdirectories = opt == SearchOption.AllDirectories,
                IgnoreInaccessible = true, MaxRecursionDepth = 8,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).ToList();
        }
        catch { return new(); }
    }

    /// <summary>Copy a (possibly still-open) file, keeping at most its last <paramref name="max"/> bytes.</summary>
    private static string CopyTail(string src, string destDir, long max)
    {
        try
        {
            Directory.CreateDirectory(destDir);
            string dst = Path.Combine(destDir, Path.GetFileName(src));
            using var i = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = i.Length;
            if (len > max) i.Seek(len - max, SeekOrigin.Begin);
            using var o = File.Create(dst);
            i.CopyTo(o);
            return $"{src}  ({len:N0} B{(len > max ? ", tail kept" : "")}, modified {File.GetLastWriteTime(src):g})";
        }
        catch (Exception ex) { return $"{src}  (copy failed: {ex.Message})"; }
    }

    // ---------------------------------------------------------------- native

    private static string ImagePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(1024); int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
        }
        finally { CloseHandle(h); }
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lparam);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lparam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder s, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder s, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
}

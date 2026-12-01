using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PriorityKeeper.Models;

namespace PriorityKeeper.Services;

public class GameProfileEngine : IDisposable
{
    private readonly object _lock = new();
    private List<GameProfile> _profiles = new();
    private readonly Dictionary<int, ThrottledProcessRecord> _throttledRecords = new();
    private readonly Dictionary<int, (TimeSpan CpuTime, DateTime SampleTime)> _cpuSamples = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private string? _previousPowerPlanGuid;
    private bool _qosApplied;
    private DisplayModeOption? _previousDisplayMode;
    private bool _timerBoostApplied;

    public bool AutoStretchedEnabled { get; set; }
    public int StretchedWidth { get; set; } = 1440;
    public int StretchedHeight { get; set; } = 1080;
    public int StretchedRefreshRate { get; set; } = 0;
    public bool HighTimerResolutionEnabled { get; set; } = true;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "iexplore"
    };

    private static readonly HashSet<string> UpdaterAndLauncherProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "EpicGamesLauncher", "EpicWebHelper", "Battle.net",
        "EADesktop", "EABackgroundService", "UbisoftConnect", "upc",
        "OneDrive", "Dropbox", "GoogleDriveFS", "qbittorrent", "utorrent", "BitTorrent", "IDMan",
        "AdobeUpdateService", "CCleaner", "CCleaner64", "wallpaper32", "wallpaper64",
        "UsoClient", "TrustedInstaller", "TiWorker", "wuauclt"
    };

    private static readonly HashSet<string> ProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "svchost", "dwm", "explorer", "Taskmgr", "PriorityKeeper",
        "audiodg", "fontdrvhost", "sihost", "ctfmon", "RuntimeBroker", "Memory Compression",
        "vgc", "vgtray", "RiotClientServices", "RiotClientCrashHandler",
        "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "BattlEye"
    };

    public string? ActiveGameName { get; private set; }
    public bool IsGameModeActive => !string.IsNullOrEmpty(ActiveGameName);

    public event Action? StateChanged;

    public void Configure(List<GameProfile> profiles)
    {
        lock (_lock)
        {
            _profiles = profiles;
        }
    }

    public bool IsPidThrottled(int pid)
    {
        lock (_lock)
        {
            return _throttledRecords.ContainsKey(pid);
        }
    }

    public List<ThrottledProcessRecord> GetThrottledSnapshot()
    {
        lock (_lock)
        {
            return _throttledRecords.Values.ToList();
        }
    }

    public void Start()
    {
        if (_loopTask != null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                Tick();
                await Task.Delay(3500, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep resilient
            }
        }
    }

    public void Tick()
    {
        List<GameProfile> enabledProfiles;
        lock (_lock)
        {
            enabledProfiles = _profiles.Where(p => p.Enabled).ToList();
            foreach (var p in _profiles)
            {
                p.IsRunning = false;
            }
        }

        if (enabledProfiles.Count == 0)
        {
            RestoreAllIfNeeded();
            return;
        }

        var profileMap = enabledProfiles
            .GroupBy(p => PriorityRule.NormalizeName(p.GameProcessName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        Process[] allProcs;
        try
        {
            allProcs = Process.GetProcesses();
        }
        catch
        {
            return;
        }

        var now = DateTime.UtcNow;
        int cores = Math.Max(1, Environment.ProcessorCount);
        var currentPids = new HashSet<int>();
        GameProfile? activeProfile = null;
        var runningList = new List<(Process Proc, int Pid, string Name, double CpuPct)>();

        foreach (var proc in allProcs)
        {
            try
            {
                int pid = proc.Id;
                if (pid == 0 || pid == 4)
                {
                    proc.Dispose();
                    continue;
                }

                currentPids.Add(pid);
                string name = proc.ProcessName;

                double cpuPct = 0;
                try
                {
                    TimeSpan cpuTime = proc.TotalProcessorTime;
                    if (_cpuSamples.TryGetValue(pid, out var prev))
                    {
                        double elapsedMs = (now - prev.SampleTime).TotalMilliseconds;
                        if (elapsedMs > 100)
                        {
                            double deltaMs = (cpuTime - prev.CpuTime).TotalMilliseconds;
                            cpuPct = Math.Clamp((deltaMs / (elapsedMs * cores)) * 100.0, 0, 100);
                        }
                    }
                    _cpuSamples[pid] = (cpuTime, now);
                }
                catch { }

                if (profileMap.TryGetValue(name, out var matchedProfile))
                {
                    matchedProfile.IsRunning = true;
                    activeProfile ??= matchedProfile;
                }

                runningList.Add((proc, pid, name, cpuPct));
            }
            catch
            {
                proc.Dispose();
            }
        }

        // Clean up exited CPU sample PIDs
        foreach (var oldPid in _cpuSamples.Keys.Where(k => !currentPids.Contains(k)).ToList())
        {
            _cpuSamples.Remove(oldPid);
        }

        bool changed = false;

        if (activeProfile != null)
        {
            string newGameName = activeProfile.DisplayName;
            if (ActiveGameName != newGameName)
            {
                ActiveGameName = newGameName;
                ActivateSystemGameBoost(newGameName);
                changed = true;
            }

            foreach (var (proc, pid, name, cpuPct) in runningList)
            {
                try
                {
                    // 1. Boost any running game from enabled profiles
                    if (profileMap.TryGetValue(name, out var gameProf))
                    {
                        if (proc.PriorityClass != gameProf.GamePriority)
                        {
                            proc.PriorityClass = gameProf.GamePriority;
                        }
                        continue;
                    }

                    // 2. Skip protected system & anti-cheat processes
                    if (ProtectedSystemProcesses.Contains(name))
                    {
                        continue;
                    }

                    // 3. Determine if this background process could interfere with the game
                    string? reason = null;
                    if (activeProfile.ThrottleBrowsers && BrowserProcesses.Contains(name))
                    {
                        reason = "Browser";
                    }
                    else if (activeProfile.ThrottleUpdatersAndLaunchers && UpdaterAndLauncherProcesses.Contains(name))
                    {
                        reason = "Launcher / Updater";
                    }
                    else if (activeProfile.ThrottleHeavyCpuApps && cpuPct >= 6.0)
                    {
                        reason = $"High CPU ({Math.Round(cpuPct, 1)}%)";
                    }

                    if (reason != null)
                    {
                        var currentPrio = proc.PriorityClass;
                        var targetPrio = activeProfile.BackgroundThrottlePriority;

                        lock (_lock)
                        {
                            if (!_throttledRecords.ContainsKey(pid))
                            {
                                _throttledRecords[pid] = new ThrottledProcessRecord
                                {
                                    Pid = pid,
                                    ProcessName = name,
                                    OriginalPriority = currentPrio,
                                    CurrentThrottledPriority = targetPrio,
                                    Reason = reason
                                };
                                changed = true;
                            }
                        }

                        if (currentPrio != targetPrio)
                        {
                            proc.PriorityClass = targetPrio;
                        }
                    }
                }
                catch
                {
                    // Access denied or exited
                }
                finally
                {
                    proc.Dispose();
                }
            }

            // Remove exited PIDs from throttled list
            lock (_lock)
            {
                foreach (var deadPid in _throttledRecords.Keys.Where(k => !currentPids.Contains(k)).ToList())
                {
                    _throttledRecords.Remove(deadPid);
                    changed = true;
                }
            }
        }
        else
        {
            foreach (var item in runningList)
            {
                item.Proc.Dispose();
            }
            if (RestoreAllIfNeeded())
            {
                changed = true;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    public bool RestoreAllIfNeeded()
    {
        List<ThrottledProcessRecord> toRestore;
        bool wasActive = IsGameModeActive;

        lock (_lock)
        {
            if (_throttledRecords.Count == 0 && !wasActive)
            {
                return false;
            }
            toRestore = _throttledRecords.Values.ToList();
            _throttledRecords.Clear();
            ActiveGameName = null;
        }

        foreach (var rec in toRestore)
        {
            try
            {
                using var proc = Process.GetProcessById(rec.Pid);
                if (proc.PriorityClass != rec.OriginalPriority)
                {
                    proc.PriorityClass = rec.OriginalPriority;
                }
            }
            catch
            {
                // Process already exited
            }
        }

        DeactivateSystemGameBoost();
        return true;
    }

    private void ActivateSystemGameBoost(string gameExeName)
    {
        // 1. Switch to High Performance Power Plan (remembering previous plan)
        try
        {
            string? currentGuid = GetActivePowerPlanGuid();
            const string highPerfGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
            if (!string.IsNullOrEmpty(currentGuid) && !currentGuid.Equals(highPerfGuid, StringComparison.OrdinalIgnoreCase))
            {
                _previousPowerPlanGuid = currentGuid;
                RunHidden("powercfg", $"/setactive {highPerfGuid}");
            }
        }
        catch { }

        // 2. Network QoS (DSCP 46 for Game) & Multimedia Throttling Disable (requires Admin)
        if (PriorityEngine.IsRunningAsAdmin())
        {
            try
            {
                using var qosKey = Registry.LocalMachine.CreateSubKey(
                    @"SOFTWARE\Policies\Microsoft\Windows\QoS\PriorityKeeper_Game", true);
                if (qosKey != null)
                {
                    qosKey.SetValue("Version", "1.0", RegistryValueKind.String);
                    qosKey.SetValue("Application Name", gameExeName, RegistryValueKind.String);
                    qosKey.SetValue("Protocol", "*", RegistryValueKind.String);
                    qosKey.SetValue("Local Port", "*", RegistryValueKind.String);
                    qosKey.SetValue("Remote Port", "*", RegistryValueKind.String);
                    qosKey.SetValue("DSCP Value", "46", RegistryValueKind.String);
                    qosKey.SetValue("Throttle Rate", "-1", RegistryValueKind.String);
                    _qosApplied = true;
                }

                using var mmKey = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", true);
                if (mmKey != null)
                {
                    mmKey.SetValue("NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
                    mmKey.SetValue("SystemResponsiveness", 0, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        // 3. Trim standby RAM from heavy background apps once when game starts
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (ProtectedSystemProcesses.Contains(proc.ProcessName)) continue;
                if (proc.ProcessName.Equals(PriorityRule.NormalizeName(gameExeName), StringComparison.OrdinalIgnoreCase)) continue;
                if (proc.WorkingSet64 > 200 * 1024 * 1024)
                {
                    SetProcessWorkingSetSize(proc.Handle, (IntPtr)(-1), (IntPtr)(-1));
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
        // 4. 0.5ms Timer Resolution for lower input lag & frame pacing
        if (HighTimerResolutionEnabled)
        {
            DisplayAndGamingService.SetHighTimerResolution(true);
            _timerBoostApplied = true;
        }

        // 5. Auto True Stretched Resolution
        if (AutoStretchedEnabled && StretchedWidth > 0 && StretchedHeight > 0)
        {
            var current = DisplayAndGamingService.GetCurrentDisplayMode();
            if (current.Width != StretchedWidth || current.Height != StretchedHeight)
            {
                _previousDisplayMode = current;
                DisplayAndGamingService.SetDisplayResolution(StretchedWidth, StretchedHeight, StretchedRefreshRate, out _);
            }
        }
    }

    private void DeactivateSystemGameBoost()
    {
        if (_timerBoostApplied)
        {
            DisplayAndGamingService.SetHighTimerResolution(false);
            _timerBoostApplied = false;
        }

        if (_previousDisplayMode != null)
        {
            DisplayAndGamingService.SetDisplayResolution(
                _previousDisplayMode.Width,
                _previousDisplayMode.Height,
                _previousDisplayMode.RefreshRate,
                out _);
            _previousDisplayMode = null;
        }
        if (!string.IsNullOrEmpty(_previousPowerPlanGuid))
        {
            RunHidden("powercfg", $"/setactive {_previousPowerPlanGuid}");
            _previousPowerPlanGuid = null;
        }

        if (_qosApplied)
        {
            try
            {
                Registry.LocalMachine.DeleteSubKeyTree(
                    @"SOFTWARE\Policies\Microsoft\Windows\QoS\PriorityKeeper_Game", false);
            }
            catch { }
            _qosApplied = false;
        }
    }

    private static string? GetActivePowerPlanGuid()
    {
        try
        {
            var psi = new ProcessStartInfo("powercfg", "/getactivescheme")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            string output = p?.StandardOutput.ReadToEnd() ?? string.Empty;
            p?.WaitForExit(1500);

            int colonIdx = output.IndexOf(':');
            if (colonIdx < 0) return null;
            string rest = output[(colonIdx + 1)..].Trim();
            int spaceIdx = rest.IndexOf(' ');
            return spaceIdx > 0 ? rest[..spaceIdx].Trim() : rest;
        }
        catch
        {
            return null;
        }
    }

    private static void RunHidden(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(1500);
        }
        catch { }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        RestoreAllIfNeeded();
    }
}

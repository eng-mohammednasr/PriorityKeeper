using System.Diagnostics;
using System.Runtime.InteropServices;
using PriorityKeeper.Models;

namespace PriorityKeeper.Services;

public class PerformanceDoctorService
{
    private readonly Dictionary<int, (TimeSpan CpuTime, DateTime SampleTime)> _prevSamples = new();
    private DateTime _lastPowerPlanCheck = DateTime.MinValue;
    private (string Name, bool IsHighPerf) _cachedPowerPlan = ("Unknown", false);

    private static readonly HashSet<string> ProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "svchost", "dwm", "explorer", "Taskmgr", "PriorityKeeper",
        "audiodg", "fontdrvhost", "sihost", "ctfmon", "RuntimeBroker", "Memory Compression",
        "vgc", "vgtray", "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService"
    };

    public List<SpikeLogEntry> SpikeHistory { get; } = new();
    public bool AutoOptimizeEnabled { get; set; } = false;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    public SystemHealthSnapshot SampleAndDiagnose()
    {
        var snapshot = new SystemHealthSnapshot();
        var now = DateTime.UtcNow;

        // 1. RAM stats
        var memStatus = new MEMORYSTATUSEX();
        if (GlobalMemoryStatusEx(memStatus))
        {
            snapshot.RamUsedPercent = memStatus.dwMemoryLoad;
            snapshot.RamTotalGB = Math.Round(memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
            snapshot.RamAvailableGB = Math.Round(memStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0), 1);
        }

        // 2. Power plan (cached every 15s)
        if ((now - _lastPowerPlanCheck).TotalSeconds > 15)
        {
            _cachedPowerPlan = QueryActivePowerPlan();
            _lastPowerPlanCheck = now;
        }
        snapshot.PowerPlanName = _cachedPowerPlan.Name;
        snapshot.IsHighPerformancePlan = _cachedPowerPlan.IsHighPerf;

        // 3. Foreground window PID
        IntPtr fgHwnd = GetForegroundWindow();
        int fgPid = 0;
        if (fgHwnd != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fgHwnd, out uint pid);
            fgPid = (int)pid;
        }
        snapshot.ForegroundPid = fgPid;

        // 4. Process CPU & Memory sampling
        var usages = new List<ProcessResourceUsage>();
        var currentPids = new HashSet<int>();
        int cores = Math.Max(1, Environment.ProcessorCount);
        double totalCpuSum = 0;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                int pid = proc.Id;
                if (pid == 0 || pid == 4) continue;
                currentPids.Add(pid);

                string name = proc.ProcessName;
                if (pid == fgPid)
                {
                    snapshot.ForegroundProcessName = name;
                }

                TimeSpan cpuTime = proc.TotalProcessorTime;
                double cpuPct = 0;

                if (_prevSamples.TryGetValue(pid, out var prev))
                {
                    double elapsedMs = (now - prev.SampleTime).TotalMilliseconds;
                    if (elapsedMs > 100)
                    {
                        double cpuDeltaMs = (cpuTime - prev.CpuTime).TotalMilliseconds;
                        cpuPct = Math.Clamp((cpuDeltaMs / (elapsedMs * cores)) * 100.0, 0, 100);
                    }
                }
                _prevSamples[pid] = (cpuTime, now);
                totalCpuSum += cpuPct;

                string prio = "Protected";
                try
                {
                    prio = proc.PriorityClass.ToString();
                }
                catch { }

                usages.Add(new ProcessResourceUsage
                {
                    Pid = pid,
                    ProcessName = name,
                    CpuPercent = Math.Round(cpuPct, 1),
                    MemoryMB = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 0),
                    Priority = prio,
                    IsForeground = pid == fgPid
                });
            }
            catch
            {
                // Process exited or access denied
            }
            finally
            {
                proc.Dispose();
            }
        }

        // Clean up exited PIDs
        foreach (var oldPid in _prevSamples.Keys.Where(k => !currentPids.Contains(k)).ToList())
        {
            _prevSamples.Remove(oldPid);
        }

        snapshot.TotalCpuPercent = Math.Round(Math.Clamp(totalCpuSum, 0, 100), 1);
        snapshot.TopProcesses = usages
            .OrderByDescending(u => u.CpuPercent)
            .ThenByDescending(u => u.MemoryMB)
            .Take(12)
            .ToList();

        // 5. Diagnose potential FPS drop causes
        AnalyzeIssues(snapshot, usages);

        // 6. Auto-optimize if enabled
        if (AutoOptimizeEnabled && snapshot.Issues.Any(i => i.Severity != "OK"))
        {
            ApplySmartFixes(snapshot, includePowerPlan: false, trimMemory: snapshot.RamUsedPercent >= 88);
        }

        return snapshot;
    }

    private void AnalyzeIssues(SystemHealthSnapshot snapshot, List<ProcessResourceUsage> allUsages)
    {
        // Background CPU hogs (exclude foreground, system/anti-cheat, and apps already boosted to High/RealTime)
        var bgCpuHogs = allUsages
            .Where(u => !u.IsForeground
                     && !ProtectedSystemProcesses.Contains(u.ProcessName)
                     && !string.Equals(u.Priority, "High", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(u.Priority, "RealTime", StringComparison.OrdinalIgnoreCase)
                     && u.CpuPercent >= 10.0)
            .OrderByDescending(u => u.CpuPercent)
            .ToList();

        if (bgCpuHogs.Count > 0)
        {
            var top = bgCpuHogs.First();
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = top.CpuPercent >= 20 ? "Critical" : "Warning",
                Title = $"Background CPU Hog: {top.DisplayName} ({top.CpuPercent}% CPU)",
                Details = $"{bgCpuHogs.Count} background app(s) are competing with your game for CPU time.",
                FixActionKey = "ThrottleBg"
            });

            if (top.CpuPercent >= 15.0)
            {
                AddSpikeLog("Background CPU Spike", $"{top.DisplayName} ({top.CpuPercent}% CPU)",
                    AutoOptimizeEnabled ? "Auto-throttled to BelowNormal" : "Detected (Click Fix Now)");
            }
        }

        // Total CPU saturation
        if (snapshot.TotalCpuPercent >= 88)
        {
            var topAny = allUsages.FirstOrDefault();
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "Critical",
                Title = $"High Total CPU Load ({snapshot.TotalCpuPercent}%)",
                Details = topAny != null
                    ? $"CPU is near 100%, causing stutters. Top process: {topAny.DisplayName} ({topAny.CpuPercent}%)."
                    : "CPU is near 100%, causing frame drops.",
                FixActionKey = "ThrottleBg"
            });
        }

        // RAM pressure
        if (snapshot.RamUsedPercent >= 85)
        {
            var topRam = allUsages
                .Where(u => !u.IsForeground && !ProtectedSystemProcesses.Contains(u.ProcessName))
                .OrderByDescending(u => u.MemoryMB)
                .FirstOrDefault();

            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = snapshot.RamUsedPercent >= 92 ? "Critical" : "Warning",
                Title = $"High RAM Usage ({snapshot.RamUsedPercent}% used, {snapshot.RamAvailableGB} GB free)",
                Details = topRam != null
                    ? $"Low free RAM causes disk paging & stutters. Top background RAM user: {topRam.DisplayName} ({topRam.MemoryMB} MB)."
                    : "Low free RAM can cause severe frame drops.",
                FixActionKey = "TrimRam"
            });

            if (snapshot.RamUsedPercent >= 90)
            {
                AddSpikeLog("RAM Pressure", $"{snapshot.RamUsedPercent}% ({topRam?.DisplayName ?? "System"})",
                    AutoOptimizeEnabled ? "Trimmed background RAM" : "Detected");
            }
        }

        // Power Plan check
        if (!snapshot.IsHighPerformancePlan)
        {
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "Warning",
                Title = $"Power Plan is '{snapshot.PowerPlanName}'",
                Details = "Non-High Performance plans can throttle CPU clock speeds during gaming and cause FPS drops.",
                FixActionKey = "PowerPlan"
            });
        }

        if (snapshot.Issues.Count == 0)
        {
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "OK",
                Title = "System looks healthy",
                Details = "No CPU bottlenecks, RAM pressure, or power throttling detected right now.",
                FixActionKey = string.Empty
            });
        }
    }

    private void AddSpikeLog(string reason, string culprit, string action)
    {
        // Avoid spamming duplicate entries within 10 seconds
        var last = SpikeHistory.FirstOrDefault();
        if (last != null && (DateTime.Now - last.Timestamp).TotalSeconds < 10 && last.Culprit == culprit)
        {
            return;
        }

        SpikeHistory.Insert(0, new SpikeLogEntry
        {
            Timestamp = DateTime.Now,
            Reason = reason,
            Culprit = culprit,
            ActionTaken = action
        });

        if (SpikeHistory.Count > 50)
        {
            SpikeHistory.RemoveAt(SpikeHistory.Count - 1);
        }
    }

    public List<string> ApplySmartFixes(SystemHealthSnapshot snapshot, bool includePowerPlan = true, bool trimMemory = true)
    {
        var actions = new List<string>();

        // 1. Switch to High Performance power plan if requested
        if (includePowerPlan && !snapshot.IsHighPerformancePlan)
        {
            if (TrySetHighPerformancePowerPlan())
            {
                _lastPowerPlanCheck = DateTime.MinValue;
                actions.Add("Switched Windows Power Plan to High Performance.");
            }
        }

        // 2. Throttle background CPU hogs (>= 8% CPU, excluding High/RealTime priority games/apps)
        int throttledCount = 0;
        foreach (var procInfo in snapshot.TopProcesses.Where(p =>
            !p.IsForeground &&
            !ProtectedSystemProcesses.Contains(p.ProcessName) &&
            !string.Equals(p.Priority, "High", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(p.Priority, "RealTime", StringComparison.OrdinalIgnoreCase) &&
            p.CpuPercent >= 8.0))
        {
            try
            {
                using var proc = Process.GetProcessById(procInfo.Pid);
                if (proc.PriorityClass != ProcessPriorityClass.BelowNormal &&
                    proc.PriorityClass != ProcessPriorityClass.Idle)
                {
                    proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                    throttledCount++;
                }
            }
            catch { }
        }
        if (throttledCount > 0)
        {
            actions.Add($"Lowered priority of {throttledCount} background CPU-hogging app(s) to BelowNormal.");
        }

        // 3. Boost foreground app if it's not a protected system process
        if (snapshot.ForegroundPid > 0 &&
            !string.IsNullOrEmpty(snapshot.ForegroundProcessName) &&
            !ProtectedSystemProcesses.Contains(snapshot.ForegroundProcessName))
        {
            try
            {
                using var fgProc = Process.GetProcessById(snapshot.ForegroundPid);
                if (fgProc.PriorityClass == ProcessPriorityClass.Normal ||
                    fgProc.PriorityClass == ProcessPriorityClass.BelowNormal)
                {
                    fgProc.PriorityClass = ProcessPriorityClass.High;
                    actions.Add($"Boosted active app ({snapshot.ForegroundProcessName}.exe) to High priority.");
                }
            }
            catch { }
        }

        // 4. Trim working sets of heavy background apps if RAM is high
        if (trimMemory && snapshot.RamUsedPercent >= 80)
        {
            int trimmed = 0;
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == snapshot.ForegroundPid || ProtectedSystemProcesses.Contains(proc.ProcessName))
                        continue;

                    if (proc.WorkingSet64 > 150 * 1024 * 1024) // > 150 MB
                    {
                        SetProcessWorkingSetSize(proc.Handle, (IntPtr)(-1), (IntPtr)(-1));
                        trimmed++;
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
            if (trimmed > 0)
            {
                actions.Add($"Freed standby RAM from {trimmed} heavy background app(s).");
            }
        }

        return actions;
    }

    private static (string Name, bool IsHighPerf) QueryActivePowerPlan()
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

            int openParen = output.IndexOf('(');
            int closeParen = output.LastIndexOf(')');
            string name = (openParen >= 0 && closeParen > openParen)
                ? output.Substring(openParen + 1, closeParen - openParen - 1).Trim()
                : "Unknown";

            bool isHigh = output.Contains("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", StringComparison.OrdinalIgnoreCase)
                       || name.Contains("High performance", StringComparison.OrdinalIgnoreCase)
                       || name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase);

            return (name, isHigh);
        }
        catch
        {
            return ("Unknown", false);
        }
    }

    private static bool TrySetHighPerformancePowerPlan()
    {
        try
        {
            var psi = new ProcessStartInfo("powercfg", "/setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(2000);
            return p?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}

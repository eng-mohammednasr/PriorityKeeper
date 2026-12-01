using System.Diagnostics;
using System.Security.Principal;
using PriorityKeeper.Models;

namespace PriorityKeeper.Services;

public class PriorityEngine : IDisposable
{
    private readonly object _lock = new();
    private List<PriorityRule> _rules = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _intervalMs = 1500;
    private bool _autoEnforce = true;

    public event Action? RulesAppliedOrUpdated;
    public Func<int, bool>? IsPidOverriddenByGameMode { get; set; }

    public void Configure(List<PriorityRule> rules, bool autoEnforce, int intervalMs)
    {
        lock (_lock)
        {
            _rules = rules;
            _autoEnforce = autoEnforce;
            _intervalMs = Math.Clamp(intervalMs, 500, 10000);
        }
    }

    public void Start()
    {
        if (_loopTask != null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => MonitorLoopAsync(_cts.Token));
    }

    private async Task MonitorLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                bool shouldRun;
                int delay;
                lock (_lock)
                {
                    shouldRun = _autoEnforce;
                    delay = _intervalMs;
                }

                if (shouldRun)
                {
                    EnforceRulesNow();
                }

                await Task.Delay(delay, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep background loop resilient
            }
        }
    }

    public bool EnforceRulesNow()
    {
        List<PriorityRule> activeRules;
        lock (_lock)
        {
            activeRules = _rules.Where(r => r.Enabled).ToList();
            foreach (var r in _rules)
            {
                r.IsCurrentlyRunning = false;
                r.LastAttemptAccessDenied = false;
            }
        }

        if (activeRules.Count == 0) return false;

        var ruleLookup = new Dictionary<string, PriorityRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in activeRules)
        {
            ruleLookup[PriorityRule.NormalizeName(r.ProcessName)] = r;
        }

        bool anyUpdated = false;
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return false;
        }

        foreach (var proc in processes)
        {
            try
            {
                string name = proc.ProcessName;
                if (ruleLookup.TryGetValue(name, out var rule))
                {
                    rule.IsCurrentlyRunning = true;
                    if (IsPidOverriddenByGameMode?.Invoke(proc.Id) == true)
                    {
                        continue;
                    }
                    if (proc.PriorityClass != rule.TargetPriority)
                    {
                        proc.PriorityClass = rule.TargetPriority;
                        rule.LastApplied = DateTime.Now;
                        rule.ApplyCount++;
                        anyUpdated = true;
                    }
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is UnauthorizedAccessException)
            {
                if (ruleLookup.TryGetValue(proc.ProcessName, out var rule))
                {
                    rule.LastAttemptAccessDenied = true;
                }
            }
            catch
            {
                // Process may have exited between GetProcesses() and PriorityClass access
            }
            finally
            {
                proc.Dispose();
            }
        }

        if (anyUpdated)
        {
            RulesAppliedOrUpdated?.Invoke();
        }

        return anyUpdated;
    }

    public List<ProcessInfoItem> GetRunningProcessesSnapshot()
    {
        Dictionary<string, PriorityRule> ruleLookup;
        lock (_lock)
        {
            ruleLookup = _rules
                .GroupBy(r => PriorityRule.NormalizeName(r.ProcessName), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }

        var list = new List<ProcessInfoItem>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                string name = proc.ProcessName;
                var item = new ProcessInfoItem
                {
                    Pid = proc.Id,
                    ProcessName = name,
                    WindowTitle = SafeGetWindowTitle(proc),
                    MemoryMB = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1)
                };

                if (ruleLookup.TryGetValue(name, out var rule) && rule.Enabled)
                {
                    item.HasRule = true;
                    item.RulePriority = rule.TargetPriority;
                }

                try
                {
                    item.CurrentPriority = proc.PriorityClass;
                }
                catch
                {
                    item.AccessDenied = true;
                }

                list.Add(item);
            }
            catch
            {
                // Process exited
            }
            finally
            {
                proc.Dispose();
            }
        }

        return list
            .OrderByDescending(p => p.HasRule)
            .ThenBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string SafeGetWindowTitle(Process proc)
    {
        try
        {
            if (proc.MainWindowHandle == IntPtr.Zero) return string.Empty;
            return proc.MainWindowTitle ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool TrySetProcessPriorityByName(string processName, ProcessPriorityClass priority, out string? error)
    {
        error = null;
        string normalized = PriorityRule.NormalizeName(processName);
        bool anyAccessDenied = false;
        int changed = 0;

        foreach (var proc in Process.GetProcessesByName(normalized))
        {
            try
            {
                if (proc.PriorityClass != priority)
                {
                    proc.PriorityClass = priority;
                }
                changed++;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is UnauthorizedAccessException)
            {
                anyAccessDenied = true;
            }
            catch
            {
                // Ignored
            }
            finally
            {
                proc.Dispose();
            }
        }

        if (anyAccessDenied && changed == 0)
        {
            error = "Access denied. Try clicking 'Restart as Admin' for protected/elevated processes.";
            return false;
        }

        return true;
    }

    public static bool IsRunningAsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static void RestartAsAdmin()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return;

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            Verb = "runas"
        };

        try
        {
            Process.Start(startInfo);
            System.Windows.Application.Current.Shutdown();
        }
        catch
        {
            // User cancelled UAC prompt
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}

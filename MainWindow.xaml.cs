using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PriorityKeeper.Models;
using PriorityKeeper.Services;
using Forms = System.Windows.Forms;

namespace PriorityKeeper;

public partial class MainWindow : Window
{
    private readonly StorageService _storage = new();
    private readonly PriorityEngine _engine = new();
    private readonly GameProfileEngine _gameEngine = new();
    private readonly PerformanceDoctorService _doctor = new();
    private readonly NetworkDoctorService _netDoctor = new();
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly Forms.NotifyIcon _trayIcon;

    private AppSettings _settings = new();
    private List<PriorityRule> _rules = new();
    private List<GameProfile> _gameProfiles = new();
    private List<ProcessInfoItem> _allProcesses = new();
    private ObservableCollection<PriorityRule> _rulesView = new();
    private ObservableCollection<GameProfile> _gameProfilesView = new();
    private SystemHealthSnapshot? _latestSnapshot;
    private bool _isSamplingDoctor = false;
    private bool _isSamplingNet = false;
    private DisplayModeOption? _nativeDisplayMode;
    private List<DisplayModeOption> _supportedDisplayModes = new();
    private string _typeAheadBuffer = string.Empty;
    private DateTime _lastTypeAheadTime = DateTime.MinValue;
    private bool _isInitializing = true;
    private bool _isExplicitExit = false;

    private static readonly ProcessPriorityClass[] PriorityOptions =
    {
        ProcessPriorityClass.RealTime,
        ProcessPriorityClass.High,
        ProcessPriorityClass.AboveNormal,
        ProcessPriorityClass.Normal,
        ProcessPriorityClass.BelowNormal,
        ProcessPriorityClass.Idle
    };

    private static readonly int[] IntervalOptions = { 500, 1000, 1500, 3000, 5000 };

    public MainWindow(bool startMinimized)
    {
        InitializeComponent();

        _trayIcon = CreateTrayIcon();
        _uiRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _uiRefreshTimer.Tick += async (_, _) =>
        {
            if (IsVisible)
            {
                RefreshRulesGridStatus();
                await RefreshDoctorAsync();
                await RefreshNetworkDoctorAsync();
            }
            else if (_doctor.AutoOptimizeEnabled)
            {
                await RefreshDoctorAsync();
            }
        };

        LoadStateAndInitializeUi();

        _engine.IsPidOverriddenByGameMode = _gameEngine.IsPidThrottled;
        _engine.RulesAppliedOrUpdated += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _storage.SaveRules(_rules);
                RefreshRulesGridStatus();
            });
        };

        _gameEngine.StateChanged += () =>
        {
            Dispatcher.BeginInvoke(RefreshGameModeUi);
        };

        _engine.Start();
        _gameEngine.Start();
        _uiRefreshTimer.Start();
        Loaded += async (_, _) =>
        {
            await RefreshProcessesListAsync();
            await RefreshDoctorAsync();
            await RefreshNetworkDoctorAsync();
        };

        if (startMinimized)
        {
            Hide();
        }
    }

    public void BringToFront()
    {
        ShowAndActivate();
    }

    private void LoadStateAndInitializeUi()
    {
        _isInitializing = true;

        _settings = _storage.LoadSettings();
        _rules = _storage.LoadRules();
        _gameProfiles = _storage.LoadGameProfiles();

        // Sync startup checkbox with actual registry state if needed
        if (_settings.StartWithWindows != StartupService.IsStartupEnabled())
        {
            StartupService.SetStartup(_settings.StartWithWindows, _settings.StartMinimized);
        }

        ProcessPriorityCombo.ItemsSource = PriorityOptions;
        ProcessPriorityCombo.SelectedItem = ProcessPriorityClass.High;

        NewRulePriorityCombo.ItemsSource = PriorityOptions;
        NewRulePriorityCombo.SelectedItem = ProcessPriorityClass.High;

        NewGamePriorityCombo.ItemsSource = new[] { ProcessPriorityClass.High, ProcessPriorityClass.AboveNormal, ProcessPriorityClass.RealTime };
        NewGamePriorityCombo.SelectedItem = ProcessPriorityClass.High;

        GpThrottleTargetCombo.ItemsSource = new[] { ProcessPriorityClass.BelowNormal, ProcessPriorityClass.Idle };
        GpThrottleTargetCombo.SelectedItem = ProcessPriorityClass.BelowNormal;

        IntervalCombo.ItemsSource = IntervalOptions.Select(ms => $"{ms} ms").ToList();
        int intervalIdx = Array.IndexOf(IntervalOptions, _settings.PollingIntervalMs);
        IntervalCombo.SelectedIndex = intervalIdx >= 0 ? intervalIdx : 2;

        AutoEnforceCheckBox.IsChecked = _settings.AutoEnforceEnabled;
        AutoOptimizeCheck.IsChecked = _settings.AutoOptimizeWhileGaming;
        _doctor.AutoOptimizeEnabled = _settings.AutoOptimizeWhileGaming;
        StartWithWindowsCheck.IsChecked = _settings.StartWithWindows;
        StartMinimizedCheck.IsChecked = _settings.StartMinimized;
        MinimizeOnCloseCheck.IsChecked = _settings.MinimizeToTrayOnClose;

        bool isAdmin = PriorityEngine.IsRunningAsAdmin();
        if (isAdmin)
        {
            AdminBadgeText.Text = "Administrator";
            AdminBadgeText.Foreground = System.Windows.Media.Brushes.LightGreen;
            RestartAdminButton.Visibility = Visibility.Collapsed;
        }

        _rulesView = new ObservableCollection<PriorityRule>(_rules);
        RulesGrid.ItemsSource = _rulesView;

        _gameProfilesView = new ObservableCollection<GameProfile>(_gameProfiles);
        GameProfilesGrid.ItemsSource = _gameProfilesView;
        GameProfilesGrid.CurrentCellChanged += (_, _) =>
        {
            if (!_isInitializing)
            {
                _storage.SaveGameProfiles(_gameProfiles);
                _gameEngine.Configure(_gameProfiles);
        InitializeGamingDisplayUi();
            }
        };
        _gameEngine.Configure(_gameProfiles);
        InitializeGamingDisplayUi();

        // Save when Enabled checkbox is toggled in RulesGrid
        RulesGrid.CurrentCellChanged += (_, _) =>
        {
            if (!_isInitializing)
            {
                _storage.SaveRules(_rules);
                SyncEngineConfig();
            }
        };

        SyncEngineConfig();

        _isInitializing = false;
    }

    private void SyncEngineConfig()
    {
        _engine.Configure(_rules, _settings.AutoEnforceEnabled, _settings.PollingIntervalMs);
    }

    private async Task RefreshProcessesListAsync()
    {
        var selectedPid = (ProcessesGrid.SelectedItem as ProcessInfoItem)?.Pid;
        var snapshot = await Task.Run(() => _engine.GetRunningProcessesSnapshot());
        _allProcesses = snapshot;
        ApplyProcessFilter();

        if (selectedPid.HasValue)
        {
            var match = (ProcessesGrid.ItemsSource as IEnumerable<ProcessInfoItem>)?.FirstOrDefault(p => p.Pid == selectedPid.Value);
            if (match != null)
            {
                ProcessesGrid.SelectedItem = match;
            }
        }
    }

    private void RefreshProcessesList()
    {
        _ = RefreshProcessesListAsync();
    }

    private void ApplyProcessFilter()
    {
        string query = ProcessSearchBox.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(ProcessSearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (string.IsNullOrEmpty(query))
        {
            ProcessesGrid.ItemsSource = _allProcesses;
        }
        else
        {
            ProcessesGrid.ItemsSource = _allProcesses
                .Where(p => p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                         || p.WindowTitle.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    private void RefreshRulesGridStatus()
    {
        RulesGrid.Items.Refresh();
    }

    private async Task RefreshDoctorAsync()
    {
        if (_isSamplingDoctor) return;
        _isSamplingDoctor = true;

        try
        {
            var snapshot = await Task.Run(() => _doctor.SampleAndDiagnose());
            _latestSnapshot = snapshot;

            if (!IsVisible) return;

            DoctorCpuText.Text = $"{snapshot.TotalCpuPercent}%";
            DoctorCpuText.Foreground = snapshot.TotalCpuPercent >= 85
                ? (System.Windows.Media.Brush)FindResource("DangerBrush")
                : snapshot.TotalCpuPercent >= 65
                    ? (System.Windows.Media.Brush)FindResource("WarningBrush")
                    : (System.Windows.Media.Brush)FindResource("SuccessBrush");

            DoctorRamText.Text = $"{snapshot.RamUsedPercent}%";
            DoctorRamSubText.Text = $"{snapshot.RamAvailableGB} GB free of {snapshot.RamTotalGB} GB";
            DoctorRamText.Foreground = snapshot.RamUsedPercent >= 85
                ? (System.Windows.Media.Brush)FindResource("WarningBrush")
                : (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");

            DoctorPowerPlanText.Text = snapshot.PowerPlanName;
            DoctorPowerPlanText.Foreground = snapshot.IsHighPerformancePlan
                ? (System.Windows.Media.Brush)FindResource("SuccessBrush")
                : (System.Windows.Media.Brush)FindResource("WarningBrush");

            IssuesListControl.ItemsSource = snapshot.Issues;
            TopHogsGrid.ItemsSource = snapshot.TopProcesses;
            SpikeHistoryGrid.ItemsSource = _doctor.SpikeHistory.ToList();
        }
        finally
        {
            _isSamplingDoctor = false;
        }
    }

    private void AutoOptimizeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = AutoOptimizeCheck.IsChecked == true;
        _doctor.AutoOptimizeEnabled = enabled;
        _settings.AutoOptimizeWhileGaming = enabled;
        _storage.SaveSettings(_settings);
        SetStatus(enabled
            ? "Auto-Optimize While Gaming enabled (monitoring spikes in background)."
            : "Auto-Optimize While Gaming disabled.");
    }

    private async void FixAllFpsIssues_Click(object sender, RoutedEventArgs e)
    {
        var snapshot = _latestSnapshot ?? await Task.Run(() => _doctor.SampleAndDiagnose());
        var actions = await Task.Run(() => _doctor.ApplySmartFixes(snapshot, includePowerPlan: true, trimMemory: true));

        await RefreshDoctorAsync();

        if (actions.Count == 0)
        {
            SetStatus("No active issues needed fixing — system is already optimized.");
        }
        else
        {
            SetStatus("Fixed: " + string.Join(" | ", actions));
        }
    }

    private async Task RefreshNetworkDoctorAsync()
    {
        if (_isSamplingNet) return;
        _isSamplingNet = true;

        try
        {
            var snap = await _netDoctor.SampleAsync();
            if (!IsVisible) return;

            NetPingText.Text = snap.CurrentPingMs >= 0 ? $"{snap.CurrentPingMs} ms" : "Timeout";
            NetPingText.Foreground = snap.CurrentPingMs < 0 || snap.CurrentPingMs >= 100
                ? (System.Windows.Media.Brush)FindResource("DangerBrush")
                : snap.CurrentPingMs >= 65
                    ? (System.Windows.Media.Brush)FindResource("WarningBrush")
                    : (System.Windows.Media.Brush)FindResource("SuccessBrush");

            NetJitterText.Text = $"Avg: {snap.AveragePingMs} ms | Jitter: {snap.JitterMs} ms";

            NetLossText.Text = $"{snap.PacketLossPercent}%";
            NetLossText.Foreground = snap.PacketLossPercent > 0
                ? (System.Windows.Media.Brush)FindResource("DangerBrush")
                : (System.Windows.Media.Brush)FindResource("SuccessBrush");

            NetSpeedText.Text = $"↓ {snap.DownloadMbps} / ↑ {snap.UploadMbps} Mbps";
            NetConnTypeText.Text = snap.ConnectionType;
            NetConnTypeText.Foreground = snap.IsWifi
                ? (System.Windows.Media.Brush)FindResource("WarningBrush")
                : (System.Windows.Media.Brush)FindResource("SuccessBrush");

            NetIssuesListControl.ItemsSource = snap.Issues;
            NetAppsGrid.ItemsSource = snap.ActiveNetworkApps;
            NetSpikeHistoryGrid.ItemsSource = _netDoctor.SpikeHistory.ToList();
        }
        finally
        {
            _isSamplingNet = false;
        }
    }

    private void PingTargetBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing) return;
        _netDoctor.TargetHost = PingTargetBox.Text.Trim();
    }

    private async void FixNetwork_Click(object sender, RoutedEventArgs e)
    {
        bool setDns = SetCloudflareDnsCheck.IsChecked == true;
        var results = await Task.Run(() => _netDoctor.ApplyNetworkFixes(setDns));
        await RefreshNetworkDoctorAsync();
        SetStatus(results.Count > 0 ? string.Join(" | ", results) : "Network optimization completed.");
    }

    private void UpsertRule(string rawProcessName, ProcessPriorityClass priority)
    {
        string normalized = PriorityRule.NormalizeName(rawProcessName);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            SetStatus("Please enter a valid process name.", isError: true);
            return;
        }

        var existing = _rules.FirstOrDefault(r =>
            r.ProcessName.Equals(normalized, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.TargetPriority = priority;
            existing.Enabled = true;
        }
        else
        {
            var newRule = new PriorityRule
            {
                ProcessName = normalized,
                TargetPriority = priority,
                Enabled = true
            };
            _rules.Add(newRule);
            _rulesView.Add(newRule);
        }

        _storage.SaveRules(_rules);
        SyncEngineConfig();

        bool ok = PriorityEngine.TrySetProcessPriorityByName(normalized, priority, out string? error);
        _engine.EnforceRulesNow();
        RefreshProcessesList();
        RefreshRulesGridStatus();

        if (!ok && error != null)
        {
            SetStatus($"Rule saved for {normalized}.exe, but: {error}", isError: true);
        }
        else
        {
            SetStatus($"Saved & applied: {normalized}.exe -> {priority}");
        }
    }

    private void SetStatus(string message, bool isError = false)
    {
        StatusText.Text = message;
        StatusText.Foreground = isError
            ? (System.Windows.Media.Brush)FindResource("WarningBrush")
            : (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
    }

    private void Grid_PreviewTextInput(object sender, System.Windows.Input.TextCompositionEventArgs e)
    {
        if (sender is not System.Windows.Controls.DataGrid grid || string.IsNullOrEmpty(e.Text)) return;
        char ch = e.Text[0];
        if (!char.IsLetterOrDigit(ch)) return;

        var items = grid.Items.Cast<object>().ToList();
        if (items.Count == 0) return;

        var now = DateTime.UtcNow;
        bool isRepeatSingleChar = (now - _lastTypeAheadTime).TotalMilliseconds <= 700
                                  && _typeAheadBuffer.Length == 1
                                  && char.ToLowerInvariant(_typeAheadBuffer[0]) == char.ToLowerInvariant(ch);

        if ((now - _lastTypeAheadTime).TotalMilliseconds > 700)
        {
            _typeAheadBuffer = ch.ToString();
        }
        else if (!isRepeatSingleChar)
        {
            _typeAheadBuffer += ch;
        }
        _lastTypeAheadTime = now;

        int startIndex = 0;
        if (isRepeatSingleChar && grid.SelectedIndex >= 0)
        {
            startIndex = (grid.SelectedIndex + 1) % items.Count;
        }

        string prefix = _typeAheadBuffer;
        object? match = null;

        for (int offset = 0; offset < items.Count; offset++)
        {
            int idx = (startIndex + offset) % items.Count;
            string name = items[idx] switch
            {
                ProcessInfoItem p => p.ProcessName,
                PriorityRule r => r.ProcessName,
                ProcessResourceUsage u => u.ProcessName,
                NetworkProcessInfo n => n.ProcessName,
                _ => string.Empty
            };

            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                match = items[idx];
                break;
            }
        }

        if (match != null)
        {
            grid.SelectedItem = match;
            grid.ScrollIntoView(match);
            e.Handled = true;
        }
    }

    private void ProcessSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyProcessFilter();
    }

    private void NewRuleProcessBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        NewRulePlaceholder.Visibility = string.IsNullOrEmpty(NewRuleProcessBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void RefreshProcesses_Click(object sender, RoutedEventArgs e)
    {
        RefreshProcessesList();
        SetStatus($"Refreshed {_allProcesses.Count} running processes.");
    }

    private void ProcessesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProcessesGrid.SelectedItem is ProcessInfoItem item)
        {
            SelectedProcessLabel.Text = item.DisplayName;
            if (item.RulePriority.HasValue)
            {
                ProcessPriorityCombo.SelectedItem = item.RulePriority.Value;
            }
            else if (item.CurrentPriority.HasValue)
            {
                ProcessPriorityCombo.SelectedItem = item.CurrentPriority.Value;
            }
        }
        else
        {
            SelectedProcessLabel.Text = "None";
        }
    }

    private void ApplyAndSaveFromProcess_Click(object sender, RoutedEventArgs e)
    {
        if (ProcessesGrid.SelectedItem is not ProcessInfoItem item)
        {
            SetStatus("Select a process from the list first.", isError: true);
            return;
        }

        if (ProcessPriorityCombo.SelectedItem is not ProcessPriorityClass priority) return;
        UpsertRule(item.ProcessName, priority);
    }

    private void ContextMenuSetPriority_Click(object sender, RoutedEventArgs e)
    {
        if (ProcessesGrid.SelectedItem is not ProcessInfoItem item) return;
        if (sender is System.Windows.Controls.MenuItem mi && mi.Tag is string tag && Enum.TryParse<ProcessPriorityClass>(tag, out var priority))
        {
            UpsertRule(item.ProcessName, priority);
        }
    }

    private void ContextMenuAddGameProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ProcessesGrid.SelectedItem is not ProcessInfoItem item) return;
        NewGameProcessBox.Text = item.DisplayName;
        AddGameProfile_Click(sender, e);
    }

    private void BrowseExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Executable Files (*.exe)|*.exe|All Files (*.*)|*.*",
            Title = "Select Application Executable"
        };

        if (dlg.ShowDialog() == true)
        {
            NewRuleProcessBox.Text = Path.GetFileName(dlg.FileName);
        }
    }

    private void AddOrUpdateRule_Click(object sender, RoutedEventArgs e)
    {
        if (NewRulePriorityCombo.SelectedItem is not ProcessPriorityClass priority) return;
        UpsertRule(NewRuleProcessBox.Text, priority);
        NewRuleProcessBox.Clear();
    }

    private void RefreshGameModeUi()
    {
        if (!IsVisible) return;

        var throttled = _gameEngine.GetThrottledSnapshot();
        ThrottledAppsGrid.ItemsSource = throttled;
        GameProfilesGrid.Items.Refresh();

        if (_gameEngine.IsGameModeActive)
        {
            GameModeStatusTitle.Text = $"GAME MODE ACTIVE — {_gameEngine.ActiveGameName}";
            GameModeStatusTitle.Foreground = (System.Windows.Media.Brush)FindResource("SuccessBrush");
            GameModeStatusSub.Text = $"Boosting CPU, RAM, Power Plan & Network QoS (DSCP 46) for {_gameEngine.ActiveGameName} | Throttling {throttled.Count} background app(s). Everything restores on exit.";
        }
        else
        {
            GameModeStatusTitle.Text = "Game Mode: INACTIVE (Waiting for a game)";
            GameModeStatusTitle.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
            GameModeStatusSub.Text = "Add a game below. When it launches, PriorityKeeper will boost it and throttle background apps automatically, then restore everything when you exit.";
        }
    }

    private void NewGameProcessBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        NewGamePlaceholder.Visibility = string.IsNullOrEmpty(NewGameProcessBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void PickRunningGame_Click(object sender, RoutedEventArgs e)
    {
        var snapshot = await Task.Run(() => _engine.GetRunningProcessesSnapshot());
        var distinct = snapshot
            .GroupBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.MemoryMB).First())
            .OrderByDescending(p => !string.IsNullOrWhiteSpace(p.WindowTitle))
            .ThenByDescending(p => p.MemoryMB)
            .ToList();

        var picker = new Window
        {
            Title = "Pick Running Game / Process",
            Width = 520,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (System.Windows.Media.Brush)FindResource("BgPrimaryBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var searchBox = new System.Windows.Controls.TextBox
        {
            Style = (Style)FindResource("DarkTextBox"),
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(searchBox, 0);

        var listBox = new System.Windows.Controls.ListBox
        {
            Background = (System.Windows.Media.Brush)FindResource("BgSecondaryBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            FontSize = 13
        };
        Grid.SetRow(listBox, 1);

        void BindList(string filter)
        {
            var filtered = string.IsNullOrWhiteSpace(filter)
                ? distinct
                : distinct.Where(p => p.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                   || p.WindowTitle.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

            listBox.ItemsSource = filtered.Select(p => new
            {
                Item = p,
                Label = string.IsNullOrWhiteSpace(p.WindowTitle)
                    ? $"{p.DisplayName}  ({p.MemoryMB:0} MB)"
                    : $"{p.DisplayName}  —  {p.WindowTitle}  ({p.MemoryMB:0} MB)"
            }).ToList();
            listBox.DisplayMemberPath = "Label";
        }

        BindList(string.Empty);
        searchBox.TextChanged += (_, _) => BindList(searchBox.Text.Trim());

        var selectBtn = new System.Windows.Controls.Button
        {
            Content = "Select Process",
            Style = (Style)FindResource("PrimaryButton"),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        Grid.SetRow(selectBtn, 2);

        void ConfirmSelection()
        {
            if (listBox.SelectedItem == null) return;
            var prop = listBox.SelectedItem.GetType().GetProperty("Item");
            if (prop?.GetValue(listBox.SelectedItem) is ProcessInfoItem chosen)
            {
                NewGameProcessBox.Text = chosen.DisplayName;
                picker.DialogResult = true;
                picker.Close();
            }
        }

        selectBtn.Click += (_, _) => ConfirmSelection();
        listBox.MouseDoubleClick += (_, _) => ConfirmSelection();

        root.Children.Add(searchBox);
        root.Children.Add(listBox);
        root.Children.Add(selectBtn);
        picker.Content = root;
        searchBox.Focus();
        picker.ShowDialog();
    }

    private void BrowseGameExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Executable Files (*.exe)|*.exe|All Files (*.*)|*.*",
            Title = "Select Game Executable"
        };

        if (dlg.ShowDialog() == true)
        {
            NewGameProcessBox.Text = Path.GetFileName(dlg.FileName);
        }
    }

    private void AddGameProfile_Click(object sender, RoutedEventArgs e)
    {
        string normalized = PriorityRule.NormalizeName(NewGameProcessBox.Text);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            SetStatus("Please enter a valid game process name.", isError: true);
            return;
        }

        var gamePrio = NewGamePriorityCombo.SelectedItem is ProcessPriorityClass gp ? gp : ProcessPriorityClass.High;
        var bgPrio = GpThrottleTargetCombo.SelectedItem is ProcessPriorityClass bp ? bp : ProcessPriorityClass.BelowNormal;

        var existing = _gameProfiles.FirstOrDefault(p =>
            p.GameProcessName.Equals(normalized, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.GamePriority = gamePrio;
            existing.BackgroundThrottlePriority = bgPrio;
            existing.ThrottleBrowsers = GpThrottleBrowsersCheck.IsChecked == true;
            existing.ThrottleUpdatersAndLaunchers = GpThrottleUpdatersCheck.IsChecked == true;
            existing.ThrottleHeavyCpuApps = GpThrottleHeavyCheck.IsChecked == true;
            existing.Enabled = true;
        }
        else
        {
            var profile = new GameProfile
            {
                GameProcessName = normalized,
                GamePriority = gamePrio,
                BackgroundThrottlePriority = bgPrio,
                ThrottleBrowsers = GpThrottleBrowsersCheck.IsChecked == true,
                ThrottleUpdatersAndLaunchers = GpThrottleUpdatersCheck.IsChecked == true,
                ThrottleHeavyCpuApps = GpThrottleHeavyCheck.IsChecked == true,
                Enabled = true
            };
            _gameProfiles.Add(profile);
            _gameProfilesView.Add(profile);
        }

        _storage.SaveGameProfiles(_gameProfiles);
        _gameEngine.Configure(_gameProfiles);
        InitializeGamingDisplayUi();
        Task.Run(() => _gameEngine.Tick());
        NewGameProcessBox.Clear();
        RefreshGameModeUi();
        SetStatus($"Game Profile saved for {normalized}.exe.");
    }

    private void DeleteGameProfile_Click(object sender, RoutedEventArgs e)
    {
        if (GameProfilesGrid.SelectedItem is not GameProfile profile)
        {
            SetStatus("Select a game profile to delete.", isError: true);
            return;
        }

        _gameProfiles.Remove(profile);
        _gameProfilesView.Remove(profile);
        _storage.SaveGameProfiles(_gameProfiles);
        _gameEngine.Configure(_gameProfiles);
        InitializeGamingDisplayUi();
        Task.Run(() => _gameEngine.Tick());
        RefreshGameModeUi();
        SetStatus($"Deleted Game Profile for {profile.DisplayName}.");
    }

    private void RestoreGameModeNow_Click(object sender, RoutedEventArgs e)
    {
        _gameEngine.RestoreAllIfNeeded();
        RefreshGameModeUi();
        SetStatus("Restored all throttled background apps to their original priorities.");
    }

    private void InitializeGamingDisplayUi()
    {
        _nativeDisplayMode = DisplayAndGamingService.GetCurrentDisplayMode();
        CurrentResText.Text = $"Current: {_nativeDisplayMode.Width} x {_nativeDisplayMode.Height} @ {_nativeDisplayMode.RefreshRate} Hz";

        _supportedDisplayModes = DisplayAndGamingService.GetSupportedDisplayModes();
        ResolutionPresetCombo.ItemsSource = _supportedDisplayModes;
        ResolutionPresetCombo.DisplayMemberPath = "Label";

        var savedMatch = _supportedDisplayModes.FirstOrDefault(m =>
            m.Width == _settings.StretchedWidth && m.Height == _settings.StretchedHeight);
        if (savedMatch != null)
        {
            ResolutionPresetCombo.SelectedItem = savedMatch;
        }
        else if (_supportedDisplayModes.Count > 0)
        {
            ResolutionPresetCombo.SelectedIndex = 0;
        }

        CustomResWidthBox.Text = _settings.StretchedWidth.ToString();
        CustomResHeightBox.Text = _settings.StretchedHeight.ToString();
        AutoStretchedCheck.IsChecked = _settings.AutoStretchedInGameMode;
        HighTimerResCheck.IsChecked = _settings.EnableHighTimerResolution;

        SyncGameDisplayToEngine();
    }

    private void SyncGameDisplayToEngine()
    {
        _gameEngine.AutoStretchedEnabled = _settings.AutoStretchedInGameMode;
        _gameEngine.StretchedWidth = _settings.StretchedWidth;
        _gameEngine.StretchedHeight = _settings.StretchedHeight;
        _gameEngine.StretchedRefreshRate = _settings.StretchedRefreshRate;
        _gameEngine.HighTimerResolutionEnabled = _settings.EnableHighTimerResolution;
    }

    private void ResolutionPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || ResolutionPresetCombo.SelectedItem is not DisplayModeOption opt) return;
        CustomResWidthBox.Text = opt.Width.ToString();
        CustomResHeightBox.Text = opt.Height.ToString();
        _settings.StretchedWidth = opt.Width;
        _settings.StretchedHeight = opt.Height;
        _settings.StretchedRefreshRate = opt.RefreshRate;
        _storage.SaveSettings(_settings);
        SyncGameDisplayToEngine();
    }

    private void GamingDisplaySettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (int.TryParse(CustomResWidthBox.Text, out int w) && w >= 800) _settings.StretchedWidth = w;
        if (int.TryParse(CustomResHeightBox.Text, out int h) && h >= 600) _settings.StretchedHeight = h;

        _settings.AutoStretchedInGameMode = AutoStretchedCheck.IsChecked == true;
        _settings.EnableHighTimerResolution = HighTimerResCheck.IsChecked == true;
        _storage.SaveSettings(_settings);
        SyncGameDisplayToEngine();
        SetStatus("Gaming & Stretched settings saved.");
    }

    private void ApplyStretchedNow_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(CustomResWidthBox.Text, out int w) || !int.TryParse(CustomResHeightBox.Text, out int h) || w < 800 || h < 600)
        {
            SetStatus("Enter valid width (>= 800) and height (>= 600).", isError: true);
            return;
        }

        _settings.StretchedWidth = w;
        _settings.StretchedHeight = h;
        _storage.SaveSettings(_settings);
        SyncGameDisplayToEngine();

        int hz = _settings.StretchedRefreshRate > 0 ? _settings.StretchedRefreshRate : (_nativeDisplayMode?.RefreshRate ?? 0);
        bool ok = DisplayAndGamingService.SetDisplayResolution(w, h, hz, out string msg);
        var current = DisplayAndGamingService.GetCurrentDisplayMode();
        CurrentResText.Text = $"Current: {current.Width} x {current.Height} @ {current.RefreshRate} Hz";
        SetStatus(msg, isError: !ok);
    }

    private void RestoreOriginalRes_Click(object sender, RoutedEventArgs e)
    {
        if (_nativeDisplayMode == null) return;
        bool ok = DisplayAndGamingService.SetDisplayResolution(
            _nativeDisplayMode.Width, _nativeDisplayMode.Height, _nativeDisplayMode.RefreshRate, out string msg);
        var current = DisplayAndGamingService.GetCurrentDisplayMode();
        CurrentResText.Text = $"Current: {current.Width} x {current.Height} @ {current.RefreshRate} Hz";
        SetStatus(msg, isError: !ok);
    }

    private async void ApplyGamingTweaks_Click(object sender, RoutedEventArgs e)
    {
        bool mouse = TweakMouseAccelCheck.IsChecked == true;
        bool dvr = TweakGameDvrCheck.IsChecked == true;
        bool sched = TweakSystemSchedCheck.IsChecked == true;

        var results = await Task.Run(() => DisplayAndGamingService.ApplyAllGamingTweaks(mouse, dvr, sched));
        SetStatus(results.Count > 0 ? string.Join(" | ", results) : "No tweaks selected.");
    }

    private void ApplyAllRulesNow_Click(object sender, RoutedEventArgs e)
    {
        _engine.EnforceRulesNow();
        RefreshProcessesList();
        RefreshRulesGridStatus();
        SetStatus("Enforced all enabled priority rules.");
    }

    private void DeleteSelectedRule_Click(object sender, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not PriorityRule rule)
        {
            SetStatus("Select a rule to delete.", isError: true);
            return;
        }

        _rules.Remove(rule);
        _rulesView.Remove(rule);
        _storage.SaveRules(_rules);
        SyncEngineConfig();
        RefreshProcessesList();
        SetStatus($"Deleted rule for {rule.DisplayName}.");
    }

    private void AutoEnforceCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.AutoEnforceEnabled = AutoEnforceCheckBox.IsChecked == true;
        _storage.SaveSettings(_settings);
        SyncEngineConfig();
        SetStatus(_settings.AutoEnforceEnabled ? "Auto-enforce enabled." : "Auto-enforce paused.");
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        _settings.StartMinimized = StartMinimizedCheck.IsChecked == true;
        _settings.MinimizeToTrayOnClose = MinimizeOnCloseCheck.IsChecked == true;

        _storage.SaveSettings(_settings);
        StartupService.SetStartup(_settings.StartWithWindows, _settings.StartMinimized);
        SetStatus("Settings saved.");
    }

    private void IntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || IntervalCombo.SelectedIndex < 0) return;
        _settings.PollingIntervalMs = IntervalOptions[IntervalCombo.SelectedIndex];
        _storage.SaveSettings(_settings);
        SyncEngineConfig();
        SetStatus($"Check interval set to {_settings.PollingIntervalMs} ms.");
    }

    private void RestartAdminButton_Click(object sender, RoutedEventArgs e)
    {
        _isExplicitExit = true;
        PriorityEngine.RestartAsAdmin();
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExplicitExit && _settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(1500, "PriorityKeeper", "Still running in the background to keep your priorities.", Forms.ToolTipIcon.Info);
            return;
        }

        _uiRefreshTimer.Stop();
        _engine.Dispose();
        _gameEngine.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        base.OnClosing(e);
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open PriorityKeeper", null, (_, _) => ShowAndActivate());
        menu.Items.Add("Enforce Rules Now", null, (_, _) =>
        {
            _engine.EnforceRulesNow();
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());

        var icon = new Forms.NotifyIcon
        {
            Text = "PriorityKeeper — Process Priority Manager",
            Icon = GenerateAppIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };

        icon.DoubleClick += (_, _) => ShowAndActivate();
        return icon;
    }

    private void ShowAndActivate()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        RefreshProcessesList();
        RefreshRulesGridStatus();
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private static System.Drawing.Icon GenerateAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using var bgBrush = new SolidBrush(Color.FromArgb(37, 99, 235));
        g.FillEllipse(bgBrush, 1, 1, 30, 30);

        using var pen = new Pen(Color.White, 3f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        // Upward chevron / priority arrow
        g.DrawLine(pen, 9, 19, 16, 11);
        g.DrawLine(pen, 16, 11, 23, 19);
        g.DrawLine(pen, 16, 11, 16, 24);

        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}

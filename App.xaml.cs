using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace PriorityKeeper;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _eventCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        const string mutexName = "Local\\PriorityKeeper_SingleInstance_v2";
        const string eventName = "Local\\PriorityKeeper_ShowWindow_v2";

        _singleInstanceMutex = new Mutex(true, mutexName, out bool createdNew);
        _ownsMutex = createdNew;

        if (!createdNew)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(eventName);
                existingEvent.Set();
            }
            catch
            {
                System.Windows.MessageBox.Show(
                    "PriorityKeeper is already running in the system tray.",
                    "PriorityKeeper",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);

        base.OnStartup(e);

        bool startMinimized = Array.Exists(e.Args, arg =>
            arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        var mainWindow = new MainWindow(startMinimized);
        MainWindow = mainWindow;
        if (!startMinimized)
        {
            mainWindow.Show();
        }

        _eventCts = new CancellationTokenSource();
        Task.Run(() => ListenForShowSignal(mainWindow, _eventCts.Token));
    }

    private void ListenForShowSignal(MainWindow window, CancellationToken token)
    {
        while (!token.IsCancellationRequested && _showWindowEvent != null)
        {
            if (_showWindowEvent.WaitOne(500))
            {
                Dispatcher.BeginInvoke(() => window.BringToFront());
            }
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError(e.Exception);
        System.Windows.MessageBox.Show(
            $"An error occurred:\n{e.Exception.Message}\n\nDetails saved to error.log",
            "PriorityKeeper Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogError(ex);
        }
    }

    private static void LogError(Exception ex)
    {
        try
        {
            string logPath = Path.Combine(AppContext.BaseDirectory, "error.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch
        {
            // Ignore logging failure
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _eventCts?.Cancel();
        _eventCts?.Dispose();
        _showWindowEvent?.Dispose();
        if (_ownsMutex)
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}

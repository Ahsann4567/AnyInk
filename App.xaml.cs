using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AhsAnnotate.Services;

namespace AhsAnnotate;

public partial class App : Application
{
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        // GPU rendering, explicitly: Default lets WPF use hardware
        // acceleration whenever the machine offers it (never forced
        // SoftwareOnly). Must be set before any window is created.
        // The tier is logged so a lag report can be checked against
        // whether the GPU was actually in use (About shows it too).
        try
        {
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            ErrorLog.AppendInfo(
                $"{GraphicsInfo.Label}; ProcessRenderMode=Default",
                "Startup");
            RenderCapability.TierChanged += (_, _) =>
                ErrorLog.AppendInfo(GraphicsInfo.Label, "TierChanged");
        }
        catch { /* diagnostics must never block startup */ }

        WindowsTouchGestures.RestoreStaleJournal();
        base.OnStartup(e);

        // Last-resort safety: on any unhandled exception, try to autosave
        // annotations + session journal before showing the error, so work
        // is not lost even if the app then has to close.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            ErrorLog.Append(args.ExceptionObject as Exception, "AppDomain.UnhandledException");
            EmergencySave();
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            ErrorLog.Append(args.Exception, "UnobservedTaskException");
            EmergencySave();
            args.SetObserved();
        };

        try
        {
            _window = new MainWindow(e?.Args is { Length: > 0 } ? e.Args[0] : null);
            MainWindow = _window;
            _window.Show();
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "OnStartup");
            try
            {
                MessageBox.Show(
                    "AnyInk could not start.\n\n" + ex.Message +
                    "\n\nDetails saved to error.log (%AppData%\\AnyInk\\error.log).",
                    "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { /* nothing more we can do */ }
            Shutdown();
        }
    }

    private void EmergencySave()
    {
        try { _window?.EmergencySave(); }
        catch { /* nothing more we can do */ }
    }

    // Error-dialog dedupe: a failing layout/render pass can rethrow the
    // same exception on every dispatcher pump, and a modal dialog per
    // throw stacks into a storm of windows. Log every occurrence, but
    // show the dialog at most once per identical error per minute, and
    // never while one is already open.
    private bool _errorDialogOpen;
    private string? _lastErrorKey;
    private DateTime _lastErrorDialogUtc = DateTime.MinValue;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ErrorLog.Append(e.Exception, "DispatcherUnhandledException");
        EmergencySave();
        e.Handled = true; // keep running; autosave/session are already safe

        string key = (e.Exception?.GetType().FullName ?? "?") + "|" +
                     (e.Exception?.Message ?? "");
        var now = DateTime.UtcNow;
        if (_errorDialogOpen) return;
        if (key == _lastErrorKey && now - _lastErrorDialogUtc < TimeSpan.FromSeconds(60))
            return; // identical repeat: already logged above, stay silent

        _errorDialogOpen = true;
        _lastErrorKey = key;
        _lastErrorDialogUtc = now;
        try
        {
            MessageBox.Show(
                "Something went wrong, but your annotations were autosaved.\n\n" +
                "কিছু একটা সমস্যা হয়েছে, তবে annotation autosave হয়ে গেছে।\n\n" +
                (e.Exception?.Message ?? "Unknown error") +
                "\n\nDetails saved to error.log (%AppData%\\AnyInk\\error.log).",
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { /* even the error dialog must not take the app down */ }
        finally
        {
            _errorDialogOpen = false;
            _lastErrorDialogUtc = DateTime.UtcNow;
        }
    }
}

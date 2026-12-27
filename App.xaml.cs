using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AhsAnnotate.Services;
using AhsAnnotate.Foundation;

namespace AhsAnnotate;

public partial class App : Application
{
    // Foundation services (item 3), resolved once after the
    // composition root runs in OnStartup.
    private static IDiagnosticsService? _diag;
    private static IDiagnosticsService Diag =>
        _diag ??= AnyInkServices.Resolve<IDiagnosticsService>();
    private static IGraphicsService? _graphics;
    private static IGraphicsService Graphics =>
        _graphics ??= AnyInkServices.Resolve<IGraphicsService>();
    private static IBackendWorkerService? _backend;
    private static IBackendWorkerService Backend =>
        _backend ??=
            AnyInkServices.Resolve<IBackendWorkerService>();
    private static IGestureBlockService? _gesture;
    private static IGestureBlockService Gesture =>
        _gesture ??=
            AnyInkServices.Resolve<IGestureBlockService>();

    private MainWindow? _window;
    private Mutex? _singleInstanceMutex;
    private const string SingleInstancePipe = "AnyInk.SingleInstance.v1";

    internal static double StartupElapsedMs =>
        Models.AppStartupClock.ElapsedMs;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Foundation composition root (item 3): register every
        // service as a lazy factory before any window exists.
        // Constructs nothing, no I/O, loads no lazy module
        // (PPTX/SubjectShapes/ScreenUi stay lazy). The gesture
        // service registers here because its implementation is
        // in WindowsInput, which Platform cannot reference.
        FoundationComposition.RegisterAll();
        FoundationWindowsInputDefaults.Register(
            AnyInkServices.Current);
        if (UpdateService.TryRunApplyUpdateHelper(e.Args))
        { Shutdown(); return; }

        // Backend worker process (phase-1 process split): same exe,
        // no window, heavy save/export jobs over a named pipe.
        if (BackendWorker.TryParseWorkerArgs(e.Args, out string pipeName))
        {
            try { BackendWorker.RunWorker(pipeName); }
            catch (Exception ex) { Diag.AppendError(ex, "BackendWorker.Run"); }
            Shutdown();
            return;
        }

        // GPU rendering, explicitly: Default lets WPF use hardware
        // acceleration whenever the machine offers it (never forced
        // SoftwareOnly). Must be set before any window is created.
        // The tier is logged so a lag report can be checked against
        // whether the GPU was actually in use (About shows it too).
        try
        {
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            Diag.Start(Graphics.Describe());
            Diag.AppendInfo(
                $"{Graphics.Label}; {Graphics.Describe()}; " +
                "ProcessRenderMode=Default",
                "Startup");
            // Weak PC only: managed-heap cap (see GraphicsInfo).
            Graphics.ApplyGcSafetyLimit();
            RenderCapability.TierChanged += (_, _) =>
                Diag.AppendInfo(Graphics.Label, "TierChanged");
        }
        catch { /* diagnostics must never block startup */ }

        // Single instance: a second double-click must not start a
        // rival process racing autosave/session files. It forwards
        // its file argument to the running copy and exits.
        _singleInstanceMutex = new Mutex(true,
            @"Local\AnyInk.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            ForwardToRunningInstance(e.Args);
            Shutdown();
            return;
        }
        Gesture.RestoreStaleJournal();
        base.OnStartup(e);

        // Last-resort safety: on any unhandled exception, try to autosave
        // annotations + session journal before showing the error, so work
        // is not lost even if the app then has to close.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            // Process is going down (IsTerminating) or a background
            // thread faulted: log + best-effort save only. No dialog,
            // no Shutdown call from a dying/foreign thread.
            Diag.AppendError(args.ExceptionObject as Exception, "AppDomain.UnhandledException");
            EmergencySave();
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Diag.AppendError(args.Exception, "UnobservedTaskException");
            args.SetObserved();
            // A faulted background task is normally survivable; only
            // a fatal fault closes the app, via the UI thread so
            // save + shutdown stay ordered. Item 5: a first OOM
            // sheds caches + emergency-autosaves and continues;
            // a repeat OOM still takes the fatal path.
            if (IsOutOfMemory(args.Exception)
                && TryOomRecovery(args.Exception,
                                  "UnobservedTaskException"))
                return;
            if (IsFatal(args.Exception))
                BeginFatalClose(args.Exception, "UnobservedTaskException");
            else
                EmergencySave();
        };

        try
        {
            double ctorStart = StartupElapsedMs;
            _window = new MainWindow(e?.Args is { Length: > 0 } ? e.Args[0] : null);
            MainWindow = _window;
            Diag.Phase(true, "windowCtor",
                StartupElapsedMs - ctorStart);
            _window.ContentRendered += (_, _) =>
            {
                Diag.Phase(true, "firstPaint",
                    StartupElapsedMs);
                // Deferred diagnostics file I/O starts only now.
                Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    () => Diag.Activate());
            };
            _window.Show();
            Diag.Phase(true, "windowShow", StartupElapsedMs);
            _ = ListenForForwardedFilesAsync();
            // Warm the backend worker later: spawning a second
            // exe during first paint competes with opening,
            // above all on weak PCs. First real job starts it
            // on demand regardless.
            Backend.WarmUp(Models.OpenClosePolicy
                .WorkerWarmUpDelayMs(
                    Graphics.Profile.IsWeak,
                    e?.Args is { Length: > 0 }));
        }
        catch (Exception ex)
        {
            Diag.AppendError(ex, "OnStartup");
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

    private static void ForwardToRunningInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".",
                SingleInstancePipe, PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            client.Connect(1500);
            using var writer = new StreamWriter(client);
            writer.WriteLine(args.Length > 0 ? args[0] : "");
        }
        catch (Exception ex)
        { Diag.AppendError(ex, "SingleInstance:forward"); }
    }

    private async Task ListenForForwardedFilesAsync()
    {
        while (true)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    SingleInstancePipe, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server);
                string? path = await reader.ReadLineAsync();
                if (_window == null) continue;
                await Dispatcher.InvokeAsync(async () =>
                {
                    if (_window.WindowState == WindowState.Minimized)
                        _window.WindowState = WindowState.Normal;
                    _window.Activate();
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        await _window.OpenExternalFileAsync(path);
                });
            }
            catch (Exception ex)
            {
                Diag.AppendError(ex, "SingleInstance:listen");
                await Task.Delay(1000);
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Diag.Shutdown(); } catch { }
        try { Backend.Shutdown(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }

    // Emergency save must be safe from ANY thread (dispatcher,
    // AppDomain, unobserved-task) and never run twice at once:
    // MainWindow state (_doc/_strokes/_library) is UI-thread owned,
    // so a foreign thread marshals onto the dispatcher with a short
    // timeout instead of touching it directly. If the dispatcher is
    // wedged or already shutting down, the periodic autosave +
    // session journal on disk are the fallback — never a torn write
    // from two threads racing the same collections.
    private readonly object _emergencySaveGate = new();
    private int _fatalClosing; // 0 = running, 1 = fatal close begun

    private void EmergencySave()
    {
        lock (_emergencySaveGate)
        {
            try
            {
                if (_window == null) return;
                if (Dispatcher.CheckAccess())
                {
                    _window.EmergencySave();
                    return;
                }
                if (Dispatcher.HasShutdownStarted ||
                    Dispatcher.HasShutdownFinished)
                    return;
                Dispatcher.Invoke(
                    () => _window?.EmergencySave(),
                    DispatcherPriority.Send,
                    CancellationToken.None,
                    TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                // Timeout / dispatcher gone / save itself faulted:
                // log (ErrorLog never throws) and give up quietly.
                Diag.AppendError(ex, "EmergencySave");
            }
        }
    }

    private static bool IsOutOfMemory(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is OutOfMemoryException) return true;
            if (e is AggregateException agg
                && agg.InnerExceptions.Any(IsOutOfMemory))
                return true;
        }
        return false;
    }

    // Item 5 allocation-failure recovery: first OOM in a
    // 10-minute window sheds every sheddable cache (preview,
    // thumbnail, page neighbours, PPTX disk — never ink,
    // autosave or the current page), emergency-autosaves, and
    // the app continues with the warning deferred to idle. A
    // second OOM inside the window means shedding was not
    // enough: caller takes the existing fatal path (save +
    // explain + close), so ink is still never silently lost.
    private DateTime _lastOomRecoveryUtc = DateTime.MinValue;
    private bool TryOomRecovery(Exception? ex, string context)
    {
        var now = DateTime.UtcNow;
        if (now - _lastOomRecoveryUtc < TimeSpan.FromMinutes(10))
            return false;
        _lastOomRecoveryUtc = now;
        Diag.AppendError(ex, context + ":oom-recovery");
        try
        {
            if (_window != null && Dispatcher.CheckAccess())
                _window.TryRecoverFromAllocationFailure();
            else if (_window != null
                     && !Dispatcher.HasShutdownStarted
                     && !Dispatcher.HasShutdownFinished)
                Dispatcher.Invoke(
                    () => _window?.TryRecoverFromAllocationFailure(),
                    DispatcherPriority.Send,
                    CancellationToken.None,
                    TimeSpan.FromSeconds(5));
        }
        catch (Exception shedEx)
        {
            Diag.AppendError(shedEx, context + ":oom-shed");
        }
        EmergencySave();
        Diag.Log("memory",
            $"oomRecovery context={context} continued=true");
        return true;
    }

    /// <summary>Faults the app cannot safely continue past: memory
    /// exhausted, native/runtime corruption, or a broken install
    /// (missing type/method). Everything else is a "small" error:
    /// logged, autosaved, handled, app keeps running.</summary>
    private static bool IsFatal(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is OutOfMemoryException
                or AccessViolationException
                or System.Runtime.InteropServices.SEHException
                or InvalidProgramException
                or BadImageFormatException
                or TypeLoadException
                or MissingMethodException
                or MissingFieldException)
                return true;
            if (e is AggregateException agg &&
                agg.InnerExceptions.Any(IsFatal))
                return true;
        }
        return false;
    }

    /// <summary>Fatal path, exactly once: emergency-save (thread-
    /// safe), tell the teacher plainly, then close. Safe to call
    /// from any thread; the dialog + Shutdown run on the UI thread.
    /// Session journal keeps CleanShutdown=false, so the next start
    /// offers recovery of the autosaved work.</summary>
    private void BeginFatalClose(Exception? ex, string context)
    {
        if (Interlocked.Exchange(ref _fatalClosing, 1) != 0) return;
        Diag.AppendError(ex, context + ":fatal-close");
        EmergencySave();
        void CloseOnUi()
        {
            try
            {
                MessageBox.Show(
                    "AnyInk hit a serious problem and has to close. " +
                    "Your annotations were autosaved and will be " +
                    "offered for recovery on the next start.\n\n" +
                    "গুরুতর সমস্যার কারণে AnyInk বন্ধ হচ্ছে। " +
                    "Annotation autosave হয়ে গেছে, পরের বার খুললে " +
                    "recovery পাবেন।\n\n" +
                    (ex?.Message ?? "Unknown error") +
                    "\n\nDetails saved to error.log (%AppData%\\AnyInk\\error.log).",
                    "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { /* even the error dialog must not block closing */ }
            finally
            {
                // Bypass the .ink-save prompt that would otherwise
                // cancel this close; autosave already happened above.
                try { _window?.PrepareEmergencyClose(); } catch { }
                try { Shutdown(); } catch { /* already closing */ }
            }
        }
        try
        {
            if (Dispatcher.CheckAccess()) CloseOnUi();
            else if (!Dispatcher.HasShutdownStarted &&
                     !Dispatcher.HasShutdownFinished)
                Dispatcher.BeginInvoke(CloseOnUi, DispatcherPriority.Send);
        }
        catch { /* dispatcher gone: process is ending anyway */ }
    }

    // Error-dialog dedupe: a failing layout/render pass can rethrow the
    // same exception on every dispatcher pump, and a modal dialog per
    // throw stacks into a storm of windows. Log every occurrence, but
    // show the dialog at most once per identical error per minute, and
    // never while one is already open.
    private bool _errorDialogOpen;
    private string? _lastErrorKey;
    private DateTime _lastErrorDialogUtc = DateTime.MinValue;
    // Repeat tracking: the same error (or a flood of errors) many
    // times inside a minute means the UI is in a fault loop (e.g. a
    // layout/render pass rethrowing every pump). Continuing would
    // spin forever behind deduped dialogs, so that escalates to the
    // fatal path: save once, explain, close cleanly.
    private readonly Queue<(DateTime Utc, string Key)> _recentErrors = new();
    private DateTime _lastEmergencySaveUtc = DateTime.MinValue;
    private const int RepeatSameLimit = 5;
    private const int RepeatTotalLimit = 12;
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(60);

    private bool IsRepeatedFault(string key, DateTime now)
    {
        _recentErrors.Enqueue((now, key));
        while (_recentErrors.Count > 0 &&
               now - _recentErrors.Peek().Utc > RepeatWindow)
            _recentErrors.Dequeue();
        return _recentErrors.Count >= RepeatTotalLimit ||
               _recentErrors.Count(r => r.Key == key) >= RepeatSameLimit;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true; // never let WPF tear the process down raw
        if (Volatile.Read(ref _fatalClosing) != 0)
            return; // fatal close already saving/shutting down

        string key = (e.Exception?.GetType().FullName ?? "?") + "|" +
                     (e.Exception?.Message ?? "");
        var now = DateTime.UtcNow;

        if (IsOutOfMemory(e.Exception)
            && TryOomRecovery(e.Exception,
                              "DispatcherUnhandledException"))
            return; // caches shed + autosaved; warning deferred
        if (IsFatal(e.Exception) || IsRepeatedFault(key, now))
        {
            BeginFatalClose(e.Exception, "DispatcherUnhandledException");
            return;
        }

        // Small error: log it, autosave, keep running. The save is
        // throttled so a burst of small faults cannot turn into a
        // disk-write storm; the first fault always saves at once.
        Diag.AppendError(e.Exception, "DispatcherUnhandledException");
        if (now - _lastEmergencySaveUtc >= TimeSpan.FromSeconds(2))
        {
            _lastEmergencySaveUtc = now;
            EmergencySave();
        }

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

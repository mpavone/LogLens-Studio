using System.Diagnostics;
using System.Runtime.InteropServices;
using LogLens.Core.Documents;
using LogLens.Core.Settings;
using Terminal.Gui.App;

namespace LogLens.Cli.Tui;

/// <summary>
/// `view` on a terminal: opens the file, runs <see cref="ViewerWindow"/> until <c>q</c>/<c>Esc</c>, SIGTERM or SIGHUP,
/// and gives the terminal back in every case.
/// <list type="bullet">
/// <item>Open errors are reported as by <c>lines</c> (<see cref="CliApp.Report"/>) before the screen starts.</item>
/// <item>The document is not waited for: indexing runs in the background while the first screen draws.</item>
/// <item>The application is disposed (terminal restored) whatever happened; an exception is printed after that,
/// exit 2 (the first one, when restoring fails too).</item>
/// <item>While the viewer runs, <see cref="InterruptHandler.Suspended"/> keeps Ctrl+C a key of the viewer.</item>
/// </list>
/// </summary>
internal static class TuiViewer
{
    /// <param name="app">The application to run on (tests: a headless one, already initialized); null for the
    /// terminal. It is disposed before this returns, except when the file cannot be opened.</param>
    /// <param name="formattedView">The <c>formattedView</c> settings (the command reads them from the config directory;
    /// tests pass their own); null: the defaults.</param>
    /// <param name="pretty"><c>-P</c>: opens the formatted view when a format is detected (else the plain view with
    /// the notice why).</param>
    public static int Run(CliConsole console, LogDocumentOptions options, string path, bool lineNumbers,
        IApplication? app = null, FormattedViewSettings? formattedView = null, bool pretty = false)
    {
        LogDocument doc;
        try
        {
            doc = LogDocument.Open(path, options);
        }
        catch (Exception ex)
        {
            return CliApp.Report(console, ex, path);
        }

        Exception? failure;
        InterruptHandler.Suspended = true;
        try
        {
            var application = app ?? Application.Create();
            // Registered before the terminal is switched to raw mode and disposed after it is restored: a signal at
            // any moment in between ends the viewer through the same restore.
            var signals = new StopSignals(application);
            failure = RunThenRestore(
                () =>
                {
                    if (!application.Initialized) application.Init();
                    if (!signals.Requested) RunWindow(application, doc, lineNumbers, formattedView, pretty);
                },
                application.Dispose,   // restores the terminal (raw mode, alternate screen, mouse, cursor)
                signals.Dispose);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            InterruptHandler.Suspended = false;
            doc.Dispose();
        }
        return failure is null ? CliApp.ExitOk : CliApp.Report(console, failure, path);
    }

    /// <summary>Runs <paramref name="run"/>, then every <paramref name="restore"/> step in order whatever happened;
    /// returns the first exception (a failure while restoring must not hide what went wrong), or null.</summary>
    internal static Exception? RunThenRestore(Action run, params ReadOnlySpan<Action> restore)
    {
        Exception? failure = null;
        try
        {
            run();
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        foreach (var step in restore)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }
        }
        return failure;
    }

    private static void RunWindow(IApplication app, LogDocument doc, bool lineNumbers,
        FormattedViewSettings? formattedView, bool pretty)
    {
        var screen = app.Screen;
        using var model = new ViewerModel(doc, Math.Max(0, screen.Height - 1), screen.Width) { ShowLineNumbers = lineNumbers };
        using var window = new ViewerWindow(model, app, formattedView);
        if (pretty)
            window.ToggleFormattedAsync().ContinueWith(t => Trace.WriteLine($"TuiViewer: -P failed: {t.Exception}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        app.Run(window);
    }

    /// <summary>SIGTERM and SIGHUP (SSH drop) end the viewer like <c>q</c>, so that the terminal is restored; the
    /// runtime's default termination is cancelled.</summary>
    private sealed class StopSignals : IDisposable
    {
        private readonly List<PosixSignalRegistration> _registrations = new(2);
        private volatile bool _requested;

        public StopSignals(IApplication app)
        {
            foreach (var signal in (ReadOnlySpan<PosixSignal>)[PosixSignal.SIGTERM, PosixSignal.SIGHUP])
            {
                try
                {
                    _registrations.Add(PosixSignalRegistration.Create(signal, context =>
                    {
                        _requested = true;   // seen after Init when the loop could not take the request yet
                        OnStopSignal(app, context);
                    }));
                }
                catch (PlatformNotSupportedException)
                {
                    // Not on this platform: the console's own close handling applies.
                }
            }
        }

        /// <summary>A stop signal arrived.</summary>
        public bool Requested => _requested;

        public void Dispose()
        {
            foreach (var r in _registrations) r.Dispose();
        }
    }

    /// <summary>Runs on a runtime signal thread: asks the UI loop to stop (thread-safe), never terminates the process.</summary>
    internal static void OnStopSignal(IApplication app, PosixSignalContext context) =>
        OnStopSignal(() => app.Invoke(a => a.RequestStop()), context);

    /// <summary><see cref="OnStopSignal(IApplication, PosixSignalContext)"/> with the stop request as a delegate (tests:
    /// one that fails). Nothing escapes: on the runtime's signal thread an exception would end the process with the
    /// terminal still raw.</summary>
    internal static void OnStopSignal(Action requestStop, PosixSignalContext context)
    {
        context.Cancel = true;
        try
        {
            requestStop();
        }
        catch (Exception ex) when (ex is NotInitializedException or ObjectDisposedException or InvalidOperationException)
        {
            // The viewer has already ended: the process is about to exit normally.
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"TuiViewer: stop signal failed: {ex}");
        }
    }
}

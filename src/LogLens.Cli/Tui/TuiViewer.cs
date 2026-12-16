using System.Runtime.InteropServices;
using LogLens.Core.Documents;
using Terminal.Gui.App;

namespace LogLens.Cli.Tui;

/// <summary>
/// `view` on a terminal: opens the file, runs <see cref="ViewerWindow"/> until <c>q</c>/<c>Esc</c>, SIGTERM or SIGHUP,
/// and gives the terminal back in every case.
/// <list type="bullet">
/// <item>Open errors are reported as by <c>lines</c> (<see cref="CliApp.Report"/>) before the screen starts.</item>
/// <item>The document is not waited for: indexing runs in the background while the first screen draws.</item>
/// <item>The application is disposed (terminal restored) in a <c>finally</c>; an exception is printed after that,
/// exit 2.</item>
/// <item>While the viewer runs, <see cref="InterruptHandler.Suspended"/> keeps Ctrl+C a key of the viewer.</item>
/// </list>
/// </summary>
internal static class TuiViewer
{
    /// <param name="app">The application to run on (tests: a headless one, already initialized); null for the
    /// terminal. It is disposed before this returns, except when the file cannot be opened.</param>
    public static int Run(CliConsole console, LogDocumentOptions options, string path, bool lineNumbers,
        IApplication? app = null)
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

        Exception? failure = null;
        InterruptHandler.Suspended = true;
        try
        {
            app ??= Application.Create();
            // Registered before the terminal is switched to raw mode and disposed after it is restored: a signal at
            // any moment in between ends the viewer through the same restore.
            var signals = new StopSignals(app);
            try
            {
                try
                {
                    if (!app.Initialized) app.Init();
                    if (!signals.Requested) RunWindow(app, doc, lineNumbers);
                }
                finally
                {
                    app.Dispose();   // restores the terminal (raw mode, alternate screen, mouse, cursor)
                }
            }
            finally
            {
                signals.Dispose();
            }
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

    private static void RunWindow(IApplication app, LogDocument doc, bool lineNumbers)
    {
        var screen = app.Screen;
        using var model = new ViewerModel(doc, Math.Max(0, screen.Height - 1), screen.Width) { ShowLineNumbers = lineNumbers };
        using var window = new ViewerWindow(model, app);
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
    internal static void OnStopSignal(IApplication app, PosixSignalContext context)
    {
        context.Cancel = true;
        try
        {
            app.Invoke(a => a.RequestStop());
        }
        catch (Exception ex) when (ex is NotInitializedException or ObjectDisposedException or InvalidOperationException)
        {
            // The viewer has already ended: the process is about to exit normally.
        }
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace LogLens.Gui.Tests.TestSupport;

/// <summary>
/// Headless Avalonia harness. <c>Avalonia.Headless.XUnit</c> 12.2.1 is NOT usable here: it was built against
/// the xUnit v3 3.2.x extensibility API and fails discovery (<c>MissingMethodException</c>
/// <c>TestIntrospectionHelper.GetTestCaseDetails</c>) with the repo's pinned xunit.v3 4.0.4. So the harness
/// starts one <see cref="HeadlessUnitTestSession"/> lazily for the whole test run (it owns a single dedicated
/// UI thread running the real <see cref="App"/>) and tests are plain <c>[Fact]</c>s whose body runs through
/// <see cref="Run(Action)"/> / <see cref="RunAsync(Func{Task})"/> (and the generic forms), which marshal onto
/// that UI thread via <c>session.Dispatch</c>, enforce <see cref="Timeout"/> and rethrow exceptions to the xUnit thread. Inside a body, controls and
/// <c>Dispatcher.UIThread</c> can be used directly. Rendering is Skia with real (non-null) drawing so
/// <see cref="Capture"/> returns actual frames.
/// </summary>
public static class HeadlessApp
{
    private static readonly Lazy<HeadlessUnitTestSession> Session =
        new(() => HeadlessUnitTestSession.StartNew(typeof(HeadlessApp)));

    /// <summary>Discovered by name by <see cref="HeadlessUnitTestSession.StartNew(Type)"/>.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    /// <summary>Timeout for one UI body; a hung body fails the test with <see cref="TimeoutException"/>.</summary>
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Runs a synchronous body on the UI thread. Async lambdas are rejected (use <see cref="RunAsync(Func{Task})"/>).</summary>
    public static void Run(Action body)
    {
        RejectAsync(body);
        Wait(Session.Value.Dispatch(body, CancellationToken.None));
    }

    /// <summary>Runs a synchronous body returning a value on the UI thread.</summary>
    public static T Run<T>(Func<T> body)
    {
        if (typeof(Task).IsAssignableFrom(typeof(T)))
            throw new InvalidOperationException("Use RunAsync for bodies that return a Task.");
        RejectAsync(body);
        return Wait(Session.Value.Dispatch(body, CancellationToken.None));
    }

    /// <summary>Runs an async body on the UI thread; exceptions and assertion failures propagate.</summary>
    public static void RunAsync(Func<Task> body) =>
        Wait(Session.Value.Dispatch<object?>(async () => { await body(); return null; }, CancellationToken.None));

    /// <summary>Runs an async body returning a value on the UI thread.</summary>
    public static T RunAsync<T>(Func<Task<T>> body) =>
        Wait(Session.Value.Dispatch(body, CancellationToken.None));

    private static void RejectAsync(Delegate body)
    {
        if (body.Method.GetCustomAttributes(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false).Length > 0)
            throw new InvalidOperationException("Async lambda passed to Run; use RunAsync so failures are observed.");
    }

    private static void Wait(Task task)
    {
        // Wait without throwing (Task.Wait would wrap a fault in AggregateException), then rethrow the original.
        if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(Timeout))
            throw new TimeoutException($"Headless UI body did not finish within {Timeout}.");
        task.GetAwaiter().GetResult();
    }

    private static T Wait<T>(Task<T> task)
    {
        Wait((Task)task);
        return task.GetAwaiter().GetResult();
    }

    /// <summary>Forces a render pass and returns the rendered frame of a shown top level (UI thread only).</summary>
    public static WriteableBitmap? Capture(TopLevel topLevel)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        return topLevel.CaptureRenderedFrame();
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace MLogPad.Gui.Tests.TestSupport;

/// <summary>
/// Headless Avalonia harness. <c>Avalonia.Headless.XUnit</c> 12.2.1 is NOT usable here: it was built against
/// the xUnit v3 3.2.x extensibility API and fails discovery (<c>MissingMethodException</c>
/// <c>TestIntrospectionHelper.GetTestCaseDetails</c>) with the repo's pinned xunit.v3 4.0.4. So the harness
/// starts one <see cref="HeadlessUnitTestSession"/> lazily for the whole test run (it owns a single dedicated
/// UI thread running the real <see cref="App"/>) and tests are plain <c>[Fact]</c>s whose body runs through
/// <see cref="Run(Action)"/> / <see cref="Run{T}(Func{T})"/>, which marshal onto that UI thread via
/// <c>session.Dispatch</c> and rethrow exceptions to the xUnit thread. Inside a body, controls and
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

    public static void Run(Action body) => Session.Value.Dispatch(body, CancellationToken.None).GetAwaiter().GetResult();

    public static T Run<T>(Func<T> body) => Session.Value.Dispatch(body, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Forces a render pass and returns the rendered frame of a shown top level (UI thread only).</summary>
    public static WriteableBitmap? Capture(TopLevel topLevel)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        return topLevel.CaptureRenderedFrame();
    }
}

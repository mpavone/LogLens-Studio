using MLogPad.Gui.Tests.TestSupport;

namespace MLogPad.Gui.Tests;

public sealed class HeadlessHarnessTests
{
    [Fact]
    public void RunAsync_FailureInAsyncBody_Propagates() =>
        Assert.ThrowsAny<Exception>(() => HeadlessApp.RunAsync(async () =>
        {
            await Task.Yield();
            Assert.Equal(1, 2);
        }));

    [Fact]
    public void RunAsync_ReturnsValue() =>
        Assert.Equal(5, HeadlessApp.RunAsync(async () => { await Task.Yield(); return 5; }));

    [Fact]
    public void Run_RejectsAsyncLambda()
    {
        Action act = static () => HeadlessApp.Run(async () => { await Task.Yield(); });
        Assert.Throws<InvalidOperationException>(act);
    }
}

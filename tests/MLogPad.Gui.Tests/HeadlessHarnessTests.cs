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

    [Fact]
    public void Run_Exception_PropagatesOriginalType() =>
        Assert.Throws<FormatException>(() => HeadlessApp.Run(() => throw new FormatException("x")));

    [Fact]
    public void RunGeneric_Exception_PropagatesOriginalType() =>
        Assert.Throws<FormatException>(() => HeadlessApp.Run<int>(() => throw new FormatException("x")));

    [Fact]
    public void RunAsync_Exception_PropagatesOriginalType() =>
        Assert.Throws<FormatException>(() => HeadlessApp.RunAsync(async () =>
        {
            await Task.Yield();
            throw new FormatException("x");
        }));

    [Fact]
    public void RunAsyncGeneric_Exception_PropagatesOriginalType() =>
        Assert.Throws<FormatException>(() => HeadlessApp.RunAsync<int>(async () =>
        {
            await Task.Yield();
            throw new FormatException("x");
        }));
}

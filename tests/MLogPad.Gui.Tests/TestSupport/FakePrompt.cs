using MLogPad.Gui.ViewModels;

namespace MLogPad.Gui.Tests.TestSupport;

/// <summary>Records messages and confirmations; answers confirmations with <see cref="Answer"/>.</summary>
internal sealed class FakePrompt(bool answer = true) : IUserPrompt
{
    public bool Answer { get; set; } = answer;
    public List<(string Title, string Message)> Messages { get; } = [];
    public List<(string Title, string Message)> Confirms { get; } = [];

    public Task ShowMessageAsync(string title, string message)
    {
        Messages.Add((title, message));
        return Task.CompletedTask;
    }

    public Task<bool> ConfirmAsync(string title, string message)
    {
        Confirms.Add((title, message));
        return Task.FromResult(Answer);
    }
}

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

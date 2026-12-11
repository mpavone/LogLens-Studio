using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests.TestSupport;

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

    /// <summary>When set, confirmations stay open until it completes (its result is the answer).</summary>
    public TaskCompletionSource<bool>? ConfirmGate { get; set; }

    public Task<bool> ConfirmAsync(string title, string message)
    {
        Confirms.Add((title, message));
        return ConfirmGate?.Task ?? Task.FromResult(Answer);
    }
}

/// <summary>A clock the test moves by hand. Its timers fire, in due order and on the caller's thread, inside
/// <see cref="Advance"/>.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        var end = _now + by;
        while (_timers.Where(t => t.Due <= end).OrderBy(t => t.Due).FirstOrDefault() is { } next)
        {
            _now = next.Due!.Value;
            next.Fire();
        }
        _now = end;
    }

    private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public DateTimeOffset? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
            _period = period;
            return true;
        }

        public void Fire()
        {
            Due = _period == Timeout.InfiniteTimeSpan || _period == TimeSpan.Zero ? null : Due + _period;
            callback(state);
        }

        public void Dispose()
        {
            Due = null;
            owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

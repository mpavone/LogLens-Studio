using System.Diagnostics;
using System.Text;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace LogLens.Cli.Tests.Tui;

/// <summary>Headless Terminal.Gui (ANSI driver, no TTY): a screen of a given size, key injection and the drawn cells.
/// Everything runs on the creating thread, which is the application's main thread: work queued by
/// <see cref="IApplication.Invoke(Action)"/> from background threads runs in <see cref="Pump"/>.</summary>
internal sealed class TuiHarness : IDisposable
{
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private IRunnable? _top;

    public TuiHarness(int width, int height)
    {
        App = Application.Create();
        App.Init(DriverRegistry.Names.ANSI);
        App.Driver!.SetScreenSize(width, height);
    }

    public IApplication App { get; }

    public void Begin(IRunnable top)
    {
        _top = top;
        App.Begin(top);
        Pump();
    }

    public void Resize(int width, int height)
    {
        App.Driver!.SetScreenSize(width, height);
        Pump();
    }

    /// <summary>Runs what background threads queued for the UI thread, then lays out and draws.</summary>
    public void Pump()
    {
        App.TimedEvents!.RunTimers();
        App.LayoutAndDraw(true);
    }

    /// <summary>As the application's loop: runs what background threads queued, then draws only the views marked for
    /// redraw (<see cref="Pump"/> redraws everything).</summary>
    public void PumpChanged()
    {
        App.TimedEvents!.RunTimers();
        App.LayoutAndDraw(false);
    }

    public void Key(Key key)
    {
        App.InjectKey(key);
        Pump();
    }

    public void Mouse(MouseFlags flags, int col, int row)
    {
        App.InjectMouse(new Mouse { Flags = flags, ScreenPosition = new System.Drawing.Point(col, row) });
        Pump();
    }

    public void Type(string text)
    {
        foreach (char c in text) Key(new Key(c));
    }

    /// <summary>Pumps until <paramref name="done"/> holds; fails with the screen after <see cref="WaitTimeout"/>.</summary>
    public void WaitUntil(Func<bool> done, string what)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Pump();
            if (done()) return;
            if (clock.Elapsed > WaitTimeout) Assert.Fail($"Timed out waiting for {what}. Screen:\n{Screen()}");
            Thread.Sleep(10);
        }
    }

    /// <summary><see cref="WaitUntil"/> with <see cref="PumpChanged"/>: draws only what was marked for redraw.</summary>
    public void WaitUntilChanged(Func<bool> done, string what)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            PumpChanged();
            if (done()) return;
            if (clock.Elapsed > WaitTimeout) Assert.Fail($"Timed out waiting for {what}. Screen:\n{Screen()}");
            Thread.Sleep(10);
        }
    }

    public int Width => App.Driver!.GetOutputBuffer().Contents!.GetLength(1);

    public int Height => App.Driver!.GetOutputBuffer().Contents!.GetLength(0);

    /// <summary>The graphemes of screen row <paramref name="row"/> (a wide character's second cell adds nothing).</summary>
    public string Row(int row)
    {
        var cells = App.Driver!.GetOutputBuffer().Contents!;
        var sb = new StringBuilder();
        for (int col = 0; col < cells.GetLength(1); col++) sb.Append(cells[row, col].Grapheme);
        return sb.ToString();
    }

    /// <summary>The grapheme drawn in one cell.</summary>
    public string Cell(int row, int col) => App.Driver!.GetOutputBuffer().Contents![row, col].Grapheme ?? "";

    public Attribute At(int row, int col) =>
        App.Driver!.GetOutputBuffer().Contents![row, col].Attribute ?? Attribute.Default;

    public string Screen() => string.Join("\n", Enumerable.Range(0, Height).Select(r => "|" + Row(r) + "|"));

    public void Dispose()
    {
        if (_top is IDisposable top) top.Dispose();
        App.Dispose();
    }
}

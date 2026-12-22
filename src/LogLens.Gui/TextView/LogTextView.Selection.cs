using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;

namespace LogLens.Gui.TextView;

/// <summary>
/// Caret, selection and copy (spec §7.10). Caret stops are grapheme-cluster boundaries of the display text, never
/// past the truncation marker (<see cref="ShapedLine.MarkerStart"/>). Left/Right move in visual order: on lines
/// without right-to-left characters that is logical order (<see cref="GraphemeNavigator"/>); on bidi lines the
/// caret goes to the nearest cluster edge on screen (from <see cref="Avalonia.Media.TextFormatting.TextLayout"/>
/// hit-testing), so inside a right-to-left run the logical index goes down. Ctrl+Left/Right (the platform's word
/// modifier) move by word in logical order; Home/End go to the logical line start/end; Up/Down keep the caret's x.
/// Clicks hit-test with <c>TextLayout.HitTestPoint</c>; Shift+click and drag extend; double-click selects a word,
/// triple-click the row. The selection is logical and drawn as <c>HitTestTextRange</c> rectangles (possibly
/// discontinuous on bidi lines). Copy builds the text off the UI thread (<see cref="SelectionText"/>).
/// </summary>
public sealed partial class LogTextView
{
    /// <summary>Lines longer than this use logical caret order even when they contain right-to-left text (visual
    /// order hit-tests every cluster of the line on each key press).</summary>
    private const int MaxVisualNavigationChars = 4096;

    private static readonly TimeSpan CaretBlinkInterval = TimeSpan.FromMilliseconds(530);

    private DispatcherTimer? _blinkTimer;
    private bool _caretOn = true;
    private bool _dragging;
    private double? _desiredX;                 // Up/Down keep this x (layout coordinates)
    private (TextPosition Position, double X)? _visualCaret;  // caret x chosen by visual movement on a bidi line
    private IBrush? _selectionBrush;
    private CancellationTokenSource? _copyCts;      // the copy text being built, if any
    private bool _revealPending;                    // the caret x is revealed once its row's text arrives

    /// <summary>Caret and selection (UI thread). Reset when the rows are replaced or renumbered.</summary>
    public SelectionModel Selection { get; } = new();

    /// <summary>Raised on the UI thread when a copy was refused because the text exceeds the clipboard limit
    /// (<see cref="SelectionText.MaxClipboardChars"/> chars = 64 MB of UTF-16).</summary>
    public event EventHandler? CopyTooLarge;

    /// <summary>Raised on the UI thread while a long copy text is built: the fraction of the selected rows done (0..1),
    /// at most every 250 ms.</summary>
    public event EventHandler<double>? CopyProgress;

    /// <summary>Raised on the UI thread when no copy text is being built any more (finished, refused or cancelled).</summary>
    public event EventHandler? CopyEnded;

    /// <summary>The caret rectangle in control coordinates when its row is drawn (shaped), else null.</summary>
    internal Rect? CaretBounds
    {
        get
        {
            var caret = Selection.Caret;
            long top = Viewport.TopRow;
            if (caret.Row < top || caret.Row >= top + Viewport.RenderedRows) return null;
            if (!TryGetShaped(caret.Row, out var shaped, shapeIfMissing: false)) return null;
            double x = CaretX(shaped, caret);
            return new Rect(_textRect.X - Viewport.HorizontalOffset + x, (caret.Row - top) * LineHeight,
                Math.Max(1, Math.Round(FontSize / 12)), LineHeight);
        }
    }

    /// <summary>Text of the selection, built on the thread pool from full lines (see <see cref="SelectionText"/>).
    /// "" when the selection is empty; null when a line could not be read, the rows changed meanwhile, the text
    /// exceeds the clipboard limit (then <see cref="CopyTooLarge"/> is raised) or the build was cancelled — by
    /// <paramref name="ct"/>, a newer copy, a selection change, Escape, new rows or detaching the view.</summary>
    public async Task<string?> GetSelectedTextAsync(CancellationToken ct)
    {
        var cts = BeginCopy(ct);
        try
        {
            return await BuildSelectedTextAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            EndCopy(cts);
        }
    }

    /// <summary>Starts a copy: cancels the previous one and registers a new token source (linked to <paramref name="ct"/>).</summary>
    private CancellationTokenSource BeginCopy(CancellationToken ct)
    {
        CancelCopy();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _copyCts = cts;
        return cts;
    }

    private void EndCopy(CancellationTokenSource cts)
    {
        if (_copyCts == cts) _copyCts = null;
        cts.Dispose();
        if (_copyCts is null) CopyEnded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Builds the selection text on the thread pool; throws <see cref="OperationCanceledException"/> when
    /// <paramref name="token"/> is cancelled — also after the build completed but before this continuation ran on the
    /// UI thread, so a cancelled copy never returns text nor raises <see cref="CopyTooLarge"/>.</summary>
    private async Task<string?> BuildSelectedTextAsync(CancellationToken token)
    {
        if (Document is not { } doc || Rows is not { } rows) return null;
        var (start, end) = Selection.Ordered;
        if (start == end) return string.Empty;
        long version = rows.Version;
        var progress = new Progress<double>(p =>
        {
            if (!token.IsCancellationRequested) CopyProgress?.Invoke(this, p);
        });
        var result = await Task.Run(
            () => SelectionText.Build(doc, rows, version, start, end, SelectionText.MaxClipboardChars, progress, token),
            token);
        token.ThrowIfCancellationRequested();
        if (result.TooLarge) CopyTooLarge?.Invoke(this, EventArgs.Empty);
        return result.Text;
    }

    /// <summary>The selected text, for a search: non-empty, within one row whose text is loaded, at most
    /// <paramref name="maxChars"/> characters; else null. Never reads the file.</summary>
    public string? SelectionSearchText(int maxChars)
    {
        var (start, end) = Selection.Ordered;
        if (start == end || start.Row != end.Row || !TryGetText(start.Row, out string text)) return null;
        int from = Math.Min(start.CharIndex, text.Length), to = Math.Min(end.CharIndex, text.Length);
        int length = to - from;
        if (length <= 0 || length > maxChars) return null;
        string selected = text.Substring(from, length);
        // Control characters are shown as symbols (␛, ␡): the display text is not the file's text.
        return selected.Any(c => c is >= '\u2400' and <= '\u241F' or '\u2421') ? null : selected;
    }

    /// <summary>True while a copy text is being built.</summary>
    internal bool IsCopying => _copyCts is not null;

    /// <summary>Cancels the copy text being built, if any (its <see cref="GetSelectedTextAsync"/> returns null).</summary>
    public void CancelCopy()
    {
        var cts = _copyCts;
        _copyCts = null;
        cts?.Cancel();
    }

    /// <summary>Copies the selection to the clipboard (nothing for an empty selection or a refused copy).</summary>
    /// <remarks>The copy stays cancellable until the clipboard write starts: cancellation is checked on the UI
    /// thread right before it (cancellers run on the UI thread too, so none can land in between); a cancel during the
    /// write cannot undo it, so the check after it only ends the copy.</remarks>
    public async Task CopyAsync()
    {
        var cts = BeginCopy(CancellationToken.None);
        try
        {
            string? text = await BuildSelectedTextAsync(cts.Token);
            if (string.IsNullOrEmpty(text) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            cts.Token.ThrowIfCancellationRequested();
            await clipboard.SetTextAsync(text);
            cts.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            EndCopy(cts);
        }
    }

    /// <summary>Ctrl+C, Copy menu items: copies without blocking the caller; failures are traced, not thrown.</summary>
    internal async void CopyInBackground()
    {
        try
        {
            await CopyAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"LogTextView: copy failed: {ex}");
        }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        RestartBlink();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _blinkTimer?.Stop();
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        UpdateErrorToolTip(e.GetPosition(this));
        if (!_dragging) return;
        var p = e.GetPosition(this);
        if (p.Y < 0) Viewport.ScrollRows(-1);
        else if (p.Y > _textRect.Height) Viewport.ScrollRows(1);
        MoveCaret(PositionAt(p), extend: true, reveal: false);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging && e.InitialPressMouseButton == MouseButton.Left)
        {
            _dragging = false;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    /// <summary>Left button in the text area: caret, Shift+click extends, double-click word, triple-click row.</summary>
    private void HandlePointerPressed(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        bool right = point.Properties.IsRightButtonPressed;
        if ((!point.Properties.IsLeftButtonPressed && !right) || Rows is null) return;
        var p = point.Position;
        if (p.X < _textRect.X || p.X >= _textRect.Right || p.Y < 0 || p.Y >= _textRect.Height) return;
        var pos = PositionAt(p);
        if (right)
        {
            // Context menu: a click outside the selection moves the caret there first; inside, the selection stays.
            // Not handled, so the context menu still opens.
            var (start, end) = Selection.Ordered;
            if (Selection.IsEmpty || pos < start || pos > end) MoveCaret(pos, extend: false, reveal: false);
            return;
        }
        if (e.ClickCount == 2 && TryGetText(pos.Row, out string text))
        {
            var (start, end) = GraphemeNavigator.WordAt(text, pos.CharIndex);
            Selection.Select(new TextPosition(pos.Row, start), new TextPosition(pos.Row, end));
            _desiredX = null;
        }
        else if (e.ClickCount >= 3)
        {
            var next = pos.Row + 1 < Viewport.RowCount
                ? new TextPosition(pos.Row + 1, 0)
                : new TextPosition(pos.Row, TextPosition.LineEnd);
            Selection.Select(new TextPosition(pos.Row, 0), next);
            _desiredX = null;
        }
        else
        {
            MoveCaret(pos, e.KeyModifiers.HasFlag(KeyModifiers.Shift), reveal: false);
            _dragging = true;
            e.Pointer.Capture(this);
        }
        e.Handled = true;
    }

    /// <summary>Caret keys, select all and copy; true when handled.</summary>
    private bool HandleCaretKey(KeyEventArgs e)
    {
        var hotkeys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        if (hotkeys?.SelectAll.Any(g => g.Matches(e)) ?? (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control))
        {
            Selection.SelectAll(Viewport.RowCount);
            _desiredX = null;
            return true;
        }
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && IsCopying)
        {
            CancelCopy();
            return true;
        }
        if ((hotkeys?.Copy.Any(g => g.Matches(e)) ?? (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control))
            || (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Control))
        {
            CopyInBackground();
            return true;
        }

        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var mods = e.KeyModifiers & ~KeyModifiers.Shift;
        var wordMods = hotkeys?.WholeWordTextActionModifiers ?? KeyModifiers.Control;
        var commandMods = hotkeys?.CommandModifiers ?? KeyModifiers.Control;
        var caret = Selection.Caret;
        TextPosition? target;
        switch (e.Key)
        {
            case Key.Left or Key.Right when mods == wordMods:
                target = MoveWord(caret, e.Key == Key.Right ? 1 : -1);
                break;
            case Key.Left or Key.Right when mods == KeyModifiers.None:
                target = MoveHorizontal(caret, e.Key == Key.Right ? 1 : -1, out var x);
                if (target is { } t) MoveCaret(t, shift, reveal: true, visualX: x);
                return true;
            case Key.Up or Key.Down when mods == KeyModifiers.None:
                MoveVertical(caret, e.Key == Key.Down ? 1 : -1, shift);
                return true;
            case Key.Home when mods == commandMods:
                MoveCaret(new TextPosition(0, 0), shift, reveal: false);
                Viewport.ScrollTo(0, ScrollAlign.Top);
                Viewport.SetHorizontal(0);
                return true;
            case Key.End when mods == commandMods:
                MoveCaret(new TextPosition(Math.Max(0, Viewport.RowCount - 1), TextPosition.LineEnd), shift, reveal: false);
                Viewport.ScrollToEnd();
                return true;
            case Key.Home when mods == KeyModifiers.None:
                target = new TextPosition(caret.Row, 0);
                break;
            case Key.End when mods == KeyModifiers.None:
                target = new TextPosition(caret.Row, TryGetText(caret.Row, out string line) ? line.Length : TextPosition.LineEnd);
                break;
            default:
                return false;
        }
        if (target is { } p) MoveCaret(p, shift, reveal: true);
        return true;
    }

    /// <summary>Selects from <paramref name="anchor"/> to <paramref name="caret"/> (a search match, a restored state);
    /// with <paramref name="reveal"/>, scrolls the caret row into view with the least movement
    /// (<see cref="ScrollAlign.MinimalReveal"/>) and the caret x into the text area — once the row's text arrives
    /// when it is not fetched yet.</summary>
    public void Select(TextPosition anchor, TextPosition caret, bool reveal)
    {
        _visualCaret = null;
        _desiredX = null;
        _revealPending = false;
        Selection.Select(anchor, caret);
        if (reveal) RevealCaret();
    }

    private void MoveCaret(TextPosition p, bool extend, bool reveal, bool keepDesiredX = false, double? visualX = null)
    {
        _revealPending = false;
        _visualCaret = visualX is { } x ? (p, x) : null;
        Selection.MoveTo(p, extend);
        if (!keepDesiredX) _desiredX = null;
        if (reveal) RevealCaret();
    }

    /// <summary>Scrolls the caret row into view and the caret x into the text area (when the row is shaped).</summary>
    private void RevealCaret()
    {
        Viewport.ScrollTo(Selection.Caret.Row, ScrollAlign.MinimalReveal);
        RevealCaretHorizontally();
    }

    /// <summary>Scrolls the caret x into the text area; when its row is not fetched yet, again once lines arrive
    /// (<see cref="RetryPendingReveal"/>).</summary>
    private void RevealCaretHorizontally()
    {
        var caret = Selection.Caret;
        _revealPending = false;
        if (!TryGetShaped(caret.Row, out var shaped, shapeIfMissing: true))
        {
            _revealPending = true;
            return;
        }
        double x = CaretX(shaped, caret), w = _textRect.Width, margin = 2 * CharWidth;
        if (x < Viewport.HorizontalOffset) Viewport.SetHorizontal(Math.Max(0, x - margin));
        else if (x > Viewport.HorizontalOffset + w - 2) Viewport.SetHorizontal(x - w + margin);
    }

    private TextPosition? MoveWord(TextPosition caret, int dir)
    {
        if (!TryGetText(caret.Row, out string text)) return null;
        int i = Math.Min(caret.CharIndex, text.Length);
        if (dir > 0)
            return i < text.Length ? new TextPosition(caret.Row, GraphemeNavigator.WordRight(text, i)) : NextRowStart(caret);
        return i > 0 ? new TextPosition(caret.Row, GraphemeNavigator.WordLeft(text, i)) : PreviousRowEnd(caret);
    }

    /// <summary>One grapheme to the right (<paramref name="dir"/> = 1) or left on screen; at the visual end of the
    /// row, to the next row's start or the previous row's end. <paramref name="visualX"/> is the caret x chosen on a
    /// bidi line (where a logical index can have two screen positions).</summary>
    private TextPosition? MoveHorizontal(TextPosition caret, int dir, out double? visualX)
    {
        visualX = null;
        if (!TryGetText(caret.Row, out string text)) return null;
        int i = GraphemeNavigator.Floor(text, Math.Min(caret.CharIndex, text.Length));
        if (HasRightToLeft(text) && text.Length <= MaxVisualNavigationChars
            && TryGetShaped(caret.Row, out var shaped, shapeIfMissing: true))
        {
            var layout = shaped.Layout;
            double from = CaretX(shaped, new TextPosition(caret.Row, i));
            (double X, int Index)? best = null;
            for (int s = 0; s < text.Length;)
            {
                int e = GraphemeNavigator.Next(text, s);
                double left = double.MaxValue, right = double.MinValue;
                foreach (var r in layout.HitTestTextRange(s, e - s))
                {
                    left = Math.Min(left, r.Left);
                    right = Math.Max(right, r.Right);
                }
                if (left <= right)
                {
                    double leading = layout.HitTestTextPosition(s).X;
                    bool ltr = Math.Abs(leading - left) <= Math.Abs(leading - right);
                    Consider(ltr ? left : right, s);
                    Consider(ltr ? right : left, e);
                }
                s = e;
            }
            if (best is { } b)
            {
                visualX = b.X;
                return new TextPosition(caret.Row, b.Index);
            }
            return dir > 0 ? NextRowStart(caret) : PreviousRowEnd(caret);

            void Consider(double x, int index)
            {
                bool beyond = dir > 0 ? x > from + 0.5 : x < from - 0.5;
                if (beyond && (best is not { } c || (dir > 0 ? x < c.X : x > c.X))) best = (x, index);
            }
        }
        if (dir > 0)
            return i < text.Length ? new TextPosition(caret.Row, GraphemeNavigator.Next(text, i)) : NextRowStart(caret);
        return i > 0 ? new TextPosition(caret.Row, GraphemeNavigator.Previous(text, i)) : PreviousRowEnd(caret);
    }

    private TextPosition? NextRowStart(TextPosition caret) =>
        caret.Row + 1 < Viewport.RowCount ? new TextPosition(caret.Row + 1, 0) : null;

    private TextPosition? PreviousRowEnd(TextPosition caret)
    {
        if (caret.Row <= 0) return null;
        long row = caret.Row - 1;
        return new TextPosition(row, TryGetText(row, out string text) ? text.Length : TextPosition.LineEnd);
    }

    /// <summary>Up/Down: to the adjacent row at the remembered x (the hit-tested cluster boundary there).</summary>
    private void MoveVertical(TextPosition caret, int dir, bool extend)
    {
        long row = caret.Row + dir;
        if (row < 0 || row >= Viewport.RowCount) return;
        double x = _desiredX ?? (TryGetShaped(caret.Row, out var current, shapeIfMissing: true) ? CaretX(current, caret) : 0);
        int index = TryGetShaped(row, out var target, shapeIfMissing: true)
            ? IndexAtX(target, x)
            : (TryGetText(row, out string text) ? GraphemeNavigator.Floor(text, Math.Min(caret.CharIndex, text.Length)) : 0);
        MoveCaret(new TextPosition(row, index), extend, reveal: true, keepDesiredX: true);
        _desiredX = x;
    }

    /// <summary>Text position under <paramref name="p"/> (control coordinates); rows outside are clamped.</summary>
    private TextPosition PositionAt(Point p)
    {
        long count = Viewport.RowCount;
        if (count <= 0 || LineHeight <= 0) return new TextPosition(0, 0);
        long row = Math.Clamp(Viewport.TopRow + (long)Math.Floor(p.Y / LineHeight), 0, count - 1);
        if (!TryGetShaped(row, out var shaped, shapeIfMissing: true)) return new TextPosition(row, 0);
        return new TextPosition(row, IndexAtX(shaped, p.X - _textRect.X + Viewport.HorizontalOffset));
    }

    /// <summary>The caret stop nearest to layout x <paramref name="x"/> (bidi-correct hit test), before the marker.</summary>
    private static int IndexAtX(ShapedLine shaped, double x)
    {
        var hit = shaped.Layout.HitTestPoint(new Point(x, shaped.Layout.Height / 2)).CharacterHit;
        string text = shaped.Source.Text;
        return GraphemeNavigator.Floor(text, Math.Clamp(hit.FirstCharacterIndex + hit.TrailingLength, 0, text.Length));
    }

    /// <summary>Layout x of the caret at <paramref name="p"/> on <paramref name="shaped"/>.</summary>
    private double CaretX(ShapedLine shaped, TextPosition p)
    {
        if (_visualCaret is { } v && v.Position == p) return v.X;
        int index = GraphemeNavigator.Floor(shaped.Source.Text, Math.Min(p.CharIndex, shaped.Source.Text.Length));
        return shaped.Layout.HitTestTextPosition(index).X;
    }

    /// <summary>Display text of <paramref name="row"/> when fetched (never blocks; a miss schedules the fetch).</summary>
    private bool TryGetText(long row, out string text)
    {
        if (_lines is not null && _lines.TryGet(row, out var line))
        {
            text = line.Text;
            return true;
        }
        text = string.Empty;
        return false;
    }

    /// <summary>The shaped row, when its text is fetched; shapes it (one row, synchronously) when asked.</summary>
    private bool TryGetShaped(long row, out ShapedLine shaped, bool shapeIfMissing)
    {
        shaped = null!;
        if (_lines is null || Rows is not { } rows || !_lines.TryGet(row, out var line)) return false;
        long version = rows.Version;
        if (_shaped.TryGetCurrent(version, line, out shaped)) return true;
        if (!shapeIfMissing) return false;
        EnsureSettings();
        shaped = _shaped.GetOrCreate(version, line);
        return true;
    }

    /// <summary>Selection rectangles of one drawn row, under its text; a row whose line break is selected gets a
    /// half-char box after its end.</summary>
    private void DrawSelection(DrawingContext context, long row, ShapedLine shaped, double y, double lineHeight)
    {
        if (Selection.IsEmpty) return;
        var (start, end) = Selection.Ordered;
        if (row < start.Row || row > end.Row) return;
        int limit = shaped.Source.Text.Length;
        int from = row == start.Row ? Math.Min(start.CharIndex, limit) : 0;
        int to = row == end.Row ? Math.Min(end.CharIndex, limit) : limit;
        double left = _textRect.X - Viewport.HorizontalOffset;
        var brush = SelectionBrush;
        if (to > from)
            foreach (var r in shaped.Layout.HitTestTextRange(from, to - from))
                context.FillRectangle(brush, new Rect(left + r.Left, y, r.Width, lineHeight));
        if (row < end.Row)
            context.FillRectangle(brush, new Rect(left + shaped.Width, y, Math.Max(1, CharWidth / 2), lineHeight));
    }

    /// <summary>Draws the caret (focused, blink phase on) when its row is drawn.</summary>
    private void DrawCaret(DrawingContext context, IBrush brush)
    {
        if (!IsFocused || !_caretOn || CaretBounds is not { } r) return;
        context.FillRectangle(brush, r);
    }

    private IBrush SelectionBrush => _selectionBrush ??= CreateSelectionBrush();

    private IBrush CreateSelectionBrush()
    {
        var color = this.TryFindResource("SystemAccentColor", ActualThemeVariant, out object? value) && value is Color c
            ? c
            : Color.FromRgb(0x33, 0x99, 0xFF);
        return new ImmutableSolidColorBrush(color, 0.4);
    }

    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        CancelCopy();
        RestartBlink();
        InvalidateVisual();
    }

    /// <summary>Caret visible now and blinking while focused.</summary>
    private void RestartBlink()
    {
        _caretOn = true;
        if (_blinkTimer is null)
        {
            _blinkTimer = new DispatcherTimer { Interval = CaretBlinkInterval };
            _blinkTimer.Tick += (_, _) =>
            {
                _caretOn = !_caretOn;
                InvalidateVisual();
            };
        }
        _blinkTimer.Stop();
        if (IsFocused && _attached) _blinkTimer.Start();
        InvalidateVisual();
    }

    /// <summary>Lines arrived: reveals the caret x if that waited for its row, while the row is still in view.</summary>
    private void RetryPendingReveal()
    {
        if (!_revealPending) return;
        long row = Selection.Caret.Row, top = Viewport.TopRow;
        if (row < top || row >= top + Viewport.RenderedRows)
        {
            _revealPending = false;   // scrolled away meanwhile
            return;
        }
        RevealCaretHorizontally();
    }

    /// <summary>Rows replaced or renumbered: positions of the old rows mean nothing now.</summary>
    private void ResetSelection()
    {
        _revealPending = false;
        CancelCopy();
        _dragging = false;
        _desiredX = null;
        _visualCaret = null;
        Selection.MoveTo(new TextPosition(0, 0), extend: false);
    }

    /// <summary>Keeps caret and anchor within rows [0, <paramref name="rowCount"/>) when the rows shrank without being
    /// renumbered (a row source may do so; the document row source renumbers on reload and rotation): a position
    /// beyond the last row moves to that row's end.</summary>
    private void ClampSelection(long rowCount)
    {
        var (anchor, caret) = (Selection.Anchor, Selection.Caret);
        if (anchor.Row < rowCount && caret.Row < rowCount) return;
        if (rowCount <= 0)
        {
            ResetSelection();
            return;
        }
        static TextPosition Clamp(TextPosition p, long count) =>
            p.Row < count ? p : new TextPosition(count - 1, TextPosition.LineEnd);
        _visualCaret = null;
        _desiredX = null;
        Selection.Select(Clamp(anchor, rowCount), Clamp(caret, rowCount));
    }

    /// <summary>True when <paramref name="text"/> has a strong right-to-left char (Hebrew, Arabic, Syriac, Thaana,
    /// NKo, Samaritan, Mandaic, their presentation forms, RTL supplementary scripts) or an RTL bidi control.</summary>
    private static bool HasRightToLeft(string text)
    {
        foreach (char c in text)
        {
            if (c is (>= '֐' and <= 'ࣿ') or (>= 'יִ' and <= '﷿') or (>= 'ﹰ' and <= '﻿')
                or '‏' or '‫' or '‮' or '⁧'
                or '\uD802' or '\uD803' or '\uD83A' or '\uD83B')
                return true;
        }
        return false;
    }
}

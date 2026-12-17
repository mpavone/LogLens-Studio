using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary>Format Line panel of a tab (bound to its <see cref="DocumentViewModel"/>): the payload of the current line,
/// one virtualized row per formatted line, coloured with the theme's syntax brushes; Copy puts all the lines on the
/// clipboard, up to the app's clipboard limit (over it, the tab shows the copy-too-large notice).</summary>
public partial class FormatLinePanel : UserControl
{
    public FormatLinePanel()
    {
        InitializeComponent();
        LineList.ItemTemplate = new FuncDataTemplate<FormatLineRow>((_, _) =>
        {
            var block = new TextBlock();
            block.DataContextChanged += (_, _) => Fill(block);
            return block;
        });
        CopyButton.Click += OnCopyClick;
    }

    /// <summary>The font of the formatted lines (the text view's).</summary>
    public void ApplyFont(FontFamily family, double size)
    {
        LineList.FontFamily = family;
        LineList.FontSize = size;
    }

    /// <summary>Sets the runs of a row's text block: uncoloured gaps in the text brush, spans in their class's brush.</summary>
    private void Fill(TextBlock block)
    {
        var inlines = new InlineCollection();
        if (block.DataContext is FormatLineRow row)
        {
            var brushes = SyntaxBrushes.Resolve(this, block.Foreground ?? Brushes.Black);
            int at = 0;
            foreach (var span in row.Colors)
            {
                if (span.Start > at) inlines.Add(new Run(row.Text[at..span.Start]));
                inlines.Add(new Run(row.Text.Substring(span.Start, span.Length)) { Foreground = brushes[(int)span.Class] });
                at = span.Start + span.Length;
            }
            if (at < row.Text.Length) inlines.Add(new Run(row.Text[at..]));
        }
        block.Inlines = inlines;
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DocumentViewModel vm || !vm.FormatLine.CanCopy) return;
        if (!vm.FormatLine.FitsClipboard)
        {
            vm.OnCopyTooLarge();   // the clipboard limit of the text view's copy
            return;
        }
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(vm.FormatLine.CopyText);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"LogLens: copying the formatted line failed: {ex}");
        }
    }
}

using Avalonia.Controls;
using Avalonia.Media;
using LogLens.Gui.Help;

namespace LogLens.Gui.Views;

/// <summary>Help › Keyboard Shortcuts: <see cref="KeyboardShortcuts"/>, by group, with this platform's keys.</summary>
public partial class ShortcutsDialog : Window
{
    public ShortcutsDialog() : this(KeyboardShortcuts.ForPlatform(OperatingSystem.IsMacOS())) { }

    internal ShortcutsDialog(IReadOnlyList<Shortcut> shortcuts)
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
        Shortcuts = shortcuts;
        string? group = null;
        foreach (var s in shortcuts)
        {
            if (s.Group != group)
            {
                group = s.Group;
                AddRow(new TextBlock
                {
                    Text = group, FontWeight = FontWeight.SemiBold, FontSize = 15,
                    Margin = new(0, Table.RowDefinitions.Count == 0 ? 0 : 14, 0, 4),
                }, null);
            }
            AddRow(new TextBlock { Text = s.Action, TextWrapping = TextWrapping.Wrap, Margin = new(0, 2) },
                new SelectableTextBlock { Text = s.Keys, TextWrapping = TextWrapping.Wrap, Margin = new(0, 2) });
        }
    }

    internal IReadOnlyList<Shortcut> Shortcuts { get; }

    private void AddRow(Control left, Control? right)
    {
        int row = Table.RowDefinitions.Count;
        Table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        Avalonia.Controls.Grid.SetRow(left, row);
        if (right is null) Avalonia.Controls.Grid.SetColumnSpan(left, 3);
        Table.Children.Add(left);
        if (right is null) return;
        Avalonia.Controls.Grid.SetRow(right, row);
        Avalonia.Controls.Grid.SetColumn(right, 2);
        Table.Children.Add(right);
    }
}

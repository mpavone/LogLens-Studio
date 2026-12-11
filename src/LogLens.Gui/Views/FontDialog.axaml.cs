using Avalonia.Controls;
using Avalonia.Media;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary>Chooses the text font (View › Font…): an installed family or the default monospace list, and a size.
/// Closes with the <see cref="FontChoice"/>, or null when cancelled.</summary>
public partial class FontDialog : Window
{
    /// <summary>First entry of the family list: no family set (the default monospace list).</summary>
    public const string DefaultFamily = "(default monospace)";

    public FontDialog()
    {
        InitializeComponent();
        OkButton.Click += (_, _) => Close(Choice);
        CancelButton.Click += (_, _) => Close(null);
    }

    public FontDialog(FontChoice current) : this()
    {
        ArgumentNullException.ThrowIfNull(current);
        var families = FontManager.Current.SystemFonts.Select(f => f.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (current.Family is { } family && !families.Contains(family, StringComparer.OrdinalIgnoreCase)) families.Insert(0, family);
        families.Insert(0, DefaultFamily);
        FamilyBox.ItemsSource = families;
        FamilyBox.SelectedItem = current.Family is null
            ? DefaultFamily
            : families.First(f => string.Equals(f, current.Family, StringComparison.OrdinalIgnoreCase));
        SizeBox.Value = (decimal)Math.Clamp(current.Size, 6, 72);
    }

    /// <summary>The font chosen now.</summary>
    public FontChoice Choice
    {
        get
        {
            string? family = FamilyBox.SelectedItem as string;
            return new FontChoice(family is null or DefaultFamily ? null : family, (double)(SizeBox.Value ?? 13));
        }
    }
}

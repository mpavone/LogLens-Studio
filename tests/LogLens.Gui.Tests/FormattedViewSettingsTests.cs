using LogLens.Core.Settings;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using LogLens.Core.Formatting;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

public sealed class FormattedViewSettingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-fv-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string NewFile(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private MainWindowViewModel NewMain(AppSettings? initial = null)
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings"));
        var settings = initial ?? store.Load().Settings;
        return new MainWindowViewModel { Settings = settings, Store = store };
    }

    private static AppSettings Off => new() { FormattedView = new FormattedViewSettings { Enabled = false } };

    [Fact]
    public void Settings_RoundTrip()
    {
        var store = new SettingsStore(_dir);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            "{\"formattedView\":{\"enabled\":false,\"indent\":4,\"maxTempGiB\":2}}");
        var (s, warning) = store.Load();
        Assert.Null(warning);
        Assert.Equal(new FormattedViewSettings { Enabled = false, Indent = 4, MaxTempGiB = 2 }, s.FormattedView);
        store.Save(s);
        Assert.Equal(s.FormattedView, store.Load().Settings.FormattedView);
        Assert.Contains("\"formattedView\"", File.ReadAllText(Path.Combine(_dir, "settings.json")));
    }

    [Fact]
    public void Settings_MissingSection_Defaults_AndBadIndentFallsBack()
    {
        var store = new SettingsStore(_dir);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"tabWidth\":8}");
        Assert.Equal(new FormattedViewSettings { Enabled = true, Indent = 2, MaxTempGiB = 0 }, store.Load().Settings.FormattedView);

        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"formattedView\":{\"indent\":3}}");
        var (s, warning) = store.Load();
        Assert.Equal(2, s.FormattedView.Indent);
        Assert.Contains("indent", warning);
    }

    [Fact]
    public void FeatureOff_NoDetection_NoMenuItems() => HeadlessApp.RunAsync(async () =>
    {
        var main = NewMain(Off);
        var tab = await main.OpenFileAsync(NewFile("a.json", "{\"a\":1}\n"));
        await tab!.FormatReady;
        var window = new MainWindow { DataContext = main };
        window.Show();

        Assert.Null(tab.Format);
        Assert.Null(tab.Status.FormatLabel);
        foreach (var header in new[] { "Forma_tted View", "View A_s", "Format Li_ne", "Next _Format Error", "Save Formatted _As…", "_Reformat" })
            Assert.False(Item(window, header).IsVisible, header);
        Assert.True(Item(window, "Enable Formatted Vie_w").IsVisible);

        main.ToggleFormattedViewEnabledCommand.Execute(null);
        await tab.FormatReady;
        Assert.Equal("JSON", tab.Status.FormatLabel);
        Assert.True(Item(window, "Forma_tted View").IsVisible);
        main.ToggleFormattedViewEnabledCommand.Execute(null);
        Assert.Null(tab.Format);
        Assert.Null(tab.Status.FormatLabel);
        await main.SettingsSaved;
        Assert.False(new SettingsStore(Path.Combine(_dir, "settings")).Load().Settings.FormattedView.Enabled);
        window.Close();
        await main.CloseAllAsync();
    });

    private static MenuItem Item(Window window, string header) =>
        window.GetLogicalDescendants().OfType<MenuItem>().First(m => m.Header as string == header);

    [Fact]
    public void JsonFile_LabelJson_ToggleEnabled() => HeadlessApp.RunAsync(async () =>
    {
        var main = NewMain();
        var tab = await main.OpenFileAsync(NewFile("a.json", "{\"a\":1}\n"));
        await tab!.FormatReady;
        Assert.Equal(DocumentFormat.Json, tab.Format!.Format);
        Assert.Equal("JSON", tab.Status.FormatLabel);
        Assert.True(main.ToggleFormattedViewCommand.CanExecute(null));
        Assert.True(main.FormatLineCommand.CanExecute(null));
        Assert.False(main.ReformatCommand.CanExecute(null));
        await main.CloseAllAsync();
    });

    [Fact]
    public void TextFile_NoLabel_ToggleDisabled() => HeadlessApp.RunAsync(async () =>
    {
        var main = NewMain();
        var tab = await main.OpenFileAsync(NewFile("a.txt", "just some words\nmore words\n"));
        await tab!.FormatReady;
        Assert.Equal(DocumentFormat.Text, tab.Format!.Format);
        Assert.Null(tab.Status.FormatLabel);
        Assert.False(main.ToggleFormattedViewCommand.CanExecute(null));
        await main.CloseAllAsync();
    });

    [Fact]
    public void ViewAs_OverrideRemembered() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("a.txt", "just some words\nmore words\n");
        var main = NewMain();
        var tab = await main.OpenFileAsync(path);
        await tab!.FormatReady;

        main.ViewAsCommand.Execute(DocumentFormat.Csv);
        await tab.FormatReady;   // the dialect is detected on the thread pool
        Assert.Equal("CSV ,", tab.Status.FormatLabel);
        await main.SettingsSaved;
        Assert.Equal("Csv", main.Settings.FormatOverrides[path]);
        Assert.Equal("Csv", new SettingsStore(Path.Combine(_dir, "settings")).Load().Settings.FormatOverrides[path]);
        await main.CloseAllAsync();

        // Reopened: the override wins over detection.
        var again = NewMain();
        var tab2 = await again.OpenFileAsync(path);
        await tab2!.FormatReady;
        Assert.Equal("CSV ,", tab2.Status.FormatLabel);
        again.ViewAsCommand.Execute(DocumentFormat.Text);
        Assert.Null(tab2.Status.FormatLabel);
        Assert.Equal("Text", again.Settings.FormatOverrides[path]);
        await again.CloseAllAsync();
    });

    [Fact]
    public void Overrides_OfFilesNotInRecent_ArePruned() => HeadlessApp.RunAsync(async () =>
    {
        var main = NewMain(new AppSettings
        {
            FormatOverrides = new Dictionary<string, string> { ["/not/recent.txt"] = "Csv" },
        });
        string path = NewFile("a.txt", "words\n");
        var tab = await main.OpenFileAsync(path);
        await tab!.FormatReady;
        main.ViewAsCommand.Execute(DocumentFormat.Tsv);
        Assert.Equal([path], main.Settings.FormatOverrides.Keys.ToArray());
        await main.CloseAllAsync();
    });
}

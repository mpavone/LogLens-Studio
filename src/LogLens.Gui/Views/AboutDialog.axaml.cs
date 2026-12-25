using Avalonia.Controls;
using LogLens.Gui.Help;

namespace LogLens.Gui.Views;

/// <summary>Help › About LogLens Studio: the version, the copyright and the license; its buttons show the license
/// and the third-party notices shipped with the program (or, in a build from the source code, their pages online).</summary>
public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        NameText.Text = AppInfo.ProductName;
        VersionText.Text = $"Version {AppInfo.Version}";
        CopyrightText.Text = "Copyright (c) 2026 mpavone";
        SiteText.Text = AppInfo.RepositoryUrl;
        OkButton.Click += (_, _) => Close();
        LicenseButton.Click += async (_, _) => await ShowShippedAsync(AppInfo.LicenseFile, "License");
        NoticesButton.Click += async (_, _) => await ShowShippedAsync(AppInfo.NoticesFile, "Third-Party Notices");
    }

    private async Task ShowShippedAsync(string file, string title)
    {
        ErrorText.IsVisible = false;
        if (AppInfo.FindShippedFile(file) is { } path)
        {
            try
            {
                string text = await File.ReadAllTextAsync(path);
                await new TextFileDialog(title, text).ShowDialog(this);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable: the page online has the same text.
            }
        }
        string url = AppInfo.OnlineUrlOf(file);
        if (!await WindowDialogs.LaunchAsync(this, url)) ShowError($"Could not open {url}");
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }
}

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using ShutterstockUploader.Models;
using ShutterstockUploader.Services;

namespace ShutterstockUploader;

public partial class BrowserSyncWindow : Window
{
    private readonly LocalSyncServer _syncServer;
    private readonly DatabaseService _databaseService;
    private readonly string _userscriptPath;

    public bool ImportedData { get; private set; }

    public BrowserSyncWindow(
        LocalSyncServer syncServer,
        DatabaseService databaseService,
        Dictionary<string, int> latestCounts,
        int totalPortfolioItems)
    {
        InitializeComponent();
        _syncServer = syncServer;
        _databaseService = databaseService;

        // Locate userscript relative to workspace or app output
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "userscript", "shutterstock-sync.user.js")),
            Path.Combine(baseDir, "userscript", "shutterstock-sync.user.js"),
            @"d:\CSharpProject\ShutterstockUploader\userscript\shutterstock-sync.user.js"
        };
        _userscriptPath = candidates.FirstOrDefault(File.Exists) ?? candidates[^1];

        BridgeStatusText.Text = _syncServer.IsRunning
            ? "Ready — listening locally on 127.0.0.1:47821"
            : $"Not running ({_syncServer.LastError})";

        CountsLeftText.Text =
            $"Not submitted: {latestCounts.GetValueOrDefault("not_submitted")}\n" +
            $"Pending: {latestCounts.GetValueOrDefault("pending")}";
        CountsMidText.Text =
            $"Reviewed: {latestCounts.GetValueOrDefault("recently_reviewed")}\n" +
            $"Catalog: {latestCounts.GetValueOrDefault("catalog")}";
        LastSyncText.Text =
            $"Total saved: {totalPortfolioItems}\n" +
            $"Status file: latest_status.json";
    }

    private void CopyScript_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_userscriptPath))
        {
            MessageBox.Show(this, $"Userscript not found at:\n{_userscriptPath}", "Missing File",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Clipboard.SetText(File.ReadAllText(_userscriptPath));
        FeedbackText.Text = "Copied userscript to clipboard — paste it into Tampermonkey / Violentmonkey and save.";
    }

    private void OpenScriptFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(_userscriptPath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private void OpenPortfolio_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("https://submit.shutterstock.com/portfolio/not_submitted/photo")
        {
            UseShellExecute = true
        });
    }

    private async void ImportJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import Userscript Portfolio JSON",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var raw = await File.ReadAllTextAsync(dialog.FileName);
            var payload = JsonSerializer.Deserialize<PortfolioSyncPayload>(raw, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (payload is null)
            {
                MessageBox.Show(this, "Could not parse JSON file.", "Import Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var (upserted, _) = await _databaseService.SavePortfolioSyncAsync(payload);
            await _syncServer.WriteLatestStatusFileAsync();
            ImportedData = true;
            FeedbackText.Text = $"Imported {upserted} item(s) from {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Import failed:\n\n{ex.Message}", "Import Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}

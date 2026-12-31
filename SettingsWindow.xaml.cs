using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using ShutterstockUploader.Models;
using ShutterstockUploader.Services;

namespace ShutterstockUploader;

public partial class SettingsWindow : Window
{
    private readonly ConfigService _configService;
    private readonly EncryptedCredentialStore _credentialStore;
    private readonly DatabaseService _databaseService;
    private readonly FtpsService _ftpsService;
    private bool _isInitializing = true;
    private bool _syncingPassword;

    public AppConfig UpdatedConfig { get; private set; }
    public FtpCredentials? UpdatedCredentials { get; private set; }

    public SettingsWindow(
        AppConfig currentConfig,
        FtpCredentials? currentCredentials,
        ConfigService configService,
        EncryptedCredentialStore credentialStore,
        DatabaseService databaseService,
        FtpsService ftpsService)
    {
        InitializeComponent();

        _configService = configService;
        _credentialStore = credentialStore;
        _databaseService = databaseService;
        _ftpsService = ftpsService;

        UpdatedConfig = new AppConfig
        {
            BaseFolder = currentConfig.BaseFolder,
            UnprocessedFolder = currentConfig.UnprocessedFolder,
            CommercialFolder = currentConfig.CommercialFolder,
            EditorialFolder = currentConfig.EditorialFolder,
            ScrapFolder = currentConfig.ScrapFolder,
            FlaggedFolder = currentConfig.FlaggedFolder,
            PendingFolder = currentConfig.PendingFolder,
            CorrectionFolder = currentConfig.CorrectionFolder,
            DataLicensingFolder = currentConfig.DataLicensingFolder,
            AcceptedFolder = currentConfig.AcceptedFolder,
            RejectedFolder = currentConfig.RejectedFolder,
            MetadataFolder = currentConfig.MetadataFolder,
            UploadedFolder = currentConfig.UploadedFolder,
            UploadedCsvPath = currentConfig.UploadedCsvPath,
            AutoScanOnStartup = currentConfig.AutoScanOnStartup,
            HideAlreadyUploaded = currentConfig.HideAlreadyUploaded,
            MoveToUploadedAfterUpload = currentConfig.MoveToUploadedAfterUpload,
            AutoMoveByStatus = currentConfig.AutoMoveByStatus
        };

        BaseFolderBox.Text = currentConfig.BaseFolder;
        UnprocessedFolderBox.Text = currentConfig.UnprocessedFolder;
        CommercialFolderBox.Text = currentConfig.CommercialFolder;
        EditorialFolderBox.Text = currentConfig.EditorialFolder;
        ScrapFolderBox.Text = currentConfig.ScrapFolder;
        FlaggedFolderBox.Text = currentConfig.FlaggedFolder;
        PendingFolderBox.Text = currentConfig.PendingFolder;
        CorrectionFolderBox.Text = currentConfig.CorrectionFolder;
        DataLicensingFolderBox.Text = currentConfig.DataLicensingFolder;
        AcceptedFolderBox.Text = currentConfig.AcceptedFolder;
        RejectedFolderBox.Text = currentConfig.RejectedFolder;
        MetadataFolderBox.Text = currentConfig.MetadataFolder;
        UploadedFolderBox.Text = currentConfig.UploadedFolder;
        UploadedCsvBox.Text = currentConfig.UploadedCsvPath;
        AutoScanCheck.IsChecked = currentConfig.AutoScanOnStartup;
        HideUploadedCheck.IsChecked = currentConfig.HideAlreadyUploaded;
        MoveAfterUploadCheck.IsChecked = currentConfig.MoveToUploadedAfterUpload;

        var creds = currentCredentials ?? new FtpCredentials();
        HostBox.Text = creds.Host;
        PortBox.Text = creds.Port.ToString();
        RemoteDirBox.Text = creds.RemoteDirectory;
        UsernameBox.Text = creds.Username;
        PasswordInput.Password = creds.Password;
        ExplicitTlsCheck.IsChecked = creds.UseExplicitTls;
        TrustCertCheck.IsChecked = creds.TrustUnknownCertificate;

        CredentialStatusBadge.Text = _credentialStore.Exists ? "Encrypted File Saved" : "Not Saved Yet";
        ConfigPathText.Text = $"Config: {_configService.ConfigFilePath}";
        CredentialsPathText.Text = $"Credentials (DPAPI): {_credentialStore.CredentialsFilePath}";
        DatabasePathText.Text = $"SQLite DB: {_databaseService.DatabaseFilePath}";

        _isInitializing = false;
        UpdateResolvedPreviews();
    }

    private void PathInputs_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_isInitializing)
            UpdateResolvedPreviews();
    }

    private void UpdateResolvedPreviews()
    {
        var temp = new AppConfig
        {
            BaseFolder = BaseFolderBox.Text,
            UnprocessedFolder = UnprocessedFolderBox.Text,
            CommercialFolder = CommercialFolderBox.Text,
            EditorialFolder = EditorialFolderBox.Text,
            ScrapFolder = ScrapFolderBox.Text,
            FlaggedFolder = FlaggedFolderBox.Text,
            PendingFolder = PendingFolderBox.Text,
            CorrectionFolder = CorrectionFolderBox.Text,
            DataLicensingFolder = DataLicensingFolderBox.Text,
            AcceptedFolder = AcceptedFolderBox.Text,
            RejectedFolder = RejectedFolderBox.Text,
            MetadataFolder = MetadataFolderBox.Text
        };

        UnprocessedResolvedText.Text = $"{(Directory.Exists(temp.ResolvedUnprocessedPath) ? "✓" : "!")} {temp.ResolvedUnprocessedPath}";
        CommercialResolvedText.Text = $"{(Directory.Exists(temp.ResolvedCommercialPath) ? "✓" : "!")} {temp.ResolvedCommercialPath}";
        EditorialResolvedText.Text = $"{(Directory.Exists(temp.ResolvedEditorialPath) ? "✓" : "!")} {temp.ResolvedEditorialPath}";
        ScrapResolvedText.Text = $"{(Directory.Exists(temp.ResolvedScrapPath) ? "✓" : "!")} {temp.ResolvedScrapPath}";
        FlaggedResolvedText.Text = $"{(Directory.Exists(temp.ResolvedFlaggedPath) ? "✓" : "!")} {temp.ResolvedFlaggedPath}";
        PendingResolvedText.Text = $"{(Directory.Exists(temp.ResolvedPendingPath) ? "✓" : "!")} {temp.ResolvedPendingPath}";
        CorrectionResolvedText.Text = $"{(Directory.Exists(temp.ResolvedCorrectionPath) ? "✓" : "!")} {temp.ResolvedCorrectionPath}";
        DataLicensingResolvedText.Text = $"{(Directory.Exists(temp.ResolvedDataLicensingPath) ? "✓" : "!")} {temp.ResolvedDataLicensingPath}";
        AcceptedResolvedText.Text = $"{(Directory.Exists(temp.ResolvedAcceptedPath) ? "✓" : "!")} {temp.ResolvedAcceptedPath}";
        RejectedResolvedText.Text = $"{(Directory.Exists(temp.ResolvedRejectedPath) ? "✓" : "!")} {temp.ResolvedRejectedPath}";
        MetadataResolvedText.Text = $"{(Directory.Exists(temp.ResolvedMetadataPath) ? "✓" : "!")} {temp.ResolvedMetadataPath}";
    }

    private FtpCredentials ReadCredentialsFromUi()
    {
        var port = int.TryParse(PortBox.Text.Trim(), out var parsedPort) && parsedPort is > 0 and <= 65535
            ? parsedPort
            : 21;

        return new FtpCredentials
        {
            Host = HostBox.Text.Trim(),
            Port = port,
            RemoteDirectory = string.IsNullOrWhiteSpace(RemoteDirBox.Text) ? "/" : RemoteDirBox.Text.Trim(),
            Username = UsernameBox.Text.Trim(),
            Password = PasswordInput.Password,
            UseExplicitTls = ExplicitTlsCheck.IsChecked == true,
            TrustUnknownCertificate = TrustCertCheck.IsChecked == true
        };
    }

    private void BrowseBaseFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Base Stock Photos Folder");
        if (path is not null) BaseFolderBox.Text = path;
    }

    private void BrowseUnprocessedFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Unprocessed / Raw Folder");
        if (path is not null) UnprocessedFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowsePendingFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Pending Folder");
        if (path is not null) PendingFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseCorrectionFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Correction Folder");
        if (path is not null) CorrectionFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseDataLicensingFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Data Licensing Only Folder");
        if (path is not null) DataLicensingFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseCommercialFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Commercial Folder");
        if (path is not null) CommercialFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseEditorialFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Editorial Folder");
        if (path is not null) EditorialFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseScrapFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Scrap Folder");
        if (path is not null) ScrapFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseFlaggedFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Flagged Folder");
        if (path is not null) FlaggedFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseAcceptedFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Accepted Folder");
        if (path is not null) AcceptedFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseRejectedFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Rejected Folder");
        if (path is not null) RejectedFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseMetadataFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Metadata Folder");
        if (path is not null) MetadataFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseUploadedFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(BaseFolderBox.Text, "Select Uploaded Folder");
        if (path is not null) UploadedFolderBox.Text = MakeRelativeIfInsideBase(path);
    }

    private void BrowseUploadedCsv_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Uploaded CSV or Excel File",
            Filter = "CSV or Excel (*.csv;*.xlsx)|*.csv;*.xlsx|CSV files (*.csv)|*.csv|Excel files (*.xlsx)|*.xlsx|All files (*.*)|*.*",
            InitialDirectory = Directory.Exists(BaseFolderBox.Text) ? BaseFolderBox.Text : null
        };
        if (dialog.ShowDialog(this) == true)
            UploadedCsvBox.Text = MakeRelativeIfInsideBase(dialog.FileName);
    }

    private string MakeRelativeIfInsideBase(string selectedPath)
    {
        var baseFolder = BaseFolderBox.Text.Trim();
        if (!string.IsNullOrEmpty(baseFolder) && Directory.Exists(baseFolder))
        {
            try
            {
                var rel = Path.GetRelativePath(baseFolder, selectedPath);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                    return rel;
            }
            catch
            {
                // Fall back to full path
            }
        }
        return selectedPath;
    }

    private static string? PickFolder(string? initialPath, string title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            InitialDirectory = !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
                ? initialPath
                : null
        };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        var creds = ReadCredentialsFromUi();
        if (!creds.HasCredentials)
        {
            TestResultText.Foreground = Brushes.Crimson;
            TestResultText.Text = "Enter host, username, and password first.";
            return;
        }

        TestConnectionBtn.IsEnabled = false;
        TestResultText.Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128));
        TestResultText.Text = "Connecting via FTPS...";

        var (success, message) = await _ftpsService.TestConnectionAsync(creds);
        TestConnectionBtn.IsEnabled = true;

        TestResultText.Foreground = success
            ? new SolidColorBrush(Color.FromRgb(4, 120, 87))
            : Brushes.Crimson;
        TestResultText.Text = message;
    }

    private void DeleteCredentials_Click(object sender, RoutedEventArgs e)
    {
        _credentialStore.Delete();
        UsernameBox.Text = string.Empty;
        PasswordInput.Password = string.Empty;
        UpdatedCredentials = null;
        CredentialStatusBadge.Text = "Deleted";
        TestResultText.Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128));
        TestResultText.Text = "Saved encrypted credentials removed.";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var config = new AppConfig
        {
            BaseFolder = BaseFolderBox.Text.Trim(),
            UnprocessedFolder = UnprocessedFolderBox.Text.Trim(),
            CommercialFolder = CommercialFolderBox.Text.Trim(),
            EditorialFolder = EditorialFolderBox.Text.Trim(),
            ScrapFolder = ScrapFolderBox.Text.Trim(),
            FlaggedFolder = FlaggedFolderBox.Text.Trim(),
            PendingFolder = PendingFolderBox.Text.Trim(),
            CorrectionFolder = CorrectionFolderBox.Text.Trim(),
            DataLicensingFolder = DataLicensingFolderBox.Text.Trim(),
            AcceptedFolder = AcceptedFolderBox.Text.Trim(),
            RejectedFolder = RejectedFolderBox.Text.Trim(),
            MetadataFolder = MetadataFolderBox.Text.Trim(),
            UploadedFolder = UploadedFolderBox.Text.Trim(),
            UploadedCsvPath = UploadedCsvBox.Text.Trim(),
            AutoScanOnStartup = AutoScanCheck.IsChecked == true,
            HideAlreadyUploaded = HideUploadedCheck.IsChecked == true,
            MoveToUploadedAfterUpload = MoveAfterUploadCheck.IsChecked == true,
            AutoMoveByStatus = UpdatedConfig.AutoMoveByStatus
        };

        _configService.Save(config);
        config.EnsureAllFoldersExist();
        UpdatedConfig = config;

        var creds = ReadCredentialsFromUi();
        if (creds.HasCredentials)
        {
            _credentialStore.Save(creds);
            UpdatedCredentials = creds;
        }
        else
        {
            UpdatedCredentials = _credentialStore.Load();
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowPasswordToggle_Changed(object sender, RoutedEventArgs e)
    {
        var show = ShowPasswordToggle.IsChecked == true;
        ShowPasswordToggle.Content = show ? "\uED1A" : "\uE7B3";
        if (show)
        {
            _syncingPassword = true;
            PasswordVisibleBox.Text = PasswordInput.Password;
            _syncingPassword = false;
            PasswordInput.Visibility = Visibility.Collapsed;
            PasswordVisibleBox.Visibility = Visibility.Visible;
            PasswordVisibleBox.Focus();
            PasswordVisibleBox.CaretIndex = PasswordVisibleBox.Text.Length;
        }
        else
        {
            _syncingPassword = true;
            PasswordInput.Password = PasswordVisibleBox.Text;
            _syncingPassword = false;
            PasswordVisibleBox.Visibility = Visibility.Collapsed;
            PasswordInput.Visibility = Visibility.Visible;
            PasswordInput.Focus();
        }
    }

    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword || PasswordVisibleBox.Visibility != Visibility.Visible) return;
        _syncingPassword = true;
        PasswordVisibleBox.Text = PasswordInput.Password;
        _syncingPassword = false;
    }

    private void PasswordVisibleBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_syncingPassword) return;
        _syncingPassword = true;
        PasswordInput.Password = PasswordVisibleBox.Text;
        _syncingPassword = false;
    }
}

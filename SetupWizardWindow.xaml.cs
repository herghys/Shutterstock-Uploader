using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using ShutterstockUploader.Models;
using ShutterstockUploader.Services;

namespace ShutterstockUploader;

public partial class SetupWizardWindow : Window
{
    private readonly ConfigService _configService;
    private readonly EncryptedCredentialStore _credentialStore;
    private readonly FtpsService _ftpsService;
    private int _step = 1;
    private bool _syncingPassword;

    public AppConfig SavedConfig { get; private set; }
    public FtpCredentials? SavedCredentials { get; private set; }

    public SetupWizardWindow(
        AppConfig initialConfig,
        FtpCredentials? initialCredentials,
        ConfigService configService,
        EncryptedCredentialStore credentialStore,
        FtpsService ftpsService)
    {
        InitializeComponent();
        _configService = configService;
        _credentialStore = credentialStore;
        _ftpsService = ftpsService;
        SavedConfig = initialConfig;
        SavedCredentials = initialCredentials;

        BaseFolderBox.Text = initialConfig.BaseFolder;
        CommercialBox.Text = initialConfig.CommercialFolder;
        EditorialBox.Text = initialConfig.EditorialFolder;
        ScrapBox.Text = initialConfig.ScrapFolder;
        FlaggedBox.Text = initialConfig.FlaggedFolder;
        AcceptedBox.Text = initialConfig.AcceptedFolder;
        RejectedBox.Text = initialConfig.RejectedFolder;
        UploadedBox.Text = initialConfig.UploadedFolder;

        if (initialCredentials is not null)
        {
            HostBox.Text = initialCredentials.Host;
            PortBox.Text = initialCredentials.Port.ToString();
            UsernameBox.Text = initialCredentials.Username;
            PasswordInput.Password = initialCredentials.Password;
            TrustCertCheck.IsChecked = initialCredentials.TrustUnknownCertificate;
        }
    }

    private void BrowseBase_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Base Photos Folder",
            InitialDirectory = Directory.Exists(BaseFolderBox.Text) ? BaseFolderBox.Text : null
        };
        if (dialog.ShowDialog(this) == true)
            BaseFolderBox.Text = dialog.FolderName;
    }

    private void ShowStep(int step)
    {
        _step = step;
        Step1Panel.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        BackBtn.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        SkipBtn.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;

        if (step == 1)
        {
            StepTitleText.Text = "Photos Folder (1/2)";
            StepSubtitleText.Text = "Select your stock photos base folder and subfolders.";
            NextBtn.Content = "Next >";
        }
        else
        {
            StepTitleText.Text = "Shutterstock FTPS Login (2/2)";
            StepSubtitleText.Text = "Enter your contributor FTPS credentials.";
            NextBtn.Content = "Finish";
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => ShowStep(1);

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

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_step == 1)
        {
            if (string.IsNullOrWhiteSpace(BaseFolderBox.Text))
            {
                MessageBox.Show(this, "Please select your base photos folder.", "Folder Required",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            ShowStep(2);
            return;
        }

        SaveAndClose(includeLogin: true);
    }

    private void Finish_Click(object sender, RoutedEventArgs e)
    {
        SaveAndClose(includeLogin: false);
    }

    private void SaveAndClose(bool includeLogin)
    {
        var config = new AppConfig
        {
            BaseFolder = BaseFolderBox.Text.Trim(),
            CommercialFolder = string.IsNullOrWhiteSpace(CommercialBox.Text) ? "Commercial" : CommercialBox.Text.Trim(),
            EditorialFolder = string.IsNullOrWhiteSpace(EditorialBox.Text) ? "Editorial" : EditorialBox.Text.Trim(),
            ScrapFolder = string.IsNullOrWhiteSpace(ScrapBox.Text) ? "Scrap" : ScrapBox.Text.Trim(),
            FlaggedFolder = string.IsNullOrWhiteSpace(FlaggedBox.Text) ? "Flagged_" : FlaggedBox.Text.Trim(),
            AcceptedFolder = string.IsNullOrWhiteSpace(AcceptedBox.Text) ? "Accepted" : AcceptedBox.Text.Trim(),
            RejectedFolder = string.IsNullOrWhiteSpace(RejectedBox.Text) ? "Rejected" : RejectedBox.Text.Trim(),
            UploadedFolder = string.IsNullOrWhiteSpace(UploadedBox.Text) ? "Uploaded" : UploadedBox.Text.Trim(),
            UploadedCsvPath = SavedConfig.UploadedCsvPath,
            AutoScanOnStartup = true,
            HideAlreadyUploaded = SavedConfig.HideAlreadyUploaded,
            MoveToUploadedAfterUpload = SavedConfig.MoveToUploadedAfterUpload
        };

        _configService.Save(config);
        SavedConfig = config;

        if (includeLogin)
        {
            var creds = ReadCredentials();
            if (creds.HasCredentials)
            {
                _credentialStore.Save(creds);
                SavedCredentials = creds;
            }
        }

        DialogResult = true;
        Close();
    }

    private FtpCredentials ReadCredentials()
    {
        var port = int.TryParse(PortBox.Text.Trim(), out var parsed) && parsed is > 0 and <= 65535 ? parsed : 21;
        return new FtpCredentials
        {
            Host = string.IsNullOrWhiteSpace(HostBox.Text) ? "ftps.shutterstock.com" : HostBox.Text.Trim(),
            Port = port,
            Username = UsernameBox.Text.Trim(),
            Password = PasswordInput.Password,
            UseExplicitTls = true,
            TrustUnknownCertificate = TrustCertCheck.IsChecked == true,
            RemoteDirectory = "/"
        };
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        var creds = ReadCredentials();
        if (!creds.HasCredentials)
        {
            TestStatusText.Foreground = Brushes.Crimson;
            TestStatusText.Text = "Enter host, username, and password.";
            return;
        }

        TestBtn.IsEnabled = false;
        TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(95, 102, 114));
        TestStatusText.Text = "Connecting…";

        var (ok, msg) = await _ftpsService.TestConnectionAsync(creds);
        TestBtn.IsEnabled = true;
        TestStatusText.Foreground = ok
            ? new SolidColorBrush(Color.FromRgb(6, 118, 71))
            : Brushes.Crimson;
        TestStatusText.Text = msg;
    }
}

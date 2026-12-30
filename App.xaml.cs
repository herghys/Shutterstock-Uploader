using System.Windows;
using ShutterstockUploader.Services;

namespace ShutterstockUploader;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var splash = new SplashWindow();
        splash.Show();

        var configService = new ConfigService();
        var credentialStore = new EncryptedCredentialStore(configService.AppDataFolder);
        var databaseService = new DatabaseService(configService.AppDataFolder);
        var ftpsService = new FtpsService();

        splash.SetStatus("Initializing local database…");
        await databaseService.InitializeAsync();

        splash.SetStatus("Loading appconfig.json…");
        var isFirstRun = !configService.ConfigExists;
        var config = configService.Load();
        var credentials = credentialStore.Load();

        // Give splash a brief visible moment on fast machines
        await Task.Delay(350);
        splash.Close();

        if (isFirstRun || string.IsNullOrWhiteSpace(config.BaseFolder))
        {
            var wizard = new SetupWizardWindow(config, credentials, configService, credentialStore, ftpsService);
            var completed = wizard.ShowDialog();
            if (completed != true)
            {
                Shutdown();
                return;
            }
            config = wizard.SavedConfig;
            credentials = wizard.SavedCredentials;
        }

        var main = new MainWindow(configService, credentialStore, databaseService, ftpsService, config, credentials);
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();
    }
}

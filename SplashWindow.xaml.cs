using System.Windows;

namespace ShutterstockUploader;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
    }

    public void SetStatus(string text)
    {
        Dispatcher.Invoke(() => StatusLabel.Text = text);
    }
}

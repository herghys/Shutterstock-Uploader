using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using ShutterstockUploader.Models;

namespace ShutterstockUploader;

public partial class FullImageWindow : Window
{
    private readonly IReadOnlyList<MediaItem> _items;
    private int _currentIndex;
    private double _zoom = 1.0;
    private bool _isActualSize;
    private bool _isPanning;
    private Point _panStart;
    private double _origX;
    private double _origY;
    private int _pixelWidth;
    private int _pixelHeight;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp"
    };

    public FullImageWindow(IReadOnlyList<MediaItem> items, int startIndex)
    {
        InitializeComponent();
        _items = items;
        _currentIndex = Math.Clamp(startIndex, 0, Math.Max(0, items.Count - 1));
        LoadCurrentItem();
    }

    private MediaItem? CurrentItem =>
        _items.Count > 0 && _currentIndex >= 0 && _currentIndex < _items.Count
            ? _items[_currentIndex]
            : null;

    private void LoadCurrentItem()
    {
        var item = CurrentItem;
        if (item is null)
            return;

        ResetTransform();

        Title = $"{item.FileName} — Full Image ({_currentIndex + 1}/{_items.Count})";
        FileNameText.Text = item.FileName;
        PathText.Text = item.FullPath;

        PrevBtn.IsEnabled = _currentIndex > 0;
        NextBtn.IsEnabled = _currentIndex < _items.Count - 1;

        if (!File.Exists(item.FullPath) || !ImageExtensions.Contains(item.Extension))
        {
            FullImage.Source = null;
            FallbackText.Text = File.Exists(item.FullPath)
                ? $"Inline preview not supported for {item.Extension.ToUpperInvariant()} files. Click 'Open Externally'."
                : "File no longer exists on disk.";
            FallbackText.Visibility = Visibility.Visible;
            MetaText.Text = $"{item.Category}  •  {item.FileSizeDisplay}  •  {item.StatusLabel}";
            return;
        }

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.UriSource = new Uri(item.FullPath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();

            FullImage.Source = bitmap;
            FallbackText.Visibility = Visibility.Collapsed;

            _pixelWidth = bitmap.PixelWidth;
            _pixelHeight = bitmap.PixelHeight;
            var mp = (_pixelWidth * (double)_pixelHeight) / 1_000_000.0;

            MetaText.Text = $"{_pixelWidth} × {_pixelHeight} px ({mp:0.0} MP)  •  {item.FileSizeDisplay}  •  {item.Category}  •  {item.StatusLabel}  •  {_currentIndex + 1} / {_items.Count}";
        }
        catch (Exception ex)
        {
            FullImage.Source = null;
            FallbackText.Text = $"Could not load image: {ex.Message}";
            FallbackText.Visibility = Visibility.Visible;
            MetaText.Text = $"{item.Category}  •  {item.FileSizeDisplay}  •  {item.StatusLabel}";
        }
    }

    private void ResetTransform()
    {
        _zoom = 1.0;
        _isActualSize = false;
        ImgScale.ScaleX = 1.0;
        ImgScale.ScaleY = 1.0;
        ImgTranslate.X = 0;
        ImgTranslate.Y = 0;
        ZoomLabel.Text = "Fit";
    }

    private void ApplyZoom(double newZoom)
    {
        _zoom = Math.Clamp(newZoom, 0.25, 10.0);
        ImgScale.ScaleX = _zoom;
        ImgScale.ScaleY = _zoom;
        _isActualSize = false;
        ZoomLabel.Text = $"{_zoom * 100:0}%";
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ApplyZoom(_zoom * 1.25);

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        var next = _zoom / 1.25;
        if (next <= 1.05)
            ResetTransform();
        else
            ApplyZoom(next);
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => ResetTransform();

    private void ActualSize_Click(object sender, RoutedEventArgs e)
    {
        if (FullImage.ActualWidth <= 0 || _pixelWidth <= 0)
            return;

        var actualZoom = _pixelWidth / FullImage.ActualWidth;
        _zoom = Math.Clamp(actualZoom, 0.25, 10.0);
        ImgScale.ScaleX = _zoom;
        ImgScale.ScaleY = _zoom;
        ImgTranslate.X = 0;
        ImgTranslate.Y = 0;
        _isActualSize = true;
        ZoomLabel.Text = "100%";
    }

    private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var factor = e.Delta > 0 ? 1.18 : 1.0 / 1.18;
        var next = _zoom * factor;
        if (next <= 1.02 && e.Delta < 0)
            ResetTransform();
        else
            ApplyZoom(next);
        e.Handled = true;
    }

    private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            if (_isActualSize || _zoom > 1.05)
                ResetTransform();
            else
                ActualSize_Click(sender, e);
            return;
        }

        if (_zoom <= 1.02)
            return;

        _isPanning = true;
        _panStart = e.GetPosition(this);
        _origX = ImgTranslate.X;
        _origY = ImgTranslate.Y;
        ((UIElement)sender).CaptureMouse();
    }

    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning)
            return;

        var current = e.GetPosition(this);
        ImgTranslate.X = _origX + (current.X - _panStart.X);
        ImgTranslate.Y = _origY + (current.Y - _panStart.Y);
    }

    private void Viewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning)
            return;

        _isPanning = false;
        ((UIElement)sender).ReleaseMouseCapture();
    }

    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIndex <= 0) return;
        _currentIndex--;
        LoadCurrentItem();
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIndex >= _items.Count - 1) return;
        _currentIndex++;
        LoadCurrentItem();
    }

    private void OpenExplorer_Click(object sender, RoutedEventArgs e)
    {
        var item = CurrentItem;
        if (item is null || !File.Exists(item.FullPath)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"") { UseShellExecute = true });
    }

    private void OpenExternally_Click(object sender, RoutedEventArgs e)
    {
        var item = CurrentItem;
        if (item is null || !File.Exists(item.FullPath)) return;
        Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Left:
                Prev_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Right:
                Next_Click(sender, e);
                e.Handled = true;
                break;
        }
    }
}

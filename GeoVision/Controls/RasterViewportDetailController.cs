using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using GeoVision.Services;

namespace GeoVision.Controls;

/// <summary>One in-flight read per pane, latest-view wins, UI-thread-owned state.</summary>
public sealed class RasterViewportDetailController : IDisposable
{
    private readonly ScrollViewer _scroll;
    private readonly ScaleTransform _scale;
    private readonly Image _image;
    private readonly TextBlock _status;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource _lifetime = new();
    private RasterViewportSource? _source;
    private int _revision;
    private bool _busy, _disposed;
    public RasterViewportFrame? LastFrame { get; private set; }
    public bool IsBusy => _busy || _timer.IsEnabled;

    public RasterViewportDetailController(ScrollViewer scroll, ScaleTransform scale, Image image, TextBlock status)
    {
        _scroll = scroll; _scale = scale; _image = image; _status = status;
        _timer = new DispatcherTimer(DispatcherPriority.Background, scroll.Dispatcher) { Interval = TimeSpan.FromMilliseconds(80) };
        _timer.Tick += OnTimer;
        scroll.ScrollChanged += OnScroll;
        scroll.SizeChanged += OnSize;
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
    }

    public void SetSource(RasterViewportSource? source)
    {
        _lifetime.Cancel(); _lifetime.Dispose(); _lifetime = new CancellationTokenSource();
        _source = source; LastFrame = null; _image.Source = null;
        Refresh();
    }

    public void Refresh()
    {
        if (_disposed) return;
        _revision++;
        _timer.Stop(); _timer.Start();
    }
    private void OnScroll(object sender, ScrollChangedEventArgs e) => Refresh();
    private void OnSize(object sender, SizeChangedEventArgs e) => Refresh();

    private async void OnTimer(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (_disposed || _source == null || _busy) return;
        var source = _source;
        int revision = _revision;
        var token = _lifetime.Token;
        var dpi = VisualTreeHelper.GetDpi(_scroll);
        double zoom = _scale.ScaleX * source.PreviewWidth / source.RasterWidth;
        string percentage = $"{zoom:P0}";
        if (_scale.ScaleX * Math.Max(dpi.DpiScaleX, dpi.DpiScaleY) <= 1)
        {
            _image.Source = null; LastFrame = null;
            _status.Text = percentage + (source.PreviewWidth == source.RasterWidth && source.PreviewHeight == source.RasterHeight
                ? " · 原始像元" : " · 概览");
            return;
        }
        var window = source.Plan(_scroll.HorizontalOffset, _scroll.VerticalOffset,
            _scroll.ViewportWidth, _scroll.ViewportHeight, _scale.ScaleX, dpi.DpiScaleX, dpi.DpiScaleY);
        if (window == null) return;
        if (LastFrame?.Window == window)
        {
            _status.Text = percentage + (window.IsNative ? " · 原始像元" : " · 按需细节");
            return;
        }
        _status.Text = percentage + " · 读取细节…";
        _busy = true;
        try
        {
            var frame = await Task.Run(() => source.Read(window, token), token);
            if (_disposed || revision != _revision || !ReferenceEquals(source, _source) || token.IsCancellationRequested) return;
            Canvas.SetLeft(_image, window.X * (double)source.PreviewWidth / source.RasterWidth);
            Canvas.SetTop(_image, window.Y * (double)source.PreviewHeight / source.RasterHeight);
            _image.Width = window.Width * (double)source.PreviewWidth / source.RasterWidth;
            _image.Height = window.Height * (double)source.PreviewHeight / source.RasterHeight;
            _image.Source = frame.Bitmap; LastFrame = frame;
            _status.ToolTip = null;
            _status.Text = percentage + (window.IsNative ? " · 原始像元" : " · 按需细节");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed && revision == _revision)
            { _image.Source = null; LastFrame = null; _status.Text = percentage + " · 细节读取失败"; _status.ToolTip = ex.Message; }
        }
        finally
        {
            _busy = false;
            if (!_disposed && revision != _revision) { _timer.Stop(); _timer.Start(); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _revision++; _timer.Stop(); _lifetime.Cancel();
        _scroll.ScrollChanged -= OnScroll; _scroll.SizeChanged -= OnSize; _timer.Tick -= OnTimer;
        _image.Source = null; LastFrame = null; _source = null;
        _lifetime.Dispose();
    }
}

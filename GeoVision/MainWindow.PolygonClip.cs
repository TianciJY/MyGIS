using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using GeoVision.Helpers;
using GeoVision.Services;
using Mapsui;
using Mapsui.Extensions;

namespace GeoVision;

public partial class MainWindow
{
    private readonly PolygonClipDraft _polygonDraft = new();
    private Dialogs.RasterClipRequest? _polygonRequest;
    private string? _polygonCrs;
    private bool _polygonClosed;
    private Point? _polygonHover;
    private MPoint? _polygonPanAnchor;

    private void BeginPolygonClip(Dialogs.RasterClipRequest request)
    {
        try
        {
            using var source = OSGeo.GDAL.Gdal.Open(request.RasterPath, OSGeo.GDAL.Access.GA_ReadOnly)
                ?? throw new InvalidDataException("无法读取输入影像。");
            if (string.IsNullOrWhiteSpace(source.GetProjection()))
                throw new InvalidDataException("所选影像缺少地图坐标系。请先完成地理定位或 RPC 正射，再使用地图自绘裁剪。");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "影像裁剪"); return; }
        string? crs = _mapCrs ?? GetFirstKnownLayerCrs();
        if (!SpatialReferenceHelper.TryParse(crs ?? "", out var details, out _) || details == null)
        {
            MessageBox.Show(this, "自绘多边形需要明确的地图坐标系。请先完成影像地理定位或 RPC 正射后再裁剪。", "影像裁剪");
            return;
        }
        OnPanClick(this, new RoutedEventArgs());
        CancelRectangleClip();
        if (GpuRasterMap.IsSwipeActive) StopRasterSwipe();
        CancelPolygonClip();
        _polygonRequest = request; _polygonCrs = details.CanonicalInput;
        PolygonClipCanvas.Visibility = Visibility.Visible;
        PolygonClipCanvas.Focusable = true; PolygonClipCanvas.Focus();
        RenderPolygonClip();
    }

    private void CancelPolygonClip()
    {
        _polygonRequest = null; _polygonCrs = null; _polygonClosed = false;
        _polygonDraft.Clear(); _polygonHover = null; _polygonPanAnchor = null;
        if (PolygonClipCanvas == null) return;
        if (PolygonClipCanvas.IsMouseCaptured) PolygonClipCanvas.ReleaseMouseCapture();
        PolygonClipCanvas.Cursor = Cursors.Cross;
        PolygonClipCanvas.Visibility = Visibility.Collapsed;
        PolygonClipVertices.Children.Clear(); PolygonClipShape.Points.Clear(); PolygonClipLine.Points.Clear();
    }

    private MPoint PolygonScreenToWorld(Point point)
        => GpuRasterMap.HasVisibleContent ? GpuRasterMap.ScreenToWorld(point.X, point.Y)
            : MapControl.Map!.Navigator.Viewport.ScreenToWorld(point.X, point.Y);

    private Point PolygonWorldToScreen(MPoint point)
    {
        var screen = MapControl.Map!.Navigator.Viewport.WorldToScreen(point);
        return new Point(screen.X, screen.Y);
    }

    private bool IsPolygonUi(object source)
    {
        for (DependencyObject? current = source as DependencyObject; current != null;)
        {
            if (current is ButtonBase or Thumb || ReferenceEquals(current, PolygonClipActions)) return true;
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private void OnPolygonMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_polygonRequest == null || IsPolygonUi(e.OriginalSource)) return;
        Point point = e.GetPosition(PolygonClipCanvas);
        PolygonClipCanvas.Focus();
        if (e.ChangedButton == MouseButton.Middle)
        {
            _polygonPanAnchor = PolygonScreenToWorld(point);
            PolygonClipCanvas.CaptureMouse(); PolygonClipCanvas.Cursor = Cursors.ScrollAll;
        }
        else if (e.ChangedButton == MouseButton.Right || (e.ChangedButton == MouseButton.Left && e.ClickCount > 1))
            FinishPolygonClip();
        else if (e.ChangedButton == MouseButton.Left && !_polygonClosed)
            AddPolygonVertex(point);
        e.Handled = true;
    }

    private void AddPolygonVertex(Point point)
    {
        if (_polygonRequest == null || _polygonClosed) return;
        if (_polygonDraft.Vertices.Count >= 3 &&
            (point - PolygonWorldToScreen(_polygonDraft.Vertices[0])).Length <= 9)
            FinishPolygonClip();
        else
        {
            _polygonDraft.Add(PolygonScreenToWorld(point)); _polygonHover = point;
            RenderPolygonClip();
        }
    }

    private void OnPolygonMouseMove(object sender, MouseEventArgs e)
    {
        if (_polygonRequest == null || IsPolygonUi(e.OriginalSource)) return;
        Point point = e.GetPosition(PolygonClipCanvas);
        if (_polygonPanAnchor is { } anchor && e.MiddleButton == MouseButtonState.Pressed)
        {
            var now = PolygonScreenToWorld(point);
            var view = MapControl.Map!.Navigator.Viewport;
            NavigateMainMapTo(new MPoint(view.CenterX + anchor.X - now.X, view.CenterY + anchor.Y - now.Y));
        }
        _polygonHover = point; RenderPolygonClip(); e.Handled = true;
    }

    private void OnPolygonMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _polygonPanAnchor == null) return;
        _polygonPanAnchor = null; PolygonClipCanvas.ReleaseMouseCapture(); PolygonClipCanvas.Cursor = Cursors.Cross;
        e.Handled = true;
    }
    private void OnPolygonLostCapture(object sender, MouseEventArgs e)
    { _polygonPanAnchor = null; PolygonClipCanvas.Cursor = Cursors.Cross; }

    private void OnPolygonMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_polygonRequest == null || IsPolygonUi(e.OriginalSource)) return;
        Point point = e.GetPosition(PolygonClipCanvas);
        double factor = Math.Clamp(Math.Pow(1.25, -e.Delta / 120d), 0.1, 10);
        if (GpuRasterMap.HasVisibleContent) GpuRasterMap.ZoomAt(point, factor);
        else if (MapControl.Map is { } map)
            map.Navigator.ZoomTo(map.Navigator.Viewport.Resolution * factor,
                new Mapsui.Manipulations.ScreenPosition(point.X, point.Y), 0);
        e.Handled = true;
    }

    private void OnPolygonFinish(object sender, RoutedEventArgs e) => FinishPolygonClip();
    private void FinishPolygonClip()
    {
        if (_polygonRequest == null || _polygonClosed) return;
        if (!_polygonDraft.TryBuild(out _, out string error))
        { PolygonClipStatus.Text = error; PolygonClipStatus.Foreground = Brushes.Firebrick; return; }
        _polygonClosed = true; _polygonHover = null; RenderPolygonClip();
    }
    private void OnPolygonUndo(object sender, RoutedEventArgs e)
    { _polygonDraft.Undo(); _polygonClosed = false; RenderPolygonClip(); }
    private void OnPolygonCancel(object sender, RoutedEventArgs e) => CancelPolygonClip();

    private async void OnPolygonConfirm(object sender, RoutedEventArgs e)
    {
        if (_polygonRequest == null || !_polygonClosed) return;
        if (!_polygonDraft.TryBuild(out _, out string error))
        { PolygonClipStatus.Text = error; return; }
        var prepared = PreparePolygonClip();
        await ExecuteRasterClipAsync(prepared.Request, null, prepared.Payload);
    }

    private (Dialogs.RasterClipRequest Request, string Payload) PreparePolygonClip()
    {
        if (_polygonRequest == null || !_polygonClosed) throw new InvalidOperationException("请先闭合有效多边形。");
        var request = _polygonRequest;
        string payload = _polygonDraft.BuildCutline(_polygonCrs);
        CancelPolygonClip();
        return (request, payload);
    }

    private void OnPolygonCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RenderPolygonClip();

    private void RenderPolygonClip()
    {
        if (_polygonRequest == null || MapControl.Map == null) return;
        var points = _polygonDraft.Vertices.Select(PolygonWorldToScreen).ToArray();
        PolygonClipShape.Points = new PointCollection(points);
        PolygonClipShape.Visibility = points.Length >= 3 ? Visibility.Visible : Visibility.Collapsed;
        PolygonClipLine.Points = new PointCollection(_polygonClosed || _polygonHover == null ? points : points.Append(_polygonHover.Value));
        PolygonClipLine.Visibility = _polygonClosed ? Visibility.Collapsed : Visibility.Visible;
        bool valid = _polygonDraft.TryBuild(out _, out string error);
        PolygonConfirmButton.IsEnabled = _polygonClosed && valid;
        PolygonClipStatus.Foreground = _polygonClosed && !valid ? Brushes.Firebrick : Brushes.DarkSlateBlue;
        PolygonClipStatus.Text = _polygonClosed
            ? valid ? $"已闭合，{points.Length} 个顶点。可拖动白色顶点调整，确认后才会写出结果。" : error
            : $"自绘多边形：{points.Length} 个顶点。左键加点，双击/右键/Enter 闭合；Backspace 撤销，Esc 取消。中键平移，滚轮缩放。";
        bool handlesChanged = PolygonClipVertices.Children.Count != points.Length ||
            (_polygonClosed && PolygonClipVertices.Children.OfType<Thumb>().Count() != points.Length) ||
            (!_polygonClosed && PolygonClipVertices.Children.OfType<Thumb>().Any());
        if (handlesChanged)
        {
            PolygonClipVertices.Children.Clear();
            for (int i = 0; i < points.Length; i++)
            {
                FrameworkElement handle;
                if (_polygonClosed)
                {
                    var thumb = new Thumb { Width = 10, Height = 10, Background = Brushes.White, BorderBrush = Brushes.RoyalBlue,
                        BorderThickness = new Thickness(2), Cursor = Cursors.SizeAll, Tag = i };
                    thumb.DragDelta += OnPolygonVertexDragged;
                    handle = thumb;
                }
                else handle = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Brushes.White,
                    Stroke = Brushes.RoyalBlue, StrokeThickness = 2, IsHitTestVisible = false };
                PolygonClipVertices.Children.Add(handle);
            }
        }
        for (int i = 0; i < points.Length; i++)
        {
            var handle = (FrameworkElement)PolygonClipVertices.Children[i];
            Canvas.SetLeft(handle, points[i].X - handle.Width / 2); Canvas.SetTop(handle, points[i].Y - handle.Height / 2);
        }
    }

    private void OnPolygonVertexDragged(object sender, DragDeltaEventArgs e)
    {
        if (_polygonRequest == null || sender is not Thumb { Tag: int index }) return;
        Point screen = PolygonWorldToScreen(_polygonDraft.Vertices[index]);
        _polygonDraft.Move(index, PolygonScreenToWorld(new Point(screen.X + e.HorizontalChange, screen.Y + e.VerticalChange)));
        RenderPolygonClip();
    }
}

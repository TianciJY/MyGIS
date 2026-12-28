using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GeoVision.Services;
using Microsoft.Win32;
using OSGeo.GDAL;
using GeoVision.Controls;
using RasterPreview = GeoVision.Services.RasterViewportSource;

namespace GeoVision.Dialogs
{
    public partial class MultiTemporalRegistrationDialog : Window
    {
        private RasterPreview? _moving;
        private RasterPreview? _reference;
        private bool _capturing;
        private PendingPoint? _pendingMovingPoint;
        private RegistrationFitResult? _fit;
        private bool _suppressPointChanges;
        private readonly RasterViewportDetailController _movingDetails;
        private readonly RasterViewportDetailController _referenceDetails;
        private readonly CancellationTokenSource _loadCancellation = new();
        private bool _closed;
        private Point? _zoomAnchor;
        private ScrollViewer? _panning;
        private ViewportDragGesture? _dragGesture;
        private MouseButton _gestureButton;
        private Point _gestureImagePoint;
        private bool _gestureCapturing;

        public ObservableCollection<RegistrationControlPoint> ControlPoints { get; } = [];
        public MultiTemporalRegistrationRequest? Request { get; private set; }

        public MultiTemporalRegistrationDialog(IReadOnlyList<RasterLayerInfo> rasterLayers)
        {
            InitializeComponent();
            _movingDetails = new(MovingScroll, MovingScale, MovingDetailImage, MovingDetailStatus);
            _referenceDetails = new(ReferenceScroll, ReferenceScale, ReferenceDetailImage, ReferenceDetailStatus);
            Closed += (_, _) =>
            {
                _closed = true; _loadCancellation.Cancel();
                _movingDetails.Dispose(); _referenceDetails.Dispose();
                ResetViewportGesture();
            };
            Deactivated += (_, _) => ResetViewportGesture();
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape && _panning != null) { ResetViewportGesture(); e.Handled = true; }
            };
            RefreshViewportCursors();
            DataContext = this;
            foreach (RasterLayerInfo layer in rasterLayers)
            {
                MovingPathBox.Items.Add(layer);
                ReferencePathBox.Items.Add(layer);
            }

            if (rasterLayers.Count > 0)
            {
                MovingPathBox.SelectedIndex = 0;
                MovingPathBox.Text = rasterLayers[0].FilePath;
            }
            if (rasterLayers.Count > 1)
            {
                ReferencePathBox.SelectedIndex = 1;
                ReferencePathBox.Text = rasterLayers[1].FilePath;
            }
        }

        private void OnMovingPathSelected(object? sender, EventArgs e)
        {
            if (MovingPathBox.SelectedItem is RasterLayerInfo info)
                MovingPathBox.Text = info.FilePath;
        }

        private void OnReferencePathSelected(object? sender, EventArgs e)
        {
            if (ReferencePathBox.SelectedItem is RasterLayerInfo info)
                ReferencePathBox.Text = info.FilePath;
        }

        private void OnBrowseMoving(object sender, RoutedEventArgs e)
        {
            string? path = BrowseRaster("选择待配准的时相影像");
            if (path != null)
                MovingPathBox.Text = path;
        }

        private void OnBrowseReference(object sender, RoutedEventArgs e)
        {
            string? path = BrowseRaster("选择基准时相影像");
            if (path != null)
                ReferencePathBox.Text = path;
        }

        private static string? BrowseRaster(string title)
        {
            var dialog = new OpenFileDialog
            {
                Title = title,
                Filter = "栅格影像|*.tif;*.tiff;*.img;*.jp2;*.vrt|所有文件|*.*"
            };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        private async void OnLoadImages(object sender, RoutedEventArgs e)
        {
            string movingPath = MovingPathBox.Text.Trim();
            string referencePath = ReferencePathBox.Text.Trim();
            if (!File.Exists(movingPath) || !File.Exists(referencePath))
            {
                MessageBox.Show(this, "请选择有效的待配准影像和基准影像。", "多时相影像配准",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.Equals(Path.GetFullPath(movingPath), Path.GetFullPath(referencePath),
                    StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "待配准影像与基准影像不能是同一个文件。", "多时相影像配准",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                ResetViewportGesture();
                LoadButton.IsEnabled = false;
                AddPointButton.IsEnabled = false; RunButton.IsEnabled = false;
                _capturing = false; AddPointButton.Content = "采集控制点"; RefreshViewportCursors();
                LoadButton.Content = "正在加载…";
                CaptureStatusText.Text = "正在生成概览；放大后将按需读取原始像元…";
                var movingTask = Task.Run(() => LoadPreview(movingPath, _loadCancellation.Token));
                var referenceTask = Task.Run(() => LoadPreview(referencePath, _loadCancellation.Token));
                RasterPreview[] previews = await Task.WhenAll(movingTask, referenceTask);
                if (_closed) return;
                _moving = previews[0];
                _reference = previews[1];
                ApplyPreview(_moving, MovingImage, MovingSurface, MovingOverlay);
                ApplyPreview(_reference, ReferenceImage, ReferenceSurface, ReferenceOverlay);
                _movingDetails.SetSource(_moving); _referenceDetails.SetSource(_reference);
                FitView(true); FitView(false);

                ClearPoints();
                AddPointButton.IsEnabled = true;
                CaptureStatusText.Text = "左键/中键拖动，滚轮以鼠标位置缩放。采集模式：单击选点、拖动平移。1:1 为原始像元级。";
                UpdateCrsWarning();
                UpdateDefaultOutputPath();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (_closed) return;
                MessageBox.Show(this, $"加载影像失败：\n{ex.Message}", "多时相影像配准",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                CaptureStatusText.Text = "影像加载失败，请检查文件格式与访问权限。";
            }
            finally
            {
                if (!_closed)
                {
                    LoadButton.Content = "加载双视图";
                    LoadButton.IsEnabled = true;
                    AddPointButton.IsEnabled = _moving != null && _reference != null;
                    RunButton.IsEnabled = true;
                }
            }
        }

        private static RasterPreview LoadPreview(string path, CancellationToken token = default)
            => RasterViewportSource.Open(path, token);

        private static void ApplyPreview(
            RasterPreview preview, Image image, FrameworkElement surface, Canvas overlay)
        {
            image.Source = preview.Bitmap;
            image.Width = preview.PreviewWidth;
            image.Height = preview.PreviewHeight;
            surface.Width = preview.PreviewWidth;
            surface.Height = preview.PreviewHeight;
            overlay.Width = preview.PreviewWidth;
            overlay.Height = preview.PreviewHeight;
        }

        private void UpdateCrsWarning()
        {
            if (_moving == null || _reference == null)
                return;
            string movingCrs = NormalizeWkt(_moving.Projection);
            string referenceCrs = NormalizeWkt(_reference.Projection);
            if (string.IsNullOrWhiteSpace(movingCrs) || string.IsNullOrWhiteSpace(referenceCrs))
                CrsWarningText.Text = "注意：至少一幅影像未定义坐标系";
            else if (!string.Equals(movingCrs, referenceCrs, StringComparison.OrdinalIgnoreCase))
                CrsWarningText.Text = "注意：两幅影像坐标系不同，建议使用仿射模型并检查残差";
            else
                CrsWarningText.Text = string.Empty;
        }

        private static string NormalizeWkt(string value)
            => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));

        private void OnTogglePointCapture(object sender, RoutedEventArgs e)
        {
            ResetViewportGesture();
            _capturing = !_capturing;
            RefreshViewportCursors();
            AddPointButton.Content = _capturing ? "停止采集" : "采集控制点";
            CaptureStatusText.Text = _capturing
                ? "左侧单击地物点，再到右侧单击同名点；左键拖动只平移，不加点。"
                : "控制点采集已暂停。左键拖动平移，滚轮缩放。";
            if (!_capturing)
                CancelPendingPoint();
        }

        private void CaptureMovingPoint(Point position)
        {
            if (!_capturing || _moving == null)
                return;
            if (!IsInside(position, _moving))
                return;
            _pendingMovingPoint = CreatePendingPoint(position, _moving);
            RedrawMarkers();
            CaptureStatusText.Text = "左侧点已记录；请在右侧基准影像点击同一地物位置。";
        }

        private void CaptureReferencePoint(Point position)
        {
            if (!_capturing || _reference == null)
                return;
            if (_pendingMovingPoint == null)
            {
                CaptureStatusText.Text = "请先在左侧待配准影像点击对应地物点。";
                return;
            }
            if (!IsInside(position, _reference))
                return;
            PendingPoint referencePoint = CreatePendingPoint(position, _reference);
            var point = new RegistrationControlPoint(
                ControlPoints.Count + 1,
                _pendingMovingPoint.PixelX, _pendingMovingPoint.PixelY,
                _pendingMovingPoint.MapX, _pendingMovingPoint.MapY,
                referencePoint.PixelX, referencePoint.PixelY,
                referencePoint.MapX, referencePoint.MapY);
            point.PropertyChanged += OnControlPointChanged;
            ControlPoints.Add(point);
            _pendingMovingPoint = null;
            RenumberPoints();
            Recalculate(showErrors: false);
            RedrawMarkers();
            CaptureStatusText.Text = $"已添加第 {ControlPoints.Count} 组控制点；请继续在左侧选取下一点。";
        }

        private static bool IsInside(Point p, RasterPreview preview)
            => p.X >= 0 && p.Y >= 0 && p.X < preview.PreviewWidth && p.Y < preview.PreviewHeight;

        private static PendingPoint CreatePendingPoint(Point p, RasterPreview preview)
        {
            double pixelX = p.X * preview.RasterWidth / preview.PreviewWidth;
            double pixelY = p.Y * preview.RasterHeight / preview.PreviewHeight;
            double mapX = preview.GeoTransform[0]
                          + pixelX * preview.GeoTransform[1]
                          + pixelY * preview.GeoTransform[2];
            double mapY = preview.GeoTransform[3]
                          + pixelX * preview.GeoTransform[4]
                          + pixelY * preview.GeoTransform[5];
            return new PendingPoint(pixelX, pixelY, mapX, mapY);
        }

        private void OnCancelPendingPoint(object sender, RoutedEventArgs e) => CancelPendingPoint();

        private void CancelPendingPoint()
        {
            _pendingMovingPoint = null;
            RedrawMarkers();
            if (_capturing)
                CaptureStatusText.Text = "待选点已清除；请在左侧待配准影像重新点击。";
        }

        private void OnDeleteSelected(object sender, RoutedEventArgs e)
        {
            var selected = ControlPointGrid.SelectedItems.Cast<RegistrationControlPoint>().ToArray();
            foreach (RegistrationControlPoint point in selected)
            {
                point.PropertyChanged -= OnControlPointChanged;
                ControlPoints.Remove(point);
            }
            RenumberPoints();
            Recalculate(showErrors: false);
            RedrawMarkers();
        }

        private void OnClearAll(object sender, RoutedEventArgs e) => ClearPoints();

        private void ClearPoints()
        {
            foreach (RegistrationControlPoint point in ControlPoints)
                point.PropertyChanged -= OnControlPointChanged;
            ControlPoints.Clear();
            _pendingMovingPoint = null;
            _fit = null;
            FitInfoText.Text = "尚未计算";
            RedrawMarkers();
        }

        private void RenumberPoints()
        {
            for (int i = 0; i < ControlPoints.Count; i++)
                ControlPoints[i].Index = i + 1;
        }

        private void OnControlPointChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!_suppressPointChanges && e.PropertyName == nameof(RegistrationControlPoint.IsEnabled))
                Dispatcher.BeginInvoke(() =>
                {
                    Recalculate(showErrors: false);
                    RedrawMarkers();
                });
        }

        private void OnModelChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FitInfoText != null)
                Recalculate(showErrors: false);
        }

        private void OnRecalculate(object sender, RoutedEventArgs e) => Recalculate(showErrors: true);

        private bool Recalculate(bool showErrors)
        {
            if (_moving == null)
                return false;
            RegistrationTransformModel model = SelectedModel();
            RegistrationControlPoint[] enabled = ControlPoints.Where(p => p.IsEnabled).ToArray();
            int minimum = MultiTemporalRegistrationMath.MinimumPointCount(model);
            if (enabled.Length < minimum)
            {
                _fit = null;
                FitInfoText.Text = $"{MultiTemporalRegistrationMath.ModelName(model)}模型需要至少 {minimum} 组有效控制点；当前 {enabled.Length} 组。";
                SetResiduals(null, enabled);
                return false;
            }

            try
            {
                RegistrationTiePoint[] tiePoints = enabled.Select(p => new RegistrationTiePoint(
                    p.MovingX, p.MovingY, p.ReferenceX, p.ReferenceY)).ToArray();
                _fit = MultiTemporalRegistrationMath.Fit(model, tiePoints, _moving.GeoTransform);
                SetResiduals(_fit.Residuals, enabled);
                FitInfoText.Text =
                    $"有效点：{enabled.Length}　RMSE：{_fit.Rmse:F3} {CoordinateUnitLabel()}\n" +
                    $"X′={_fit.A:F8}X + {_fit.B:F8}Y + {_fit.Tx:F3}\n" +
                    $"Y′={_fit.C:F8}X + {_fit.D:F8}Y + {_fit.Ty:F3}";
                return true;
            }
            catch (Exception ex)
            {
                _fit = null;
                FitInfoText.Text = ex.Message;
                SetResiduals(null, enabled);
                if (showErrors)
                    MessageBox.Show(this, ex.Message, "控制点计算", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        private void SetResiduals(
            IReadOnlyList<(double Dx, double Dy, double Distance)>? residuals,
            IReadOnlyList<RegistrationControlPoint> enabled)
        {
            _suppressPointChanges = true;
            try
            {
                foreach (RegistrationControlPoint point in ControlPoints)
                    point.Residual = double.NaN;
                if (residuals != null)
                {
                    for (int i = 0; i < enabled.Count; i++)
                    {
                        enabled[i].ResidualX = residuals[i].Dx;
                        enabled[i].ResidualY = residuals[i].Dy;
                        enabled[i].Residual = residuals[i].Distance;
                    }
                }
            }
            finally
            {
                _suppressPointChanges = false;
            }
        }

        private string CoordinateUnitLabel()
            => _reference?.Projection.Contains("UNIT[\"metre\"", StringComparison.OrdinalIgnoreCase) == true
                || _reference?.Projection.Contains("UNIT[\"meter\"", StringComparison.OrdinalIgnoreCase) == true
                ? "m"
                : "坐标单位";

        private RegistrationTransformModel SelectedModel()
        {
            string tag = (ModelBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Translation";
            return Enum.TryParse(tag, out RegistrationTransformModel model)
                ? model
                : RegistrationTransformModel.Translation;
        }

        private void RedrawMarkers()
        {
            if (MovingOverlay == null || ReferenceOverlay == null)
                return;
            MovingOverlay.Children.Clear();
            ReferenceOverlay.Children.Clear();
            if (_moving != null && _reference != null)
            {
                foreach (RegistrationControlPoint point in ControlPoints)
                {
                    Brush color = point.IsEnabled ? Brushes.Red : Brushes.Gray;
                    AddMarker(MovingOverlay,
                        point.MovingPixelX * _moving.PreviewWidth / _moving.RasterWidth,
                        point.MovingPixelY * _moving.PreviewHeight / _moving.RasterHeight,
                        point.Index.ToString(), color);
                    AddMarker(ReferenceOverlay,
                        point.ReferencePixelX * _reference.PreviewWidth / _reference.RasterWidth,
                        point.ReferencePixelY * _reference.PreviewHeight / _reference.RasterHeight,
                        point.Index.ToString(), color);
                }
                if (_pendingMovingPoint != null)
                {
                    AddMarker(MovingOverlay,
                        _pendingMovingPoint.PixelX * _moving.PreviewWidth / _moving.RasterWidth,
                        _pendingMovingPoint.PixelY * _moving.PreviewHeight / _moving.RasterHeight,
                        "?", Brushes.Orange);
                }
            }
        }

        private void AddMarker(Canvas canvas, double x, double y, string label, Brush brush)
        {
            double inverseScale = 1 / (ReferenceEquals(canvas, MovingOverlay) ? MovingScale.ScaleX : ReferenceScale.ScaleX);
            double radius = 4.5 * inverseScale;
            double crossHalfLength = 7.5 * inverseScale;
            var ellipse = new System.Windows.Shapes.Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Stroke = brush,
                StrokeThickness = 1.4 * inverseScale,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ellipse, x - radius);
            Canvas.SetTop(ellipse, y - radius);
            canvas.Children.Add(ellipse);
            var horizontal = new System.Windows.Shapes.Line
            {
                X1 = x - crossHalfLength, X2 = x + crossHalfLength, Y1 = y, Y2 = y,
                Stroke = brush, StrokeThickness = 1.2 * inverseScale, IsHitTestVisible = false
            };
            var vertical = new System.Windows.Shapes.Line
            {
                X1 = x, X2 = x, Y1 = y - crossHalfLength, Y2 = y + crossHalfLength,
                Stroke = brush, StrokeThickness = 1.2 * inverseScale, IsHitTestVisible = false
            };
            canvas.Children.Add(horizontal);
            canvas.Children.Add(vertical);
            var text = new TextBlock
            {
                Text = label,
                Foreground = Brushes.White,
                Background = brush,
                FontWeight = FontWeights.Bold,
                FontSize = 10 * inverseScale,
                Padding = new Thickness(1.5 * inverseScale, 0, 1.5 * inverseScale, 0),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(text, x + 5.5 * inverseScale);
            Canvas.SetTop(text, y - 13 * inverseScale);
            canvas.Children.Add(text);
        }

        private void OnMovingZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
            => ChangeZoom(true, e.NewValue);

        private void OnReferenceZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
            => ChangeZoom(false, e.NewValue);

        private void ChangeZoom(bool moving, double exponent)
        {
            var preview = moving ? _moving : _reference;
            if (preview == null || _closed) return;
            var scroll = moving ? MovingScroll : ReferenceScroll;
            var scale = moving ? MovingScale : ReferenceScale;
            var anchor = _zoomAnchor ?? new Point(scroll.ViewportWidth / 2, scroll.ViewportHeight / 2);
            double localX = (scroll.HorizontalOffset + anchor.X) / scale.ScaleX;
            double localY = (scroll.VerticalOffset + anchor.Y) / scale.ScaleY;
            double next = Math.Pow(2, exponent) * preview.RasterWidth / preview.PreviewWidth;
            scale.ScaleX = scale.ScaleY = next;
            scroll.UpdateLayout();
            scroll.ScrollToHorizontalOffset(localX * next - anchor.X);
            scroll.ScrollToVerticalOffset(localY * next - anchor.Y);
            (moving ? _movingDetails : _referenceDetails)?.Refresh();
            RedrawMarkers();
        }

        private void FitView(bool moving)
        {
            var preview = moving ? _moving : _reference;
            if (preview == null) return;
            var scroll = moving ? MovingScroll : ReferenceScroll;
            double zoom = Math.Min(Math.Max(100, scroll.ViewportWidth) / preview.RasterWidth,
                Math.Max(100, scroll.ViewportHeight) / preview.RasterHeight) * 0.97;
            var slider = moving ? MovingZoomSlider : ReferenceZoomSlider;
            slider.Value = Math.Clamp(Math.Log2(zoom), slider.Minimum, slider.Maximum);
            ChangeZoom(moving, slider.Value);
            scroll.ScrollToHorizontalOffset(0); scroll.ScrollToVerticalOffset(0);
        }
        private void OnMovingFit(object sender, RoutedEventArgs e) => FitView(true);
        private void OnReferenceFit(object sender, RoutedEventArgs e) => FitView(false);
        private void OnMovingNative(object sender, RoutedEventArgs e) => MovingZoomSlider.Value = 0;
        private void OnReferenceNative(object sender, RoutedEventArgs e) => ReferenceZoomSlider.Value = 0;

        private void OnViewportWheel(object sender, MouseWheelEventArgs e)
        {
            var scroll = (ScrollViewer)sender;
            if (IsScrollBarSource(e.OriginalSource) || !HasViewportImage(scroll) || e.Delta == 0) return;
            ZoomViewport(scroll, e.Delta, e.GetPosition(scroll));
            e.Handled = true;
        }

        private void ZoomViewport(ScrollViewer scroll, int delta, Point position)
        {
            ResetViewportGesture();
            var slider = ReferenceEquals(scroll, MovingScroll) ? MovingZoomSlider : ReferenceZoomSlider;
            _zoomAnchor = position;
            try { slider.Value = Math.Clamp(slider.Value + delta / 120d * 0.4, slider.Minimum, slider.Maximum); }
            finally { _zoomAnchor = null; }
        }
        private void OnViewportMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton is not (MouseButton.Left or MouseButton.Middle) || IsScrollBarSource(e.OriginalSource)) return;
            var scroll = (ScrollViewer)sender;
            Point position = e.GetPosition(scroll);
            if (!HasViewportImage(scroll) || !IsInViewport(scroll, position)) return;
            var overlay = ReferenceEquals(scroll, MovingScroll) ? MovingOverlay : ReferenceOverlay;
            BeginViewportGesture(scroll, e.ChangedButton, position, e.GetPosition(overlay), captureMouse: true);
            e.Handled = true;
        }
        private void OnViewportMouseMove(object sender, MouseEventArgs e)
        {
            if (_panning == null) return;
            bool held = _gestureButton == MouseButton.Left ? e.LeftButton == MouseButtonState.Pressed : e.MiddleButton == MouseButtonState.Pressed;
            if (!held) { ResetViewportGesture(); return; }
            UpdateViewportGesture(e.GetPosition(_panning)); e.Handled = true;
        }
        private void OnViewportMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_panning == null || e.ChangedButton != _gestureButton) return;
            EndViewportGesture(e.GetPosition(_panning)); e.Handled = true;
        }

        private bool HasViewportImage(ScrollViewer scroll)
            => !_closed && LoadButton.IsEnabled && (ReferenceEquals(scroll, MovingScroll) ? _moving != null : _reference != null);

        private static bool IsInViewport(ScrollViewer scroll, Point point)
            => point.X >= 0 && point.Y >= 0 && point.X < scroll.ViewportWidth && point.Y < scroll.ViewportHeight;

        private static bool IsScrollBarSource(object source)
        {
            for (DependencyObject? current = source as DependencyObject; current != null;)
            {
                if (current is System.Windows.Controls.Primitives.ScrollBar) return true;
                current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        private void BeginViewportGesture(ScrollViewer scroll, MouseButton button, Point position,
            Point imagePoint, bool captureMouse)
        {
            ResetViewportGesture();
            _panning = scroll; _gestureButton = button; _gestureImagePoint = imagePoint; _gestureCapturing = _capturing;
            _dragGesture = new ViewportDragGesture(position, scroll.HorizontalOffset, scroll.VerticalOffset,
                SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);
            if (captureMouse && !scroll.CaptureMouse()) ResetViewportGesture();
        }

        private void UpdateViewportGesture(Point position)
        {
            if (_panning == null || _dragGesture == null) return;
            var offset = _dragGesture.Move(position);
            if (!_dragGesture.HasDragged) return;
            _panning.Cursor = Cursors.ScrollAll;
            _panning.ScrollToHorizontalOffset(offset.Horizontal);
            _panning.ScrollToVerticalOffset(offset.Vertical);
        }

        private void EndViewportGesture(Point position)
        {
            if (_panning == null || _dragGesture == null) return;
            UpdateViewportGesture(position);
            var scroll = _panning;
            bool pick = _gestureButton == MouseButton.Left && !_dragGesture.HasDragged &&
                _gestureCapturing && _capturing && IsInViewport(scroll, position);
            var imagePoint = _gestureImagePoint;
            ResetViewportGesture();
            if (!pick) return;
            if (ReferenceEquals(scroll, MovingScroll)) CaptureMovingPoint(imagePoint);
            else CaptureReferencePoint(imagePoint);
        }

        private void ResetViewportGesture()
        {
            var scroll = _panning;
            _panning = null; _dragGesture = null;
            if (scroll?.IsMouseCaptured == true) scroll.ReleaseMouseCapture();
            RefreshViewportCursors();
        }
        private void OnViewportLostMouseCapture(object sender, MouseEventArgs e)
        {
            if (ReferenceEquals(sender, _panning) && _panning?.IsMouseCaptured != true) ResetViewportGesture();
        }
        private void RefreshViewportCursors()
        {
            if (MovingScroll != null) MovingScroll.Cursor = _capturing ? Cursors.Cross : Cursors.Hand;
            if (ReferenceScroll != null) ReferenceScroll.Cursor = _capturing ? Cursors.Cross : Cursors.Hand;
        }

        private void OnOutputModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ResamplingBox != null)
                ResamplingBox.IsEnabled = SelectedOutputMode() == RegistrationOutputMode.ResampleToReferenceGrid;
        }

        private RegistrationOutputMode SelectedOutputMode()
        {
            string tag = (OutputModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "GeoreferenceOnly";
            return Enum.TryParse(tag, out RegistrationOutputMode mode)
                ? mode
                : RegistrationOutputMode.GeoreferenceOnly;
        }

        private void OnBrowseOutput(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = "保存多时相配准结果",
                Filter = "GeoTIFF|*.tif;*.tiff",
                DefaultExt = ".tif",
                AddExtension = true,
                FileName = Path.GetFileName(OutputPathBox.Text)
            };
            if (dialog.ShowDialog() == true)
                OutputPathBox.Text = dialog.FileName;
        }

        private void UpdateDefaultOutputPath()
        {
            if (_moving == null)
                return;
            string directory = Path.GetDirectoryName(_moving.Path) ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(_moving.Path);
            OutputPathBox.Text = Path.Combine(directory, $"{name}_multitemporal_registered.tif");
        }

        private void OnRun(object sender, RoutedEventArgs e)
        {
            if (_moving == null || _reference == null)
            {
                MessageBox.Show(this, "请先加载待配准影像和基准影像。", "多时相影像配准",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            bool pathsMatch;
            try
            {
                pathsMatch = string.Equals(Path.GetFullPath(MovingPathBox.Text.Trim()), _moving.Path, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Path.GetFullPath(ReferencePathBox.Text.Trim()), _reference.Path, StringComparison.OrdinalIgnoreCase);
            }
            catch { pathsMatch = false; }
            if (!pathsMatch)
            {
                MessageBox.Show(this, "输入路径已更改，请重新加载双视图并采集控制点。", "多时相影像配准");
                return;
            }
            if (!Recalculate(showErrors: true) || _fit == null)
                return;

            string output = OutputPathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(output))
            {
                MessageBox.Show(this, "请选择输出文件。", "多时相影像配准",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string movingFullPath = Path.GetFullPath(_moving.Path);
            string referenceFullPath = Path.GetFullPath(_reference.Path);
            string outputFullPath = Path.GetFullPath(output);
            if (string.Equals(movingFullPath, outputFullPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(referenceFullPath, outputFullPath, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "输出文件不能覆盖输入影像，请使用新的文件名。", "多时相影像配准",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (File.Exists(outputFullPath) && MessageBox.Show(this,
                    "输出文件已存在，是否覆盖？", "多时相影像配准",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            string resampling = (ResamplingBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "bilinear";
            Request = new MultiTemporalRegistrationRequest(
                _moving.Path, _reference.Path, outputFullPath,
                (double[])_fit.GeoTransform.Clone(), SelectedOutputMode(),
                resampling, LoadResultBox.IsChecked == true);
            DialogResult = true;
        }

        private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

        private sealed record PendingPoint(
            double PixelX,
            double PixelY,
            double MapX,
            double MapY);
    }

    public sealed class RegistrationControlPoint : INotifyPropertyChanged
    {
        private int _index;
        private bool _isEnabled = true;
        private double _residual = double.NaN;
        private double _residualX;
        private double _residualY;

        public RegistrationControlPoint(
            int index,
            double movingPixelX, double movingPixelY,
            double movingX, double movingY,
            double referencePixelX, double referencePixelY,
            double referenceX, double referenceY)
        {
            _index = index;
            MovingPixelX = movingPixelX;
            MovingPixelY = movingPixelY;
            MovingX = movingX;
            MovingY = movingY;
            ReferencePixelX = referencePixelX;
            ReferencePixelY = referencePixelY;
            ReferenceX = referenceX;
            ReferenceY = referenceY;
        }

        public int Index { get => _index; set => Set(ref _index, value); }
        public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }
        public double MovingPixelX { get; }
        public double MovingPixelY { get; }
        public double MovingX { get; }
        public double MovingY { get; }
        public double ReferencePixelX { get; }
        public double ReferencePixelY { get; }
        public double ReferenceX { get; }
        public double ReferenceY { get; }
        public double ResidualX { get => _residualX; set => Set(ref _residualX, value); }
        public double ResidualY { get => _residualY; set => Set(ref _residualY, value); }
        public double Residual { get => _residual; set => Set(ref _residual, value); }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}

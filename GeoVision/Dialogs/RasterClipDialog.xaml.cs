using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace GeoVision.Dialogs
{
    public enum RasterClipMode
    {
        CurrentView,
        Rectangle,
        VectorBoundary,
        Polygon,
        RasterBoundary
    }

    public sealed record VectorClipLayerInfo(string Name, string FilePath, string? Crs);

    public sealed record RasterClipRequest(
        string RasterPath,
        string OutputPath,
        RasterClipMode Mode,
        string? VectorPath,
        bool LoadResult,
        string? ReferenceRasterPath = null,
        bool ReferenceValidOnly = false);

    public partial class RasterClipDialog : Window
    {
        public RasterClipRequest? Request { get; private set; }

        public RasterClipDialog(
            IReadOnlyList<RasterLayerInfo> rasterLayers,
            IReadOnlyList<VectorClipLayerInfo> vectorLayers)
        {
            InitializeComponent();
            RasterCombo.ItemsSource = rasterLayers;
            VectorCombo.ItemsSource = vectorLayers;
            ReferenceRasterCombo.ItemsSource = rasterLayers;
            if (rasterLayers.Count > 0)
                RasterCombo.SelectedIndex = 0;
            if (vectorLayers.Count > 0)
                VectorCombo.SelectedIndex = 0;
            if (rasterLayers.Count > 1)
                ReferenceRasterCombo.SelectedIndex = 1;
            UpdateModeHint();
        }

        private RasterClipMode SelectedMode
        {
            get
            {
                if (ModeCombo.SelectedItem is ComboBoxItem item &&
                    Enum.TryParse<RasterClipMode>(item.Tag?.ToString(), out var mode))
                {
                    return mode;
                }

                return RasterClipMode.CurrentView;
            }
        }

        private void OnModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (VectorRow == null)
                return;
            VectorRow.Visibility = SelectedMode == RasterClipMode.VectorBoundary
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (ReferenceRow != null)
                ReferenceRow.Visibility = SelectedMode == RasterClipMode.RasterBoundary
                    ? Visibility.Visible : Visibility.Collapsed;
            UpdateModeHint();
        }

        private void UpdateModeHint()
        {
            if (ModeHint == null || RunClipButton == null) return;
            RunClipButton.Content = SelectedMode == RasterClipMode.Polygon ? "开始绘制" : "开始裁剪";
            ModeHint.Text = SelectedMode == RasterClipMode.Polygon
                ? "在地图上左键逐点绘制，双击/右键/Enter 闭合；Backspace 撤销，Esc 取消。闭合后可拖动顶点，点击“确认裁剪”输出。边界外设为无效区域，不改变原图。"
                : SelectedMode == RasterClipMode.RasterBoundary
                ? "按参考栅格外边界与输入影像的重叠范围裁剪，支持旋转和不同坐标系。勾选有效区域后排除参考栅格的无效像元（未标记的黑色不排除，处理较慢）。保留输入影像的坐标系、分辨率和像元网格，不进行配准。"
                : "裁剪会另存为 GeoTIFF，原始影像不变；多边形或矢量边界外的像元设为无效区域。";
        }

        private void OnRasterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (RasterCombo.SelectedItem is not RasterLayerInfo raster ||
                !string.IsNullOrWhiteSpace(OutputBox.Text))
            {
                return;
            }

            string directory = Path.GetDirectoryName(raster.FilePath) ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(raster.FilePath);
            OutputBox.Text = Path.Combine(directory, $"{name}_clip.tif");
        }

        private void OnBrowseOutput(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = "保存裁剪结果",
                Filter = "GeoTIFF|*.tif;*.tiff",
                DefaultExt = ".tif",
                FileName = Path.GetFileName(OutputBox.Text)
            };
            if (dialog.ShowDialog() == true)
                OutputBox.Text = dialog.FileName;
        }

        private void OnBrowseReference(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择用于确定裁剪边界的参考栅格",
                Filter = "栅格影像|*.tif;*.tiff;*.vrt;*.img;*.jp2;*.dem;*.asc|所有文件|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == true)
            {
                ReferenceRasterCombo.SelectedIndex = -1;
                ReferenceRasterCombo.Text = dialog.FileName;
            }
        }

        // Both the editable path and loaded-layer selection resolve through one path.
        private string GetReferenceRasterPath()
        {
            string path = ReferenceRasterCombo.Text.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("请选择参考栅格文件。");
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) throw new FileNotFoundException("参考栅格文件不存在。", path);
            return path;
        }

        private void OnRunClick(object sender, RoutedEventArgs e)
        {
            if (RasterCombo.SelectedItem is not RasterLayerInfo raster)
            {
                MessageBox.Show(this, "请选择输入影像。", "影像裁剪",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string output = OutputBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(output))
            {
                MessageBox.Show(this, "请选择输出文件。", "影像裁剪",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try { output = Path.GetFullPath(output); }
            catch (Exception ex) { MessageBox.Show(this, $"输出路径无效：{ex.Message}", "影像裁剪"); return; }
            if (string.IsNullOrWhiteSpace(Path.GetExtension(output)))
                output += ".tif";
            if (Path.GetExtension(output).ToLowerInvariant() is not (".tif" or ".tiff"))
            { MessageBox.Show(this, "输出文件必须是 .tif 或 .tiff。", "影像裁剪"); return; }
            if (string.Equals(Path.GetFullPath(raster.FilePath), output,
                    StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "输出文件不能覆盖输入影像。", "影像裁剪",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string? referenceRasterPath = null;
            if (SelectedMode == RasterClipMode.RasterBoundary)
            {
                try { referenceRasterPath = GetReferenceRasterPath(); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "影像裁剪"); return; }
                if (string.Equals(referenceRasterPath, output, StringComparison.OrdinalIgnoreCase))
                { MessageBox.Show(this, "输出文件不能覆盖参考栅格。", "影像裁剪"); return; }
            }
            if (File.Exists(output) && MessageBox.Show(this,
                    "输出文件已经存在，是否覆盖？", "影像裁剪",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            string? vectorPath = null;
            if (SelectedMode == RasterClipMode.VectorBoundary)
            {
                if (VectorCombo.SelectedItem is not VectorClipLayerInfo vector)
                {
                    MessageBox.Show(this, "请先加载并选择一个矢量边界图层。", "影像裁剪",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                vectorPath = vector.FilePath;
            }

            Request = new RasterClipRequest(
                raster.FilePath,
                output,
                SelectedMode,
                vectorPath,
                LoadResultBox.IsChecked == true,
                referenceRasterPath,
                ReferenceValidOnlyBox.IsChecked == true);
            DialogResult = true;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}

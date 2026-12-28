using System.Windows;
using System.Windows.Controls;
using GeoVision.Helpers;
using Microsoft.Win32;

namespace GeoVision.Dialogs
{
    public sealed record VectorLayerInfo(string Name, string FilePath, string Crs);

    public partial class VectorReprojectionDialog : Window
    {
        private string? _autoOutputPath;
        public Services.VectorReprojectionRequest? Request { get; private set; }

        public VectorReprojectionDialog(IReadOnlyList<VectorLayerInfo> layers)
        {
            InitializeComponent();
            TargetCrsBox.Text = "EPSG:4326";
            foreach (var layer in layers) InputBox.Items.Add(layer);
            if (layers.Count > 0)
            {
                InputBox.SelectedIndex = 0;
                InputBox.Text = layers[0].FilePath;
                TargetCrsBox.Text = "EPSG:4326";
                RefreshInfo();
            }
        }

        private void OnInputChanged(object sender, SelectionChangedEventArgs e)
        {
            if (InputBox.SelectedItem is VectorLayerInfo info)
            {
                InputBox.Text = info.FilePath;
                if (string.IsNullOrWhiteSpace(TargetCrsBox.Text) || TargetCrsBox.Text == info.Crs)
                    TargetCrsBox.Text = "EPSG:4326";
                UpdateOutputPath();
            }
            RefreshInfo();
        }

        private void OnBrowseInput(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择矢量文件",
                Filter = "矢量文件|*.shp;*.geojson;*.json;*.gpkg;*.kml|所有文件|*.*"
            };
            if (dialog.ShowDialog(this) == true)
            {
                InputBox.Text = dialog.FileName;
                UpdateOutputPath();
                RefreshInfo();
            }
        }

        private void OnSelectCrs(object sender, RoutedEventArgs e)
        {
            var picker = new CoordinateSystemPickerDialog(TargetCrsBox.Text) { Owner = this };
            if (picker.ShowDialog() == true && !string.IsNullOrWhiteSpace(picker.SelectedCrs))
            {
                TargetCrsBox.Text = picker.SelectedCrs;
                UpdateOutputPath();
            }
        }

        private void OnBrowseOutput(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = "保存重投影矢量",
                Filter = "GeoJSON|*.geojson|GeoPackage|*.gpkg",
                FilterIndex = SelectedExtension == ".gpkg" ? 2 : 1,
                DefaultExt = SelectedExtension,
                AddExtension = true,
                FileName = System.IO.Path.GetFileName(OutputBox.Text)
            };
            if (dialog.ShowDialog(this) == true) { OutputBox.Text = dialog.FileName; _autoOutputPath = null; }
        }

        private string SelectedExtension => (FormatBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? ".geojson";
        private void OnFormatChanged(object sender, SelectionChangedEventArgs e)
        {
            if (OutputBox == null) return;
            if (!string.IsNullOrWhiteSpace(OutputBox.Text))
            {
                _autoOutputPath = System.IO.Path.ChangeExtension(OutputBox.Text, SelectedExtension);
                OutputBox.Text = _autoOutputPath;
            }
            else UpdateOutputPath();
        }
        private void OnInputLostFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        { RefreshInfo(); UpdateOutputPath(); }

        private void RefreshInfo()
        {
            if (InfoText == null) return;
            try
            {
                string input = InputBox.Text.Trim();
                bool kmlInput = System.IO.Path.GetExtension(input).Equals(".kml", StringComparison.OrdinalIgnoreCase);
                using var kmlLock = kmlInput ? new System.IO.FileStream(input, System.IO.FileMode.Open,
                    System.IO.FileAccess.Read, System.IO.FileShare.Read) : null;
                if (kmlInput) Services.KmlReader.Validate(input);
                using var kmlOptions = kmlInput ? new Services.KmlReader.ReadOptions() : null;
                using var dataset = OSGeo.OGR.Ogr.Open(input, 0);
                if (dataset == null) { InfoText.Text = "请选择有效的矢量文件。"; return; }
                using var layer = dataset.GetLayerByIndex(0);
                using var srs = layer?.GetSpatialRef();
                InfoText.Text = $"源坐标系：{srs?.GetName() ?? "未定义"}；图层数：{dataset.GetLayerCount()}（此工具处理单图层）";
            }
            catch { InfoText.Text = "无法读取输入矢量的坐标系。"; }
        }

        private void UpdateOutputPath()
        {
            string input = InputBox.Text.Trim();
            if (!System.IO.File.Exists(input)) return;
            if (!string.IsNullOrWhiteSpace(OutputBox.Text) && OutputBox.Text != _autoOutputPath) return;
            string directory = System.IO.Path.GetDirectoryName(input) ?? Environment.CurrentDirectory;
            string name = System.IO.Path.GetFileNameWithoutExtension(input);
            _autoOutputPath = System.IO.Path.Combine(directory, $"{name}_reprojected{SelectedExtension}");
            OutputBox.Text = _autoOutputPath;
        }

        private void OnRunClick(object sender, RoutedEventArgs e)
        {
            string input = InputBox.Text.Trim();
            string target = SpatialReferenceHelper.NormalizeInput(TargetCrsBox.Text);
            string output = OutputBox.Text.Trim();
            if (!System.IO.File.Exists(input))
            {
                MessageBox.Show(this, "输入矢量文件不存在。", "矢量重投影", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!SpatialReferenceHelper.TryParse(target, out _, out string error))
            {
                MessageBox.Show(this, error, "目标坐标系无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(output))
            {
                MessageBox.Show(this, "请选择输出矢量文件。", "矢量重投影", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try { output = System.IO.Path.GetFullPath(output); }
            catch (Exception ex) { MessageBox.Show(this, $"输出路径无效：{ex.Message}", "矢量重投影"); return; }
            if (string.IsNullOrWhiteSpace(System.IO.Path.GetExtension(output))) output += SelectedExtension;
            string extension = System.IO.Path.GetExtension(output).ToLowerInvariant();
            if (extension is not (".geojson" or ".json" or ".gpkg"))
            {
                MessageBox.Show(this, "输出扩展名必须为 .geojson、.json 或 .gpkg。", "矢量重投影");
                return;
            }
            if (extension != ".gpkg" && !SpatialReferenceHelper.AreSame(target, "EPSG:4326") &&
                MessageBox.Show(this, "非 WGS84 的 GeoJSON 将使用旧版 CRS 扩展，部分软件可能忽略其坐标系。建议选择 GeoPackage。仍要输出 GeoJSON 吗？",
                    "GeoJSON 兼容性", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            if (string.Equals(System.IO.Path.GetFullPath(input), output, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "输出文件不能覆盖输入矢量。", "矢量重投影", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (System.IO.File.Exists(output) && MessageBox.Show(this, "输出文件已经存在，是否覆盖？",
                "矢量重投影", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            Request = new Services.VectorReprojectionRequest(input, output, target);
            DialogResult = true;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}

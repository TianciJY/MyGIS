using System.Windows;

namespace GeoVision.Dialogs
{
    public enum CrsMismatchAction
    {
        Reproject,
        Continue,
        Cancel
    }

    public partial class CrsMismatchDialog : Window
    {
        public CrsMismatchAction Action { get; private set; } = CrsMismatchAction.Cancel;

        public CrsMismatchDialog(
            string fileName,
            string mapCrsName,
            string layerCrsName,
            bool canReproject,
            bool isRaster = true)
        {
            InitializeComponent();
            MessageText.Text =
                $"图层“{fileName}”的坐标系与当前地图不一致。\n\n" +
                $"当前地图：{mapCrsName}\n" +
                $"当前图层：{layerCrsName}";
            ReprojectButton.IsEnabled = canReproject;
            ReprojectionHint.Text = (isRaster
                ? "按当前地图坐标系按需显示，只保存小型 VRT 引用，不生成全幅 TIFF，原始影像不会修改。完整导出请使用“工具 → 坐标系统 → 投影转换”。"
                : "立即重投影会生成用于当前地图的 GeoJSON 副本，保留矢量属性，原始文件不会被修改。") +
                "\n按原坐标加载不会自动转换，图层位置可能不正确。";
            if (!canReproject)
            {
                ReprojectButton.ToolTip = "无法读取数据源或解析目标坐标系，请检查文件和地图坐标系。";
                ReprojectButton.Content = "无法重投影";
            }
        }

        private void OnReprojectClick(object sender, RoutedEventArgs e)
        {
            if (!ReprojectButton.IsEnabled)
                return;
            Action = CrsMismatchAction.Reproject;
            DialogResult = true;
        }

        private void OnContinueClick(object sender, RoutedEventArgs e)
        {
            Action = CrsMismatchAction.Continue;
            DialogResult = true;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            Action = CrsMismatchAction.Cancel;
            DialogResult = false;
        }
    }
}

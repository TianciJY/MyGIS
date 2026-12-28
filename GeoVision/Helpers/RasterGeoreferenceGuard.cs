using System.IO;
using OSGeo.GDAL;

namespace GeoVision.Helpers;

public static class RasterGeoreferenceGuard
{
    public static bool IsPixelGrid(Dataset dataset)
    {
        var gt = new double[6];
        dataset.GetGeoTransform(gt);
        return Math.Abs(gt[0]) < 1e-6 && Math.Abs(gt[3]) < 1e-6 &&
            Math.Abs(gt[1] - 1) < 1e-9 && Math.Abs(Math.Abs(gt[5]) - 1) < 1e-9 &&
            Math.Abs(gt[2]) < 1e-12 && Math.Abs(gt[4]) < 1e-12;
    }

    public static void ValidateDefinition(Dataset dataset)
    {
        if (IsPixelGrid(dataset))
            throw new InvalidDataException("影像只有像素网格，没有可信的地图定位。“定义投影”不能把像素坐标变成 UTM 坐标。\n" +
                "请使用原始 TIFF 和配套 RPB，在“影像配准”中选择“RPC 正射到地图网格”；不要给 L1A 原图直接贴 EPSG 标签。");
    }

    public static void ValidateRegistration(Dataset dataset)
    {
        if (!string.IsNullOrWhiteSpace(dataset.GetProjection()) && IsPixelGrid(dataset))
            throw new InvalidDataException("影像虽有坐标系标签，但地理变换仍是原点接近 0、像元大小为 1 的像素网格。\n" +
                "这会把 PAN 错裁成 MSS 大小。请换回未定义投影的原始 TIFF＋RPB，再进行 RPC 正射配准。");
    }
}

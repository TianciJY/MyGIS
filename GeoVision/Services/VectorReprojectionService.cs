using System.IO;
using GeoVision.Helpers;
using OSGeo.OGR;
using OSGeo.OSR;

namespace GeoVision.Services;

public sealed record VectorReprojectionRequest(string InputPath, string OutputPath, string TargetCrs);

public static class VectorReprojectionService
{
    public static Task RunAsync(VectorReprojectionRequest request,
        IProgress<(int percent, string label)>? progress = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => Run(request, progress, cancellationToken), cancellationToken);

    private static void Run(VectorReprojectionRequest request,
        IProgress<(int percent, string label)>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string input = Path.GetFullPath(request.InputPath);
        string output = Path.GetFullPath(request.OutputPath);
        if (!File.Exists(input)) throw new FileNotFoundException("输入矢量文件不存在。", input);
        if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("输出文件不能覆盖输入矢量文件。");
        string extension = Path.GetExtension(output).ToLowerInvariant();
        bool gpkg = extension == ".gpkg";
        if (!gpkg && extension is not (".geojson" or ".json"))
            throw new InvalidDataException("输出格式仅支持 GeoJSON（.geojson/.json）或 GeoPackage（.gpkg）。");
        string directory = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, $".{Path.GetFileNameWithoutExtension(output)}.{Guid.NewGuid():N}.tmp{extension}");

        try
        {
            bool kmlInput = Path.GetExtension(input).Equals(".kml", StringComparison.OrdinalIgnoreCase);
            using var kmlLock = kmlInput ? new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            if (kmlInput) KmlReader.Validate(input, token);
            using var kmlOptions = kmlInput ? new KmlReader.ReadOptions() : null;
            Ogr.RegisterAll();
            using (var source = Ogr.Open(input, 0)
                ?? throw new InvalidDataException("OGR 无法打开输入矢量文件。"))
            {
                if (source.GetLayerCount() != 1)
                    throw new InvalidDataException("此入口要求单图层输入；多图层数据请先导出所需图层，避免遗漏其他图层。");
                using var sourceLayer = source.GetLayerByIndex(0);
                using var originalSrs = sourceLayer.GetSpatialRef()
                    ?? throw new InvalidDataException("输入矢量图层没有坐标系定义。");
                using var sourceSrs = originalSrs.Clone();
                using var targetSrs = new SpatialReference("");
                if (targetSrs.SetFromUserInput(request.TargetCrs) != 0 ||
                    (targetSrs.IsProjected() == 0 && targetSrs.IsGeographic() == 0))
                    throw new InvalidDataException("目标必须是有效的地理或投影坐标系。");
                sourceSrs.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
                targetSrs.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
                using var transform = new CoordinateTransformation(sourceSrs, targetSrs);
                using var driver = Ogr.GetDriverByName(gpkg ? "GPKG" : "GeoJSON")
                    ?? throw new InvalidOperationException("当前 GDAL 环境没有所需输出驱动。");
                using var target = driver.CreateDataSource(staged, null)
                    ?? throw new IOException("无法创建临时矢量文件。");
                // Preserve projected GeoJSON for existing workflows; standard
                // WGS84 exports use RFC7946 with explicit lon/lat ordering.
                string[]? options = !gpkg && SpatialReferenceHelper.AreSame(request.TargetCrs, "EPSG:4326")
                    ? ["RFC7946=YES", "COORDINATE_PRECISION=15"] : null;
                using var targetLayer = target.CreateLayer(sourceLayer.GetName() ?? "layer",
                    targetSrs, sourceLayer.GetGeomType(), options)
                    ?? throw new IOException("无法创建输出矢量图层。");
                using var definition = sourceLayer.GetLayerDefn();
                for (int index = 0; index < definition.GetFieldCount(); index++)
                {
                    token.ThrowIfCancellationRequested();
                    using var field = definition.GetFieldDefn(index);
                    if (gpkg && field.GetFieldType() is FieldType.OFTIntegerList or FieldType.OFTInteger64List
                        or FieldType.OFTRealList or FieldType.OFTStringList)
                        throw new InvalidDataException($"字段 {field.GetName()} 是列表类型，请选择 GeoJSON 以保留字段类型。");
                    if (targetLayer.CreateField(field, 0) != 0)
                        throw new IOException($"无法无损创建属性字段：{field.GetName()}。");
                }
                long total = Math.Max(1, sourceLayer.GetFeatureCount(1));
                long processed = 0;
                sourceLayer.ResetReading();
                Feature? feature;
                while ((feature = sourceLayer.GetNextFeature()) != null)
                {
                    using (feature)
                    {
                        token.ThrowIfCancellationRequested();
                        using var converted = new Feature(targetLayer.GetLayerDefn());
                        // Native typed copy preserves null/unset and numeric,
                        // date and list fields without string conversion.
                        if (converted.SetFrom(feature, 0) != 0)
                            throw new IOException("无法完整复制要素属性。");
                        using var geometry = feature.GetGeometryRef()?.Clone();
                        if (geometry != null)
                        {
                            if (geometry.Transform(transform) != 0 || converted.SetGeometry(geometry) != 0)
                                throw new InvalidOperationException("矢量几何坐标转换失败。");
                        }
                        if (targetLayer.CreateFeature(converted) != 0)
                            throw new IOException("写入输出矢量要素失败。");
                    }
                    processed++;
                    progress?.Report(((int)Math.Clamp(processed * 95 / total, 0, 95),
                        $"正在转换矢量要素 {processed}/{total}"));
                }
                if (target.SyncToDisk() != 0) throw new IOException("输出矢量落盘失败。");
            }
            token.ThrowIfCancellationRequested();
            if (gpkg && new[] { "-wal", "-shm", "-journal" }.Any(suffix => File.Exists(output + suffix)))
                throw new IOException("目标 GeoPackage 存在数据库事务文件，可能正在使用或尚未恢复。请关闭/恢复该文件或另存为新文件。");
            File.Move(staged, output, overwrite: true);
            progress?.Report((100, "矢量重投影完成"));
        }
        finally
        {
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                RasterOutputCommit.TryDelete(staged + suffix);
        }
    }
}

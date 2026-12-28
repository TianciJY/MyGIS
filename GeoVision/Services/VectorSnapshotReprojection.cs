using System.IO;
using System.Text.Json;
using GeoVision.Providers;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Converters;
using OSGeo.OSR;

namespace GeoVision.Services;

/// <summary>Reproject all already-loaded folders/features, preserving original attribute values.</summary>
public static class VectorSnapshotReprojection
{
    public static Task RunAsync(VectorFeatureProvider source, string outputPath, string targetCrs,
        IProgress<(int percent, string label)>? progress = null, CancellationToken token = default)
        => Task.Run(() => Run(source, outputPath, targetCrs, progress, token), token);

    private static void Run(VectorFeatureProvider source, string outputPath, string targetCrs,
        IProgress<(int percent, string label)>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string output = Path.GetFullPath(outputPath);
        if (output.Equals(Path.GetFullPath(source.FilePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("输出不能覆盖原始矢量文件。");
        if (Path.GetExtension(output).ToLowerInvariant() is not (".geojson" or ".json"))
            throw new InvalidDataException("矢量显示副本必须保存为 GeoJSON。");
        using var from = new SpatialReference("");
        using var to = new SpatialReference("");
        if (from.SetFromUserInput(source.CRS) != 0 || to.SetFromUserInput(targetCrs) != 0 ||
            (to.IsProjected() == 0 && to.IsGeographic() == 0))
            throw new InvalidDataException("源或目标坐标系无效。");
        from.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        to.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        using var transformation = new CoordinateTransformation(from, to);
        int targetSrid = to.GetAuthorityName(null) == "EPSG" && int.TryParse(to.GetAuthorityCode(null), out int code) ? code : 0;
        var filter = new TransformFilter(transformation, token);
        var geometryOptions = new JsonSerializerOptions();
        geometryOptions.Converters.Add(new GeoJsonConverterFactory());
        string directory = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, $".{Path.GetFileName(output)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("type", "FeatureCollection");
                writer.WritePropertyName("crs");
                JsonSerializer.Serialize(writer, new { type = "name", properties = new { name = targetCrs } });
                writer.WritePropertyName("features"); writer.WriteStartArray();
                int completed = 0;
                foreach (var record in source.Records)
                {
                    token.ThrowIfCancellationRequested();
                    // Never mutate the loaded source, even if conversion is cancelled.
                    var geometry = record.Feature.Geometry?.Copy();
                    geometry?.Apply(filter);
                    if (geometry != null) geometry.SRID = targetSrid;
                    writer.WriteStartObject(); writer.WriteString("type", "Feature");
                    writer.WritePropertyName("id");
                    if (record.FeatureId == null) writer.WriteNumberValue(completed);
                    else JsonSerializer.Serialize(writer, record.FeatureId);
                    writer.WriteString("geovision:sourceFolder", record.Folder);
                    writer.WriteNumber("geovision:sourceId", record.SourceId);
                    writer.WritePropertyName("properties"); writer.WriteStartObject();
                    foreach (string field in record.Feature.Fields)
                    {
                        writer.WritePropertyName(field);
                        JsonSerializer.Serialize(writer, record.Feature[field]);
                    }
                    writer.WriteEndObject(); writer.WritePropertyName("geometry");
                    if (geometry == null) writer.WriteNullValue();
                    else JsonSerializer.Serialize(writer, geometry, geometryOptions);
                    writer.WriteEndObject();
                    completed++;
                    progress?.Report((completed * 95 / Math.Max(1, source.FeatureCount),
                        $"正在重投影矢量要素 {completed}/{source.FeatureCount}"));
                }
                writer.WriteEndArray(); writer.WriteEndObject(); writer.Flush(); stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staged, output, overwrite: true);
            progress?.Report((100, "矢量重投影完成"));
        }
        finally { RasterOutputCommit.TryDelete(staged); }
    }

    private sealed class TransformFilter(CoordinateTransformation transformation, CancellationToken token) : ICoordinateSequenceFilter
    {
        private readonly double[] _point = new double[3];
        public bool Done => false;
        public bool GeometryChanged => true;
        public void Filter(CoordinateSequence sequence, int index)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            double z = sequence.GetZ(index);
            _point[0] = sequence.GetX(index); _point[1] = sequence.GetY(index);
            _point[2] = double.IsFinite(z) ? z : 0;
            transformation.TransformPoint(_point);
            if (!double.IsFinite(_point[0]) || !double.IsFinite(_point[1]))
                throw new InvalidDataException("部分坐标无法转换到目标坐标系，未生成不完整结果。");
            sequence.SetX(index, _point[0]); sequence.SetY(index, _point[1]);
            if (sequence.HasZ && double.IsFinite(z)) sequence.SetZ(index, _point[2]);
        }
    }
}

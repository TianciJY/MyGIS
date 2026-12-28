using System.IO;
using System.Text.Json;
using GeoVision.Helpers;
using GeoVision.Providers;
using Mapsui.Nts;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Converters;

namespace GeoVision.Services;

/// <summary>Reads GeoJSON including the named-CRS extension used for local projected copies.</summary>
public static class VectorJsonReader
{
    public static VectorFeatureProvider Read(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        string crs = "EPSG:4326";
        if (root.TryGetProperty("crs", out var crsElement) && crsElement.ValueKind != JsonValueKind.Null)
        {
            if (!crsElement.TryGetProperty("properties", out var properties) ||
                !properties.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("GeoJSON 的坐标系定义不受支持，请使用命名坐标系而非外部链接。");
            if (!SpatialReferenceHelper.TryParse(name.GetString()!, out var details, out string error) || details == null)
                throw new InvalidDataException(error);
            crs = details.CanonicalInput;
            if (crs.Equals("OGC:CRS84", StringComparison.OrdinalIgnoreCase)) crs = "EPSG:4326";
        }
        var records = new List<VectorRecord>();
        int srid = crs.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(crs.AsSpan(5), out int epsg) ? epsg : 0;
        var geometryOptions = new JsonSerializerOptions();
        geometryOptions.Converters.Add(new GeoJsonConverterFactory());
        void Add(JsonElement element, bool isFeature)
        {
            token.ThrowIfCancellationRequested();
            var feature = new GeometryFeature();
            var geometry = isFeature ? element.GetProperty("geometry") : element;
            if (geometry.ValueKind != JsonValueKind.Null)
            {
                feature.Geometry = JsonSerializer.Deserialize<Geometry>(geometry.GetRawText(), geometryOptions)
                    ?? throw new InvalidDataException("GeoJSON 几何为空。");
                feature.Geometry.SRID = srid;
                if (feature.Geometry.Coordinates.Any(c => !double.IsFinite(c.X) || !double.IsFinite(c.Y)))
                    throw new InvalidDataException("GeoJSON 包含无效坐标。");
            }
            if (isFeature && element.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                foreach (var property in props.EnumerateObject())
                    feature[property.Name] = property.Value.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.String => property.Value.GetString(),
                        _ => (object)property.Value.Clone()
                    };
            string folder = element.TryGetProperty("geovision:sourceFolder", out var f) && f.ValueKind == JsonValueKind.String
                ? f.GetString() ?? "" : "";
            long id = element.TryGetProperty("id", out var identifier) && identifier.ValueKind == JsonValueKind.Number && identifier.TryGetInt64(out long value)
                ? value : records.Count;
            if (element.TryGetProperty("geovision:sourceId", out var originalId) &&
                originalId.ValueKind == JsonValueKind.Number && originalId.TryGetInt64(out long sourceId)) id = sourceId;
            object? featureId = identifier.ValueKind switch
            {
                JsonValueKind.String => identifier.GetString(),
                JsonValueKind.Number => identifier.Clone(),
                _ => null
            };
            records.Add(new VectorRecord(feature, folder, id) { FeatureId = featureId });
        }
        string? type = root.GetProperty("type").GetString();
        if (type == "FeatureCollection")
            foreach (var feature in root.GetProperty("features").EnumerateArray()) Add(feature, true);
        else Add(root, type == "Feature");
        token.ThrowIfCancellationRequested();
        return new VectorFeatureProvider(Path.GetFullPath(path), records.AsReadOnly(), crs);
    }
}

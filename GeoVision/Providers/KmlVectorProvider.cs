using System.Data;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Providers;
using NetTopologySuite.Geometries;

namespace GeoVision.Providers;

public record VectorRecord(GeometryFeature Feature, string Folder, long SourceId)
{
    public object? FeatureId { get; init; }
}
public sealed record KmlRecord(GeometryFeature Feature, string Folder, long SourceId)
    : VectorRecord(Feature, Folder, SourceId);

/// <summary>A read-only vector snapshot with an explicit coordinate reference system.</summary>
public class VectorFeatureProvider : IProvider
{
    private readonly MemoryProvider _provider;
    public string FilePath { get; }
    public IReadOnlyList<VectorRecord> Records { get; }
    public int FeatureCount => Records.Count;
    private readonly string _crs;
    public string? CRS { get => _crs; set { } }
    public string FormatName => System.IO.Path.GetExtension(FilePath).Equals(".kml", StringComparison.OrdinalIgnoreCase) ? "KML" : "GeoJSON";

    public VectorFeatureProvider(string path, IReadOnlyList<VectorRecord> records, string crs)
    {
        FilePath = path;
        Records = records;
        _crs = crs;
        _provider = new MemoryProvider(records.Where(r => r.Feature.Geometry is { IsEmpty: false })
            .Select(r => (IFeature)r.Feature)) { CRS = crs };
    }

    public MRect? GetExtent() => _provider.GetExtent();
    public Task<IEnumerable<IFeature>> GetFeaturesAsync(FetchInfo info) => _provider.GetFeaturesAsync(info);

    public IEnumerable<IFeature> GetFeaturesInView(MRect view, int maximum = 200)
    {
        var envelope = new Envelope(view.MinX, view.MaxX, view.MinY, view.MaxY);
        return Records.Where(r => r.Feature.Geometry?.EnvelopeInternal.Intersects(envelope) == true)
            .Take(maximum).Select(r => (IFeature)r.Feature);
    }

    public DataTable CreateAttributeTable(int maximum = 10000)
    {
        var table = new DataTable();
        string[] fields = Records.SelectMany(r => r.Feature.Fields).Distinct(StringComparer.Ordinal).ToArray();
        var names = new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase);
        string Unique(string name)
        {
            string result = name;
            while (!names.Add(result)) result = "_" + result;
            return result;
        }
        string rowColumn = Unique("序号"), folderColumn = Unique("来源文件夹");
        bool hasFolders = Records.Any(record => !string.IsNullOrEmpty(record.Folder));
        table.Columns.Add(rowColumn, typeof(int));
        if (hasFolders) table.Columns.Add(folderColumn, typeof(string));
        // Display columns are strings, while original field values stay typed
        // on the features. Descriptions are plain text, never executed as HTML.
        var columns = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>([rowColumn, folderColumn], StringComparer.OrdinalIgnoreCase);
        foreach (string field in fields)
        {
            string column = field;
            while (!used.Add(column)) column = "_" + column;
            columns[field] = column;
            table.Columns.Add(column, typeof(string));
        }
        foreach (var record in Records.Take(maximum))
        {
            var row = table.NewRow();
            row[rowColumn] = table.Rows.Count;
            if (hasFolders) row[folderColumn] = record.Folder;
            foreach (string field in record.Feature.Fields)
                row[columns[field]] = record.Feature[field]?.ToString() is { } text ? text : DBNull.Value;
            table.Rows.Add(row);
        }
        return table;
    }
}

public sealed class KmlVectorProvider(string path, IReadOnlyList<KmlRecord> records)
    : VectorFeatureProvider(path, records, "EPSG:4326");

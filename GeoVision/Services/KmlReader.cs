using System.IO;
using System.Xml;
using System.Text;
using GeoVision.Providers;
using Mapsui.Nts;
using NetTopologySuite.IO;
using OSGeo.GDAL;
using OSGeo.OGR;

namespace GeoVision.Services;

public static class KmlReader
{
    public static KmlVectorProvider Read(string filePath,
        IProgress<(int percent, string label)>? progress = null, CancellationToken token = default)
    {
        string path = Path.GetFullPath(filePath);
        // Hold a read lock through validation and native parsing so the document
        // cannot be replaced with a different one between the two passes.
        using var readLock = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        long expected = Validate(path, token, aliases);
        using var normalized = new NormalizedDocument(path, aliases, token);
        var originalNames = aliases.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
        using var options = new ReadOptions();
        using var source = Ogr.Open(normalized.Path, 0) ?? throw new InvalidDataException("无法读取 KML 矢量数据。");
        var records = new List<KmlRecord>();
        var wkbReader = new WKBReader();
        progress?.Report((5, $"正在读取 KML：{Path.GetFileName(path)}"));
        for (int layerIndex = 0; layerIndex < source.GetLayerCount(); layerIndex++)
        {
            token.ThrowIfCancellationRequested();
            using var layer = source.GetLayerByIndex(layerIndex);
            using var definition = layer.GetLayerDefn();
            var fields = new List<(string name, FieldType type)>();
            for (int i = 0; i < definition.GetFieldCount(); i++)
            {
                using var field = definition.GetFieldDefn(i);
                fields.Add((field.GetName(), field.GetFieldType()));
            }
            var usedNames = new HashSet<string>(fields.Where(f => !originalNames.ContainsKey(f.name))
                .Select(f => f.name), StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < fields.Count; i++)
            {
                if (!originalNames.TryGetValue(fields[i].name, out string? original)) continue;
                string name = original;
                while (!usedNames.Add(name)) name = "ExtendedData:" + name;
                fields[i] = (name, fields[i].type);
            }
            layer.ResetReading();
            Feature? feature;
            while ((feature = layer.GetNextFeature()) != null)
            {
                using (feature)
                {
                    token.ThrowIfCancellationRequested();
                    var converted = new GeometryFeature();
                    using var geometry = feature.GetGeometryRef();
                    if (geometry != null && !geometry.IsEmpty())
                    {
                        byte[] bytes = new byte[geometry.WkbSize()];
                        if (geometry.ExportToWkb(bytes) != 0) throw new InvalidDataException("KML 几何读取失败。");
                        converted.Geometry = wkbReader.Read(bytes);
                        converted.Geometry.SRID = 4326;
                        if (converted.Geometry.Coordinates.Any(c => !double.IsFinite(c.X) || !double.IsFinite(c.Y)))
                            throw new InvalidDataException("KML 包含无效坐标，未加载不完整结果。");
                    }
                    for (int i = 0; i < fields.Count; i++)
                    {
                        var (name, type) = fields[i];
                        converted[name] = !feature.IsFieldSet(i) || feature.IsFieldNull(i) ? null : type switch
                        {
                            FieldType.OFTInteger => feature.GetFieldAsInteger(i),
                            FieldType.OFTInteger64 => feature.GetFieldAsInteger64(i),
                            FieldType.OFTReal => feature.GetFieldAsDouble(i),
                            _ => (object)feature.GetFieldAsString(i)
                        };
                    }
                    records.Add(new KmlRecord(converted, layer.GetName(), feature.GetFID()));
                }
                if (records.Count % 100 == 0)
                    progress?.Report(((int)Math.Min(95, 5 + records.Count * 90L / Math.Max(1, expected)),
                        $"正在读取 KML 要素 {records.Count}/{expected}"));
            }
        }
        token.ThrowIfCancellationRequested();
        if (records.Count != expected)
            throw new InvalidDataException($"KML 中有 {expected} 个 Placemark，但解析得到 {records.Count} 个；为避免漏读，未加载该文件。");
        if (records.Count == 0) throw new InvalidDataException("KML 中没有可加载的点、线或面要素。");
        progress?.Report((100, $"KML 加载完成：{records.Count} 个要素（二维矢量样式）"));
        return new KmlVectorProvider(path, records.AsReadOnly());
    }

    public static long Validate(string path, CancellationToken token = default,
        IDictionary<string, string>? aliases = null)
    {
        const long maximum = 128L * 1024 * 1024;
        if (new FileInfo(path).Length > maximum)
            throw new InvalidDataException("当前 KML 内存导入上限为 128 MiB，请先拆分或转换为 Shapefile。");
        using var reader = XmlReader.Create(path, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = maximum, IgnoreComments = true
        });
        bool root = false;
        long placemarks = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (!root)
            {
                if (reader.LocalName != "kml") throw new InvalidDataException("文件不是有效的 KML 文档。");
                root = true;
            }
            if (reader.LocalName is "NetworkLink" or "GroundOverlay" or "ScreenOverlay" or "PhotoOverlay"
                or "Model" or "Tour" or "Track" or "MultiTrack")
                throw new InvalidDataException($"当前支持本地 KML 点、线、面；暂不支持 {reader.LocalName}。请导出为独立的矢量 KML 后再打开。");
            if (reader.LocalName == "Placemark") placemarks++;
            if (reader.LocalName == "SchemaData" && reader.GetAttribute("schemaUrl") is { Length: > 0 } schema &&
                !schema.StartsWith('#'))
                throw new InvalidDataException("暂不读取 KML 外部属性定义，请将 Schema 定义嵌入当前文件后再打开。");
            if (aliases != null && (reader.LocalName is "Data" or "SimpleData" or "SimpleField") &&
                reader.GetAttribute("name") is { Length: > 0 } fieldName && !aliases.ContainsKey(fieldName))
                aliases[fieldName] = "gvkml_field_" + aliases.Count;
        }
        if (!root) throw new InvalidDataException("KML 文档为空。");
        return placemarks;
    }

    // LIBKML launders non-ASCII custom field names. Use a private, streamed
    // read-only import copy with safe identifiers, then restore original names.
    // The source path remains the layer/project identity, never this temp file.
    private sealed class NormalizedDocument : IDisposable
    {
        public string Path { get; }
        private readonly bool _temporary;
        public NormalizedDocument(string source, IReadOnlyDictionary<string, string> aliases, CancellationToken token)
        {
            Path = source;
            if (aliases.Count == 0) return;
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "GeoVision_kml_" + Guid.NewGuid().ToString("N") + ".kml");
            _temporary = true;
            try
            {
                using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                using var writer = XmlWriter.Create(Path, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
                writer.WriteStartDocument();
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    switch (reader.NodeType)
                    {
                        case XmlNodeType.Element:
                            bool custom = reader.LocalName is "Data" or "SimpleData" or "SimpleField";
                            bool empty = reader.IsEmptyElement;
                            writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
                            if (reader.MoveToFirstAttribute())
                            {
                                do
                                {
                                    string value = custom && reader.LocalName == "name" && aliases.TryGetValue(reader.Value, out var alias)
                                        ? alias : reader.Value;
                                    writer.WriteAttributeString(reader.Prefix, reader.LocalName, reader.NamespaceURI, value);
                                } while (reader.MoveToNextAttribute());
                                reader.MoveToElement();
                            }
                            if (empty) writer.WriteEndElement();
                            break;
                        case XmlNodeType.EndElement: writer.WriteFullEndElement(); break;
                        case XmlNodeType.Text: writer.WriteString(reader.Value); break;
                        case XmlNodeType.CDATA: writer.WriteCData(reader.Value); break;
                        case XmlNodeType.Whitespace:
                        case XmlNodeType.SignificantWhitespace: writer.WriteWhitespace(reader.Value); break;
                        case XmlNodeType.Comment: writer.WriteComment(reader.Value); break;
                        case XmlNodeType.ProcessingInstruction: writer.WriteProcessingInstruction(reader.Name, reader.Value); break;
                    }
                }
                writer.WriteEndDocument();
            }
            catch { RasterOutputCommit.TryDelete(Path); throw; }
        }
        public void Dispose() { if (_temporary) RasterOutputCommit.TryDelete(Path); }
    }

    // Never fetch external style resources or interpret overlays as vector data.
    internal sealed class ReadOptions : IDisposable
    {
        private readonly Dictionary<string, string?> _previous = new();
        internal ReadOptions()
        {
            foreach (var (key, value) in new[] { ("LIBKML_EXTERNAL_STYLE", "NO"),
                ("LIBKML_RESOLVE_STYLE", "NO"), ("LIBKML_READ_GROUND_OVERLAY", "FALSE") })
            {
                _previous[key] = Gdal.GetConfigOption(key, null);
                Gdal.SetThreadLocalConfigOption(key, value);
            }
        }
        public void Dispose()
        {
            foreach (var (key, value) in _previous) Gdal.SetThreadLocalConfigOption(key, value);
        }
    }
}

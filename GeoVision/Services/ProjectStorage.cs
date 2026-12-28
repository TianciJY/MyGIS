using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using GeoVision.Helpers;
using GeoVision.Models;

namespace GeoVision.Services;

internal sealed record DisplayProjection(string SourcePath, string TargetCrs);

internal static class ProjectStorage
{
    internal static string ValidateCrs(string text)
    {
        if (!SpatialReferenceHelper.TryParse(text, out var crs, out var error) ||
            crs?.Type is not ("地理坐标系" or "投影坐标系"))
            throw new InvalidDataException($"工程中的显示坐标系无效。{error}");
        return crs.CanonicalInput;
    }

    // Older projects saved view.vrt itself. Read its metadata without opening
    // warped.vrt: that secondary cache may already be missing.
    internal static DisplayProjection? ReadDisplayVrt(string path)
    {
        if (!Path.GetFileName(path).Equals("view.vrt", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path)) return null;
        XElement? root;
        try
        {
            using var stream = File.OpenRead(path);
            using var xml = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 8 * 1024 * 1024
            });
            root = XDocument.Load(xml).Root;
        }
        catch (XmlException) { return null; } // An ordinary user-supplied VRT is GDAL's responsibility.
        if (root?.Name != "VRTDataset") return null;
        string? Metadata(string key) => root.Elements("Metadata").Elements("MDI")
            .FirstOrDefault(e => (string?)e.Attribute("key") == key)?.Value;
        if (Metadata("GEOVISION_DISPLAY_VRT") != "YES") return null;
        string? source = Metadata("GEOVISION_SOURCE_PATH");
        if (string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source))
            throw new InvalidDataException("旧版显示图层未记录有效的原图路径，请重新添加原图。");
        return new(Path.GetFullPath(source), ValidateCrs(root.Element("SRS")?.Value ?? ""));
    }

    internal static void ResolveDisplaySource(LayerEntry entry)
    {
        // A previously displayed VRT may itself have been used as the input.
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (ReadDisplayVrt(entry.FilePath) is { } view)
        {
            if (!visited.Add(entry.FilePath) || visited.Count > 32)
                throw new InvalidDataException("工程中的重投影显示副本存在循环引用或层级过多。");
            entry.DisplayCrs ??= view.TargetCrs;
            entry.FilePath = view.SourcePath;
        }
    }

    // v1/v2 projected GeoJSON has no original path. Preserve this exact, already
    // projected dataset next to the project, never guess a KML by its basename.
    internal static string PreserveLegacyVector(string path, string projectPath)
    {
        var folder = Path.Combine(Path.GetTempPath(), "GeoVision", "reprojected");
        string name = Path.GetFileNameWithoutExtension(path);
        if (!string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(path).Equals(".geojson", StringComparison.OrdinalIgnoreCase) ||
            !name.Contains("_to_", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[(name.LastIndexOf('_') + 1)..], "N", out _)) return path;
        using var input = File.OpenRead(path);
        byte[] hash = SHA256.HashData(input);
        string directory = Path.GetFullPath(projectPath) + ".data";
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, Convert.ToHexString(hash) + ".geojson");
        if (File.Exists(target))
        {
            using var existing = File.OpenRead(target);
            if (!SHA256.HashData(existing).SequenceEqual(hash))
                throw new IOException($"工程矢量副本内容已更改，未覆盖：{target}");
            return target;
        }
        input.Position = 0;
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyTo(stream);
            File.Move(temp, target);
        }
        finally { RasterOutputCommit.TryDelete(temp); }
        return target;
    }

    internal static void Write(string filePath, ProjectFile project)
    {
        string temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, project, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(true);
            }
            File.Move(temp, filePath, overwrite: true);
        }
        finally { RasterOutputCommit.TryDelete(temp); }
    }
}

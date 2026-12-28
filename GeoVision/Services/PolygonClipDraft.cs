using System.Text.Json;
using Mapsui;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Valid;

namespace GeoVision.Services;

/// <summary>World-coordinate drawing state, independent of screen zoom or pan.</summary>
public sealed class PolygonClipDraft
{
    private readonly List<MPoint> _vertices = [];
    public IReadOnlyList<MPoint> Vertices => _vertices;
    public bool Add(MPoint point)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || _vertices.Count >= 4096) return false;
        if (_vertices.Count > 0 && _vertices[^1].X == point.X && _vertices[^1].Y == point.Y) return false;
        _vertices.Add(new MPoint(point.X, point.Y));
        return true;
    }
    public void Move(int index, MPoint point)
    {
        if (index >= 0 && index < _vertices.Count && double.IsFinite(point.X) && double.IsFinite(point.Y))
            _vertices[index] = new MPoint(point.X, point.Y);
    }
    public void Undo() { if (_vertices.Count > 0) _vertices.RemoveAt(_vertices.Count - 1); }
    public void Clear() => _vertices.Clear();

    public bool TryBuild(out Polygon? polygon, out string error)
    {
        polygon = null;
        if (_vertices.Select(p => (p.X, p.Y)).Distinct().Count() < 3)
        { error = "至少需要 3 个不同的顶点。"; return false; }
        var coordinates = _vertices.Select(p => new Coordinate(p.X, p.Y)).ToList();
        coordinates.Add(coordinates[0].Copy());
        var candidate = new GeometryFactory().CreatePolygon(coordinates.ToArray());
        if (!double.IsFinite(candidate.Area) || candidate.Area <= 0)
        { error = "多边形面积为零，请调整顶点，避免共线或交叉。"; return false; }
        if (!new IsValidOp(candidate).IsValid)
        { error = "边界存在自交、重复边或无效顶点，请撤销或调整后再裁剪。"; return false; }
        polygon = candidate; error = ""; return true;
    }

    public string BuildCutline(string? crs)
    {
        if (!TryBuild(out var polygon, out string error)) throw new InvalidOperationException(error);
        return JsonSerializer.Serialize(new { crs, geometries = new[] {
            new { type = "Polygon", coordinates = new[] { polygon!.ExteriorRing.Coordinates.Select(p => new[] { p.X, p.Y }).ToArray() } }
        }});
    }
}

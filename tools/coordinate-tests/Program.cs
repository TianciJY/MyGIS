using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using GeoVision.Helpers;
using GeoVision.Services;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;
using OSGeo.OGR;
using OSGeo.OSR;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Geometry = OSGeo.OGR.Geometry;

internal static class Program
{
    static int checks;
    static string root = "";
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        checks++;
        Console.WriteLine("PASS " + message);
    }
    static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    static string PathFor(string name) => Path.Combine(root, name);
    static SpatialReference Srs(int code)
    {
        var srs = new SpatialReference("");
        srs.ImportFromEPSG(code);
        srs.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        return srs;
    }

    static void Vector(string path, int code = 3857, bool invalid = false, bool lists = true)
    {
        using var driver = Ogr.GetDriverByName("GeoJSON");
        using var source = driver.CreateDataSource(path, null);
        using var srs = Srs(code);
        using var layer = source.CreateLayer("test", srs, wkbGeometryType.wkbPoint, null);
        foreach (var (name, type) in new[] { ("number", FieldType.OFTInteger64), ("text", FieldType.OFTString) })
        {
            using var field = new FieldDefn(name, type);
            layer.CreateField(field, 0);
        }
        if (lists) { using var field = new FieldDefn("list", FieldType.OFTIntegerList); layer.CreateField(field, 0); }
        for (int i = 0; i < 3; i++)
        {
            using var feature = new Feature(layer.GetLayerDefn());
            if (i == 0) { feature.SetFieldNull(0); feature.SetFieldNull(1); }
            else { feature.SetFieldInteger64(0, 9007199254740993L); feature.SetField(1, "中文属性"); }
            if (lists) feature.SetFieldIntegerList(2, 3, [1, 2, 3]);
            if (i < 2)
            {
                using var geom = new Geometry(wkbGeometryType.wkbPoint);
                if (invalid) geom.AddPoint_2D(10, 95);
                else if (code == 4326) geom.AddPoint_2D(10, 20);
                else geom.AddPoint_2D(1113194.9079327357, 2273030.9269876895);
                feature.SetGeometry(geom);
            }
            layer.CreateFeature(feature);
        }
    }

    static async Task VectorTests()
    {
        string input = PathFor("source.geojson"), output = PathFor("result.geojson");
        Vector(input);
        string sourceHash = Hash(input);
        await VectorReprojectionService.RunAsync(new(input, output, "EPSG:4326"));
        using (var json = JsonDocument.Parse(File.ReadAllText(output)))
        {
            var features = json.RootElement.GetProperty("features");
            Check(features.GetArrayLength() == 3, "preserve null-geometry record");
            var point = features[0].GetProperty("geometry").GetProperty("coordinates");
            Check(Math.Abs(point[0].GetDouble() - 10) < 1e-8 && Math.Abs(point[1].GetDouble() - 20) < 1e-8, "3857 to 4326 uses longitude,latitude");
            var props = features[0].GetProperty("properties");
            Check(props.GetProperty("number").ValueKind == JsonValueKind.Null, "numeric NULL remains NULL");
            Check(props.GetProperty("text").ValueKind == JsonValueKind.Null, "text NULL remains NULL");
            Check(props.GetProperty("list")[2].GetInt32() == 3, "list field retained");
            Check(features[1].GetProperty("properties").GetProperty("number").GetInt64() == 9007199254740993L, "64-bit integer preserved without double rounding");
            Check(features[1].GetProperty("properties").GetProperty("text").GetString() == "中文属性", "UTF8 field retained");
        }
        Check(Hash(input) == sourceHash, "source vector unchanged");
        string old = Hash(output);
        string invalid = PathFor("invalid.geojson"); Vector(invalid, 4326, true);
        try { await VectorReprojectionService.RunAsync(new(invalid, output, "EPSG:3857")); throw new Exception("Expected transform error"); }
        catch (Exception ex) when (ex.Message != "Expected transform error") { }
        Check(Hash(output) == old, "failed vector conversion preserves existing result");
        using var cancellation = new CancellationTokenSource();
        try
        {
            await VectorReprojectionService.RunAsync(new(input, output, "EPSG:4326"),
                new ImmediateProgress<(int percent, string label)>(_ => cancellation.Cancel()), cancellation.Token);
            throw new Exception("Expected cancellation");
        }
        catch (OperationCanceledException) { }
        Check(Hash(output) == old, "cancelled vector conversion preserves existing result");
        string gpkgInput = PathFor("simple.geojson"), gpkgOutput = PathFor("result.gpkg");
        Vector(gpkgInput, 4326, lists: false);
        await VectorReprojectionService.RunAsync(new(gpkgInput, gpkgOutput, "EPSG:3857"));
        using (var ds = Ogr.Open(gpkgOutput, 0))
        using (var layer = ds.GetLayerByIndex(0))
        using (var feature = layer.GetNextFeature())
        {
            Check(layer.GetFeatureCount(1) == 3, "GeoPackage includes all records");
            Check(Math.Abs(feature.GetGeometryRef().GetX(0) - 1113194.9079327357) < 0.01, "GeoPackage retains requested projected coordinates");
            Check(feature.IsFieldNull(0), "GeoPackage retains nullable field");
        }
        Check(!Directory.GetFiles(root).Any(p => p.Contains(".tmp")), "vector staging files cleaned");
    }

    static void Raster(string path, byte value)
    {
        using var driver = Gdal.GetDriverByName("GTiff");
        using var ds = driver.Create(path, 64, 64, 1, DataType.GDT_Byte, null);
        using var srs = Srs(3857);
        srs.ExportToWkt(out string wkt, []);
        ds.SetProjection(wkt); ds.SetGeoTransform([10000, 10, 0, 10000, 0, -10]);
        using var band = ds.GetRasterBand(1);
        band.Fill(value, 0);
    }

    static async Task DefinitionTests()
    {
        string input = PathFor("input.tif"), output = PathFor("defined.tif");
        Raster(input, 80); Raster(output, 30);
        using (var ds = Gdal.Open(output, Access.GA_ReadOnly)) ds.BuildOverviews("NEAREST", [2, 4]);
        Check(File.Exists(output + ".ovr"), "create external overview fixture");
        using var target = Srs(32648); target.ExportToWkt(out string wkt, []);
        var request = new RasterDefineProjectionRequest(input, output, "EPSG:32648", wkt, false, false);
        string before = Hash(input);
        await RasterDefineProjectionService.RunAsync(request);
        Check(Hash(input) == before, "define projection leaves source unchanged");
        Check(!File.Exists(output + ".ovr"), "define projection removes previous output overviews");
        using (var ds = Gdal.Open(output, Access.GA_ReadOnly))
        using (var band = ds.GetRasterBand(1))
        {
            byte[] pixels = new byte[4096]; band.ReadRaster(0, 0, 64, 64, pixels, 64, 64, 0, 0);
            Check(pixels.All(v => v == 80), "define projection preserves every pixel");
            Check(SpatialReferenceHelper.AreSame(ds.GetProjection(), "EPSG:32648"), "new CRS definition written");
            double[] transform = new double[6]; ds.GetGeoTransform(transform);
            Check(transform.SequenceEqual(new double[] { 10000, 10, 0, 10000, 0, -10 }), "define projection preserves geotransform");
        }
        string old = Hash(output);
        using var cancellation = new CancellationTokenSource();
        try
        {
            await RasterDefineProjectionService.RunAsync(request,
                new ImmediateProgress<int>(_ => cancellation.Cancel()), cancellation.Token);
            throw new Exception("Expected definition cancellation");
        }
        catch (OperationCanceledException) { }
        Check(Hash(output) == old, "cancelled definition preserves existing output");
        // Lock the main output while allowing its sidecars to move. Commit must
        // restore them when the final replacement is denied by Windows.
        using (var ds = Gdal.Open(output, Access.GA_ReadOnly)) ds.BuildOverviews("NEAREST", [2]);
        string overviewHash = Hash(output + ".ovr");
        using (var locked = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { await RasterDefineProjectionService.RunAsync(request); throw new Exception("Expected sharing violation"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Check(Hash(output) == old && Hash(output + ".ovr") == overviewHash, "failed raster commit restores previous raster and sidecar");
        File.WriteAllText(input + ".aux.xml", "<PAMDataset><PAMRasterBand band=\"1\"><Description>PAM-only metadata</Description><NoDataValue>0</NoDataValue></PAMRasterBand></PAMDataset>");
        string pamHash = Hash(input + ".aux.xml");
        await RasterDefineProjectionService.RunAsync(request);
        using (var dataset = Gdal.Open(output, Access.GA_ReadOnly))
        using (var band = dataset.GetRasterBand(1))
        {
            band.GetNoDataValue(out double nodata, out int hasNodata);
            Check(hasNodata != 0 && nodata == 0 && band.GetDescription() == "PAM-only metadata", "definition preserves PAM-only NoData and band description");
            Check(SpatialReferenceHelper.AreSame(dataset.GetProjection(), "EPSG:32648"), "PAM metadata does not override the new CRS");
        }
        Check(Hash(input + ".aux.xml") == pamHash, "source metadata sidecar unchanged");
    }

    static async Task WorkerTests()
    {
        string input = PathFor("worker-input.tif"), output = PathFor("worker-output.tif");
        Raster(input, 70);
        var estimate = await RasterReprojectionService.EstimateAsync(input, output, "EPSG:3857", 5);
        Check(estimate.Width == 128 && estimate.Height == 128 && estimate.PixelX == 5, "frontend preview uses actual worker grid and pixel size");
        Check(!File.Exists(output), "frontend preview does not create output");
        var request = new RasterReprojectionRequest(input, output, "EPSG:3857", "nearest", 5, false);
        await RasterReprojectionService.RunAsync(request);
        Check(File.Exists(output), "frontend starts raster worker and receives completed output");
        string before = Hash(output);
        using var cancellation = new CancellationTokenSource();
        try
        {
            await RasterReprojectionService.RunAsync(request, _ => cancellation.Cancel(), null, cancellation.Token);
            throw new Exception("Expected worker cancellation");
        }
        catch (OperationCanceledException) { }
        Check(Hash(output) == before, "cooperative cancellation leaves old raster intact");
        Check(!Directory.GetFiles(root).Any(p => p.EndsWith(".cancel") || p.Contains(".tmp")), "worker removes cancellation marker and incomplete output");
    }

    static void RenderDialog(Window dialog, string name, int height)
    {
        var content = (FrameworkElement)dialog.Content;
        if (content is Panel panel) panel.Background = dialog.Background;
        int width = (int)dialog.Width;
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(PathFor(name)); encoder.Save(file);
    }

    [STAThread]
    static int Main()
    {
        try
        {
            GdalBase.ConfigureAll();
            root = Path.Combine(Path.GetTempPath(), "GeoVisionCoordinateTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            VectorTests().GetAwaiter().GetResult();
            DefinitionTests().GetAwaiter().GetResult();
            WorkerTests().GetAwaiter().GetResult();
            Check(CoordinateConverter.GetCrsDisplayName("EPSG:4547").Contains("114E"), "EPSG4547 uses database name 114E");
            Check(!CoordinateConverter.GetCrsDisplayName("EPSG:4479").Contains("高斯"), "geocentric CRS is not mislabeled Gauss-Kruger");
            var lonlat = CoordinateConverter.ToLonLat(1113194.9079327357, 2273030.9269876895, "EPSG:3857");
            Check(Math.Abs(lonlat.Lon - 10) < 1e-8 && Math.Abs(lonlat.Lat - 20) < 1e-8, "status coordinates use correct inverse projection and axis order");
            var picker = new GeoVision.Dialogs.CoordinateSystemPickerDialog("EPSG:4547");
            var vectorDialog = new GeoVision.Dialogs.VectorReprojectionDialog([]);
            var rasterDialog = new GeoVision.Dialogs.RasterReprojectionDialog([]);
            var defineDialog = new GeoVision.Dialogs.RasterDefineProjectionDialog([]);
            Check(!string.IsNullOrEmpty(picker.Title) && !string.IsNullOrEmpty(vectorDialog.Title) &&
                !string.IsNullOrEmpty(rasterDialog.Title) && !string.IsNullOrEmpty(defineDialog.Title), "coordinate dialogs construct without event/init errors");
            ((TextBlock)rasterDialog.FindName("SourceInfoText")).Text = "源坐标系：EPSG:4547 — CGCS2000 / 3-degree Gauss-Kruger CM 114E\n尺寸：30,000 × 20,000，4 波段；像元大小：0.5 × 0.5";
            ((TextBlock)rasterDialog.FindName("PreviewText")).Text = "输出：30,000 × 20,000；像元：0.5 × 0.5\n未压缩像元数据约 8.94 GiB；建议余量 10.46 GiB；磁盘可用 57.00 GiB。";
            RenderDialog(rasterDialog, "raster-dialog.png", 615);
            RenderDialog(vectorDialog, "vector-dialog.png", 395);
            picker.Close(); vectorDialog.Close(); rasterDialog.Close(); defineDialog.Close();
            Console.WriteLine($"SUCCESS: {checks} checks. Fixtures: {root}");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); Console.Error.WriteLine(root); return 1; }
    }

    sealed class ImmediateProgress<T>(Action<T> action) : IProgress<T>
    { public void Report(T value) => action(value); }
}

using System.Diagnostics;
using System.IO;
using GeoVision.Dialogs;
using GeoVision.Services;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;
using OSGeo.OSR;

static class Program
{
    static int checks;
    static void Check(bool value, string message)
    { if (!value) throw new Exception(message); checks++; Console.WriteLine("PASS " + message); }

    static float Value(int band, int x, int y) => 10 + (x * 3 + y * 7 + band * 11) % 500;
    static void Create(string path, int width, int height, bool invalid)
    {
        using var driver = Gdal.GetDriverByName("GTiff");
        using var ds = driver.Create(path, width, height, 4, DataType.GDT_Float32,
            ["TILED=YES", "COMPRESS=LZW", "BLOCKXSIZE=512", "BLOCKYSIZE=512", "BIGTIFF=IF_SAFER"]);
        using var srs = new SpatialReference(""); srs.ImportFromEPSG(3857); srs.ExportToWkt(out var wkt, []);
        ds.SetProjection(wkt); ds.SetGeoTransform([10000, 2, 0, 20000, 0, -2]);
        var buffer = new float[512 * 512];
        for (int b = 1; b <= 4; b++)
        {
            using var band = ds.GetRasterBand(b);
            if (invalid) band.SetNoDataValue(-9999);
            for (int y = 0; y < height; y += 512)
                for (int x = 0; x < width; x += 512)
                {
                    int w = Math.Min(512, width - x), h = Math.Min(512, height - y);
                    for (int yy = 0; yy < h; yy++)
                        for (int xx = 0; xx < w; xx++)
                            buffer[yy * w + xx] = invalid && (x + xx == 511 || x + xx == 512)
                                ? -9999 : Value(b, x + xx, y + yy);
                    band.WriteRaster(x, y, w, h, buffer, w, h, 0, 0);
                }
        }
    }

    static void Functional(string root)
    {
        string source = Path.Combine(root, "source.tif");
        Create(source, 1027, 1031, true);
        string output = BandCalcDialog.ComputeBandMath(source, "(b4-b3)/(b4+b3)", 4, "stream-test");
        using (var ds = Gdal.Open(output, Access.GA_ReadOnly))
        using (var band = ds.GetRasterBand(1))
        {
            Check(ds.RasterXSize == 1027 && ds.RasterYSize == 1031, "non-multiple window tails preserve dimensions");
            var values = new float[1027 * 1031];
            band.ReadRaster(0, 0, 1027, 1031, values, 1027, 1031, 0, 0);
            double sum = 0; long count = 0;
            for (int y = 0; y < 1031; y++)
                for (int x = 0; x < 1027; x++)
                {
                    float expected = x is 511 or 512 ? -9999 : (Value(4,x,y)-Value(3,x,y))/(Value(4,x,y)+Value(3,x,y));
                    if (values[y * 1027 + x] != expected) throw new Exception($"Pixel mismatch at {x},{y}");
                    if (expected != -9999) { sum += expected; count++; }
                }
            Check(true, "every valid pixel matches original NDVI arithmetic across block seams");
            Check(values[511] == -9999 && values[512] == -9999, "NoData carried across adjacent blocks");
            band.GetStatistics(0, 0, out _, out _, out double mean, out _);
            Check(Math.Abs(mean - sum / count) < 1e-10, "online statistics agree with full reference");
            double[] transform = new double[6]; ds.GetGeoTransform(transform);
            Check(transform.SequenceEqual(new double[] { 10000, 2, 0, 20000, 0, -2 }), "grid unchanged");
        }
        string zeros = BandCalcDialog.ComputeBandMath(source, "b1-b1", 4, "zeros-test");
        using (var ds = Gdal.Open(zeros, Access.GA_ReadOnly))
        using (var band = ds.GetRasterBand(1))
        {
            float[] value = new float[1]; band.ReadRaster(0, 0, 1, 1, value, 1, 1, 0, 0);
            Check(value[0] == 0, "valid zero is not replaced with NoData");
        }
        using var cancellation = new CancellationTokenSource();
        string prefix = "cancel-" + Guid.NewGuid().ToString("N");
        try
        {
            BandCalcDialog.ComputeBandMath(source, "b1", 4, prefix,
                new ImmediateProgress<(int percent, string label)>(p => { if (p.percent > 0) cancellation.Cancel(); }), cancellation.Token);
            throw new Exception("Expected cancellation");
        }
        catch (OperationCanceledException) { }
        Check(!Directory.GetFiles(Path.Combine(Path.GetTempPath(), "GeoVision"), prefix + "*").Any(), "cancelled band task leaves no partial output");
        string invalid = Path.Combine(root, "invalid.tif");
        Create(invalid, 16, 17, true);
        using (var ds = Gdal.Open(invalid, Access.GA_Update))
            for (int b = 1; b <= 4; b++) { using var band = ds.GetRasterBand(b); band.Fill(-9999, 0); }
        string invalidResult = BandCalcDialog.ComputeBandMath(invalid, "b1", 4, "all-invalid");
        using (var ds = Gdal.Open(invalidResult, Access.GA_ReadOnly))
        using (var band = ds.GetRasterBand(1))
        {
            float[] data = new float[16 * 17]; band.ReadRaster(0, 0, 16, 17, data, 16, 17, 0, 0);
            Check(data.All(v => v == -9999), "all-invalid image succeeds without full statistics failure");
        }
        string masked = Path.Combine(root, "masked.tif");
        Create(masked, 17, 19, false);
        using (var ds = Gdal.Open(masked, Access.GA_Update))
        {
            ds.CreateMaskBand(2);
            using var band = ds.GetRasterBand(1);
            using var mask = band.GetMaskBand();
            byte[] valid = Enumerable.Repeat((byte)255, 17 * 19).ToArray(); valid[17] = 0;
            mask.WriteRaster(0, 0, 17, 19, valid, 17, 19, 0, 0);
        }
        string maskedResult = BandCalcDialog.ComputeBandMath(masked, "b1", 4, "masked-result");
        using (var ds = Gdal.Open(maskedResult, Access.GA_ReadOnly))
        using (var band = ds.GetRasterBand(1))
        {
            float[] data = new float[17 * 19]; band.ReadRaster(0, 0, 17, 19, data, 17, 19, 0, 0);
            Check(data[17] == -9999 && data[0] == Value(1, 0, 0), "explicit source mask propagated blockwise");
        }
        string clipped = Path.Combine(root, "service-clip.tif");
        var events = new List<int>();
        RasterClipService.RunExtentAsync(source, clipped, new Mapsui.MRect(10000, 17938, 12054, 20000),
            new ImmediateProgress<int>(p => { lock (events) events.Add(p); })).GetAwaiter().GetResult();
        Check(File.Exists(clipped) && events.Count > 2 && events.Last() == 100, "frontend clip worker reports progress and completes");
    }

    static int Main(string[] args)
    {
        try
        {
            GdalBase.ConfigureAll();
            // Benchmark memory uses the same fixed cache budget at both sizes.
            Gdal.SetCacheMax(64 * 1024 * 1024);
            string root = Path.Combine(Path.GetTempPath(), "GeoVisionStreamingTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            if (args.Length > 0 && args[0] == "--benchmark")
            {
                int size = int.Parse(args[1]);
                string source = Path.Combine(root, "bench.tif");
                Create(source, size, size, false);
                var timer = Stopwatch.StartNew();
                string output = BandCalcDialog.ComputeBandMath(source, "(b4-b3)/(b4+b3)", 4, "stream-bench");
                timer.Stop();
                using var process = Process.GetCurrentProcess();
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {
                    Size=size, Seconds=timer.Elapsed.TotalSeconds, PeakWorkingSetMiB=process.PeakWorkingSet64/1048576d,
                    Output=output, Source=source, WorkBufferMiB=512*512*(4*4+4+1+1)/1048576d }));
            }
            else
            {
                Functional(root);
                Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    sealed class ImmediateProgress<T>(Action<T> action) : IProgress<T>
    { public void Report(T value) => action(value); }
}

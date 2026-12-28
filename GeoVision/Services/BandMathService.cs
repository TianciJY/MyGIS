using System.Globalization;
using System.IO;
using OSGeo.GDAL;

namespace GeoVision.Services;

/// <summary>Pointwise band math with reusable, bounded raster windows.</summary>
public static class BandMathService
{
    public const int BlockSize = 512;
    private const float OutputNoData = -9999f;

    public static string Compute(string sourcePath, int bandCount, string outputName,
        Func<int, float[][], float> evaluate,
        IProgress<(int percent, string label)>? progress = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var source = Gdal.Open(sourcePath, Access.GA_ReadOnly)
            ?? throw new InvalidDataException("无法打开源影像。");
        if (bandCount < 1 || bandCount != source.RasterCount)
            throw new InvalidDataException("影像波段数已变化，请重新选择输入影像。");
        int width = source.RasterXSize, height = source.RasterYSize;
        long totalPixels = checked((long)width * height);
        if (totalPixels <= 0) throw new InvalidDataException("影像尺寸无效。");

        string directory = Path.Combine(Path.GetTempPath(), "GeoVision");
        Directory.CreateDirectory(directory);
        string safeName = new(outputName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        safeName = safeName.Trim(' ', '.');
        if (safeName.Length == 0) safeName = "result";
        if (safeName.Length > 80) safeName = safeName[..80];
        string output = Path.Combine(directory, $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.tif");
        string staged = output + ".partial.tif";
        long requiredBytes = checked(totalPixels * sizeof(float) + 64L * 1024 * 1024);
        var drive = new DriveInfo(Path.GetPathRoot(directory)!);
        if (drive.AvailableFreeSpace < requiredBytes)
            throw new IOException($"临时输出盘空间不足：结果约需 {requiredBytes / (1024d * 1024 * 1024):F2} GiB，请调整系统临时目录或释放空间。");

        // Keep working arrays within roughly 32 MiB even for many-band inputs.
        int blockSize = Math.Min(BlockSize, Math.Max(1,
            (int)Math.Sqrt(32d * 1024 * 1024 / (bandCount * 4d + 6))));
        int capacity = checked(Math.Min(blockSize, width) * Math.Min(blockSize, height));
        var values = new float[bandCount][];
        var inputBands = new Band[bandCount];
        var masks = new Band?[bandCount];
        var nodata = new double[bandCount];
        var hasNodata = new bool[bandCount];
        var result = new float[capacity];
        var invalid = new bool[capacity];
        var mask = new byte[capacity];
        try
        {
            for (int b = 0; b < bandCount; b++)
            {
                values[b] = new float[capacity];
                inputBands[b] = source.GetRasterBand(b + 1);
                inputBands[b].GetNoDataValue(out nodata[b], out int has);
                hasNodata[b] = has != 0;
                int flags = inputBands[b].GetMaskFlags();
                // NoData-only masks are already checked against the data below.
                if ((flags & 1) == 0 && flags != 8)
                    masks[b] = inputBands[b].GetMaskBand();
            }

            using (var driver = Gdal.GetDriverByName("GTiff"))
            using (var destination = driver.Create(staged, width, height, 1, DataType.GDT_Float32,
                ["TILED=YES", "BLOCKXSIZE=512", "BLOCKYSIZE=512", "COMPRESS=NONE", "BIGTIFF=IF_SAFER"]))
            {
                if (destination == null) throw new IOException("无法创建计算结果。");
                var transform = new double[6];
                source.GetGeoTransform(transform);
                destination.SetGeoTransform(transform);
                destination.SetProjection(source.GetProjection());
                using var outputBand = destination.GetRasterBand(1);
                outputBand.SetNoDataValue(OutputNoData);
                long completed = 0, validCount = 0;
                double mean = 0, m2 = 0, minimum = double.PositiveInfinity, maximum = double.NegativeInfinity;
                int lastPercent = -1;
                progress?.Report((0, $"正在分块计算（{blockSize}×{blockSize}）..."));
                for (int y = 0; y < height; y += blockSize)
                {
                    int blockHeight = Math.Min(blockSize, height - y);
                    for (int x = 0; x < width; x += blockSize)
                    {
                        token.ThrowIfCancellationRequested();
                        int blockWidth = Math.Min(blockSize, width - x);
                        int count = blockWidth * blockHeight;
                        Array.Clear(invalid, 0, count);
                        for (int b = 0; b < bandCount; b++)
                        {
                            Check(inputBands[b].ReadRaster(x, y, blockWidth, blockHeight,
                                values[b], blockWidth, blockHeight, 0, 0), "读取波段失败");
                            if (masks[b] is { } sourceMask)
                            {
                                Check(sourceMask.ReadRaster(x, y, blockWidth, blockHeight,
                                    mask, blockWidth, blockHeight, 0, 0), "读取有效区域失败");
                                for (int i = 0; i < count; i++) invalid[i] |= mask[i] == 0;
                            }
                            for (int i = 0; i < count; i++)
                            {
                                float value = values[b][i];
                                invalid[i] |= !float.IsFinite(value) ||
                                    (hasNodata[b] && Math.Abs(value - nodata[b]) < 0.0001);
                            }
                        }
                        for (int i = 0; i < count; i++)
                        {
                            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                            float value = invalid[i] ? OutputNoData : evaluate(i, values);
                            if (!float.IsFinite(value)) value = OutputNoData;
                            result[i] = value;
                            if (value == OutputNoData) continue;
                            validCount++;
                            double delta = value - mean;
                            mean += delta / validCount;
                            m2 += delta * (value - mean);
                            minimum = Math.Min(minimum, value);
                            maximum = Math.Max(maximum, value);
                        }
                        Check(outputBand.WriteRaster(x, y, blockWidth, blockHeight,
                            result, blockWidth, blockHeight, 0, 0), "写入计算结果失败");
                        completed += count;
                        int percent = (int)(completed * 98 / totalPixels);
                        if (percent > lastPercent)
                        {
                            progress?.Report((percent, "正在分块计算并写出..."));
                            lastPercent = percent;
                        }
                    }
                }
                // Exact streaming statistics avoid a second full-image pass and
                // avoid ComputeStatistics errors on an entirely invalid image.
                if (validCount > 0)
                    outputBand.SetStatistics(minimum, maximum, mean, Math.Sqrt(Math.Max(0, m2 / validCount)));
                outputBand.SetMetadataItem("STATISTICS_VALID_PERCENT",
                    (validCount * 100d / totalPixels).ToString("G12", CultureInfo.InvariantCulture), "");
                destination.FlushCache();
            }
            token.ThrowIfCancellationRequested();
            RasterOutputCommit.Commit(staged, output);
            progress?.Report((100, "分块计算完成"));
            return output;
        }
        finally
        {
            foreach (var band in masks) band?.Dispose();
            foreach (var band in inputBands) band?.Dispose();
            foreach (string suffix in new[] { "", ".msk", ".aux.xml" })
                RasterOutputCommit.TryDelete(staged + suffix);
        }
    }

    private static void Check(CPLErr error, string message)
    {
        if (error != CPLErr.CE_None) throw new IOException(message);
    }
}

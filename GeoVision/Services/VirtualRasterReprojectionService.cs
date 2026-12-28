using System.IO;
using GeoVision.Helpers;
using OSGeo.GDAL;

namespace GeoVision.Services;

/// <summary>Persistent, small VRT references for on-demand map display, not full TIFF export.</summary>
public static class VirtualRasterReprojectionService
{
    public static string CacheRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GeoVision", "display-projections");

    public static Task<string> CreateAsync(string inputPath, string targetCrs,
        IProgress<int>? progress = null, CancellationToken token = default)
        => Task.Run(() => Create(inputPath, targetCrs, progress, token), token);

    private static string Create(string inputPath, string targetCrs, IProgress<int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string input = Path.GetFullPath(inputPath);
        if (!File.Exists(input)) throw new FileNotFoundException("原始影像不存在。", input);
        if (!SpatialReferenceHelper.TryParse(targetCrs, out var target, out string error) || target == null ||
            target.Type is not ("地理坐标系" or "投影坐标系"))
            throw new InvalidDataException(string.IsNullOrEmpty(error) ? "目标坐标系无效。" : error);
        string directory = Path.Combine(CacheRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string warpedPath = Path.Combine(directory, "warped.vrt");
        string viewPath = Path.Combine(directory, "view.vrt");
        try
        {
            progress?.Report(5);
            using var source = Gdal.Open(input, Access.GA_ReadOnly)
                ?? throw new InvalidDataException("无法打开原始影像。");
            if (string.IsNullOrWhiteSpace(source.GetProjection()))
                throw new InvalidDataException("原始影像没有坐标系，不能直接进行按需重投影显示。");
            using var warpOptions = new GDALWarpAppOptions(["-of", "VRT", "-t_srs", target.CanonicalInput,
                "-r", "bilinear", "-dstalpha", "-wm", "128", "-wo", "NUM_THREADS=2"]);
            using (var warped = Gdal.Warp(warpedPath, [source], warpOptions,
                (_, _, _) => token.IsCancellationRequested ? 0 : 1, null))
            {
                token.ThrowIfCancellationRequested();
                if (warped == null) throw new InvalidDataException("无法建立按需重投影网格。");
                int alpha = 0;
                for (int bandIndex = 1; bandIndex <= warped.RasterCount; bandIndex++)
                {
                    using var band = warped.GetRasterBand(bandIndex);
                    if (band.GetRasterColorInterpretation() == ColorInterp.GCI_AlphaBand) alpha = bandIndex;
                }
                if (alpha == 0) throw new InvalidDataException("按需重投影未建立有效区域掩膜。");
                warped.FlushCache();
                progress?.Report(60);
                // Keep exactly the original data bands; expose warp coverage as
                // a mask, not an extra data band in the layer/fusion dialogs.
                var arguments = new List<string> { "-of", "VRT" };
                for (int index = 1; index <= source.RasterCount; index++)
                { arguments.Add("-b"); arguments.Add(index.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
                arguments.Add("-mask"); arguments.Add(alpha.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using var translateOptions = new GDALTranslateOptions(arguments.ToArray());
                using var view = Gdal.wrapper_GDALTranslate(viewPath, warped, translateOptions,
                    (_, _, _) => token.IsCancellationRequested ? 0 : 1, null)
                    ?? throw new InvalidDataException("无法建立显示图层。");
                view.SetMetadataItem("GEOVISION_DISPLAY_VRT", "YES", "");
                view.SetMetadataItem("GEOVISION_SOURCE_PATH", input, "");
                view.FlushCache();
            }
            token.ThrowIfCancellationRequested();
            using (var verification = Gdal.Open(viewPath, Access.GA_ReadOnly))
            {
                if (verification == null || verification.RasterCount != source.RasterCount ||
                    !SpatialReferenceHelper.AreSame(verification.GetProjection(), target.CanonicalInput))
                    throw new InvalidDataException("按需重投影图层校验失败。");
            }
            progress?.Report(100);
            return viewPath;
        }
        catch
        {
            DeleteCache(viewPath);
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    public static void DeleteCache(string path)
    {
        string full = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(full);
        if (directory == null || Path.GetFileName(full) != "view.vrt" ||
            !Guid.TryParseExact(Path.GetFileName(directory), "N", out _) ||
            !string.Equals(Path.GetDirectoryName(directory), Path.GetFullPath(CacheRoot), StringComparison.OrdinalIgnoreCase)) return;
        // Only our two named artifacts and their GDAL sidecars, never source data.
        foreach (string name in new[] { "view.vrt", "warped.vrt" })
            foreach (string suffix in new[] { "", ".aux.xml", ".ovr", ".msk", ".geovision-stretch.json" })
                RasterOutputCommit.TryDelete(Path.Combine(directory, name + suffix));
        try { Directory.Delete(directory, recursive: false); } catch { }
    }
}

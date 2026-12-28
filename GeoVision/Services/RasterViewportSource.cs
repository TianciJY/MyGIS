using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OSGeo.GDAL;

namespace GeoVision.Services;

public sealed record RasterViewportSource(string Path, int RasterWidth, int RasterHeight,
    int PreviewWidth, int PreviewHeight, double[] GeoTransform, string Projection, BitmapSource Bitmap,
    RasterRendererType Renderer, int[] Bands, StretchParameters Stretch)
{
    public static RasterViewportSource Open(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var dataset = Gdal.Open(path, Access.GA_ReadOnly)
            ?? throw new InvalidDataException($"无法打开影像：{path}");
        int width = dataset.RasterXSize, height = dataset.RasterYSize;
        if (width <= 0 || height <= 0 || dataset.RasterCount <= 0)
            throw new InvalidDataException("影像没有有效像元。");
        var transform = new double[6]; dataset.GetGeoTransform(transform);
        if (transform.Any(v => !double.IsFinite(v)) ||
            Math.Abs(transform[1] * transform[5] - transform[2] * transform[4]) < 1e-30)
            throw new InvalidDataException("影像地理变换无效。");
        var type = RasterRenderer.DetermineRendererType(dataset, dataset.RasterCount);
        int[] bands = type == RasterRendererType.Rgb ? RasterRenderer.SelectDisplayBands(dataset, dataset.RasterCount) : [1];
        var stretch = RasterRenderer.ComputeDisplayStretchParameters(dataset, bands, type,
            StretchType.PercentClip, token);
        double ratio = Math.Min(1, 1800d / Math.Max(width, height));
        int previewWidth = Math.Max(1, (int)Math.Round(width * ratio));
        int previewHeight = Math.Max(1, (int)Math.Round(height * ratio));
        var bitmap = Render(dataset, bands, stretch, type,
            new RasterViewportWindow(0, 0, width, height, previewWidth, previewHeight), token);
        return new RasterViewportSource(System.IO.Path.GetFullPath(path), width, height, previewWidth,
            previewHeight, transform, dataset.GetProjection() ?? "", bitmap, type, bands, stretch);
    }

    public RasterViewportFrame Read(RasterViewportWindow window, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (window.X < 0 || window.Y < 0 || window.Width <= 0 || window.Height <= 0 ||
            (long)window.X + window.Width > RasterWidth || (long)window.Y + window.Height > RasterHeight ||
            window.OutputWidth is < 1 or > 2048 || window.OutputHeight is < 1 or > 2048)
            throw new ArgumentOutOfRangeException(nameof(window));
        // Each worker owns its GDAL handle. No concurrent access to a UI/source
        // dataset and no full-resolution, full-scene array is allocated.
        using var dataset = Gdal.Open(Path, Access.GA_ReadOnly)
            ?? throw new IOException("源影像不可用，请检查磁盘连接。");
        if (dataset.RasterXSize != RasterWidth || dataset.RasterYSize != RasterHeight)
            throw new IOException("源影像尺寸已变化，请重新加载双视图。");
        return new RasterViewportFrame(window, Render(dataset, Bands, Stretch, Renderer, window, token));
    }

    private static BitmapSource Render(Dataset dataset, int[] bands, StretchParameters stretch,
        RasterRendererType type, RasterViewportWindow window, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] rgba = RasterRenderer.RenderToRgba(dataset, bands, stretch, type,
            window.X, window.Y, window.Width, window.Height, window.OutputWidth, window.OutputHeight);
        token.ThrowIfCancellationRequested();
        for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
        var bitmap = BitmapSource.Create(window.OutputWidth, window.OutputHeight, 96, 96,
            PixelFormats.Bgra32, null, rgba, window.OutputWidth * 4);
        bitmap.Freeze();
        return bitmap;
    }

    public RasterViewportWindow? Plan(double horizontalOffset, double verticalOffset, double viewportWidth,
        double viewportHeight, double scale, double dpiX = 1, double dpiY = 1)
    {
        if (!double.IsFinite(scale) || scale <= 0 || viewportWidth <= 0 || viewportHeight <= 0) return null;
        const double margin = 48;
        double sourcePerDipX = RasterWidth / (PreviewWidth * scale);
        double sourcePerDipY = RasterHeight / (PreviewHeight * scale);
        int left = (int)Math.Clamp(Math.Floor((horizontalOffset - margin) * sourcePerDipX), 0, RasterWidth);
        int top = (int)Math.Clamp(Math.Floor((verticalOffset - margin) * sourcePerDipY), 0, RasterHeight);
        int right = (int)Math.Clamp(Math.Ceiling((horizontalOffset + viewportWidth + margin) * sourcePerDipX), 0, RasterWidth);
        int bottom = (int)Math.Clamp(Math.Ceiling((verticalOffset + viewportHeight + margin) * sourcePerDipY), 0, RasterHeight);
        if (right <= left || bottom <= top) return null;
        int width = right - left, height = bottom - top;
        // At >= native resolution read exactly the original samples. At lower
        // magnifications GDAL selects appropriate overviews; never upsample here.
        int outWidth = Math.Clamp((int)Math.Ceiling(width / sourcePerDipX * dpiX), 1, width);
        int outHeight = Math.Clamp((int)Math.Ceiling(height / sourcePerDipY * dpiY), 1, height);
        double cap = Math.Min(1, 2048d / Math.Max(outWidth, outHeight));
        return new RasterViewportWindow(left, top, width, height,
            Math.Max(1, (int)Math.Ceiling(outWidth * cap)), Math.Max(1, (int)Math.Ceiling(outHeight * cap)));
    }
}

public sealed record RasterViewportWindow(int X, int Y, int Width, int Height, int OutputWidth, int OutputHeight)
{
    public bool IsNative => Width == OutputWidth && Height == OutputHeight;
}
public sealed record RasterViewportFrame(RasterViewportWindow Window, BitmapSource Bitmap);

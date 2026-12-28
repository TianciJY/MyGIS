using System.Buffers;
using System.IO;
using OSGeo.GDAL;

namespace GeoVision.Services
{
    public sealed record RasterDefineProjectionRequest(
        string InputPath,
        string OutputPath,
        string TargetCrs,
        string TargetWkt,
        bool InPlace,
        bool LoadResult);

    public static class RasterDefineProjectionService
    {
        private const int BufferSize = 8 * 1024 * 1024;

        public static async Task RunAsync(
            RasterDefineProjectionRequest request,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string inputPath = Path.GetFullPath(request.InputPath);
            string targetPath = Path.GetFullPath(request.InPlace ? request.InputPath : request.OutputPath);
            if (!File.Exists(inputPath)) throw new FileNotFoundException("输入影像不存在。", inputPath);
            if (!request.InPlace && string.Equals(inputPath, targetPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("创建新影像时不能覆盖输入影像。");
            using (var source = Gdal.Open(inputPath, Access.GA_ReadOnly)
                ?? throw new InvalidDataException("无法读取源影像。"))
                Helpers.RasterGeoreferenceGuard.ValidateDefinition(source);
            string? directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new InvalidOperationException("输出路径没有有效的文件夹。");
            Directory.CreateDirectory(directory);

            string tempPath = Path.Combine(
                directory,
                $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.define.tmp.tif");
            try
            {
                await CopyWithProgressAsync(request.InputPath, tempPath, progress, cancellationToken);
                // Copy the mask before committing, so a copy error cannot leave
                // a new raster paired with the previous output's mask.
                if (File.Exists(request.InputPath + ".msk"))
                    await CopyWithProgressAsync(request.InputPath + ".msk", tempPath + ".msk", null, cancellationToken);
                if (File.Exists(request.InputPath + ".aux.xml"))
                    await CopyWithProgressAsync(request.InputPath + ".aux.xml", tempPath + ".aux.xml", null, cancellationToken);

                await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var source = Gdal.Open(request.InputPath, Access.GA_ReadOnly)
                        ?? throw new InvalidDataException("无法读取源影像地理信息。");
                    using var dataset = Gdal.Open(tempPath, Access.GA_Update)
                        ?? throw new InvalidDataException("GDAL 无法以更新模式打开临时影像。");
                    var transform = new double[6];
                    source.GetGeoTransform(transform);
                    if (!transform.SequenceEqual(new double[] { 0, 1, 0, 0, 0, 1 }))
                        dataset.SetGeoTransform(transform); // Includes PAM-derived transforms.
                    // RPB may exist only as a sidecar next to the original name.
                    // Embed its RPC domain in the copy before renaming the TIFF.
                    string[] rpc = source.GetMetadata("RPC") ?? [];
                    if (rpc.Length > 0 && dataset.SetMetadata(rpc, "RPC") != CPLErr.CE_None)
                        throw new InvalidDataException("无法保留源影像的 RPC 信息，原文件未修改。");
                    if (dataset.SetProjection(request.TargetWkt) != CPLErr.CE_None)
                        throw new InvalidOperationException("GDAL 写入坐标系定义失败。");
                    dataset.FlushCache();
                });
                using (var verification = Gdal.Open(tempPath, Access.GA_ReadOnly))
                {
                    if (verification == null || !Helpers.SpatialReferenceHelper.AreSame(
                            verification.GetProjection(), request.TargetWkt))
                        throw new InvalidDataException("输出坐标系校验失败，原文件未被替换。");
                }
                progress?.Report(95);

                cancellationToken.ThrowIfCancellationRequested();
                RasterOutputCommit.Commit(tempPath, targetPath);
                progress?.Report(100);
            }
            catch
            {
                TryDelete(tempPath);
                TryDelete(tempPath + ".msk");
                TryDelete(tempPath + ".aux.xml");
                throw;
            }
        }

        private static async Task CopyWithProgressAsync(
            string sourcePath,
            string targetPath,
            IProgress<int>? progress,
            CancellationToken cancellationToken)
        {
            long totalBytes = new FileInfo(sourcePath).Length;
            long copiedBytes = 0;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                await using var source = new FileStream(
                    sourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var target = new FileStream(
                    targetPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                    if (read == 0)
                        break;
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    copiedBytes += read;
                    int percent = totalBytes <= 0
                        ? 90
                        : Math.Clamp((int)(copiedBytes * 90L / totalBytes), 0, 90);
                    progress?.Report(percent);
                }
                await target.FlushAsync(cancellationToken);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup only.
            }
        }
    }
}

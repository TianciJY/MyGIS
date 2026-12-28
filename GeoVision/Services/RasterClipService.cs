using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Mapsui;

namespace GeoVision.Services
{
    public static class RasterClipService
    {
        private static readonly Regex ProgressRegex = new(@"\bClip:\s*(\d+)%", RegexOptions.Compiled);
        public static async Task RunExtentAsync(
            string rasterPath,
            string outputPath,
            MRect bounds,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            await RunAsync(
                rasterPath,
                outputPath,
                "extent",
                bounds,
                null, progress, cancellationToken);
        }

        public static async Task RunCutlineAsync(
            string rasterPath,
            string outputPath,
            string cutlineJsonPath,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            await RunAsync(
                rasterPath,
                outputPath,
                "cutline",
                null,
                cutlineJsonPath, progress, cancellationToken);
        }

        public static Task RunRasterBoundaryAsync(
            string rasterPath, string outputPath, string referenceRasterPath,
            bool validOnly = false, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(rasterPath, outputPath, "raster", null, null, progress,
                cancellationToken, referenceRasterPath, validOnly);

        private static async Task RunAsync(
            string rasterPath,
            string outputPath,
            string mode,
            MRect? bounds,
            string? cutlineJsonPath,
            IProgress<int>? progress,
            CancellationToken cancellationToken,
            string? referenceRasterPath = null,
            bool referenceValidOnly = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string inputFullPath = Path.GetFullPath(rasterPath);
            string outputFullPath = Path.GetFullPath(outputPath);
            if (!File.Exists(inputFullPath))
                throw new FileNotFoundException("输入影像不存在。", inputFullPath);
            if (string.Equals(inputFullPath, outputFullPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("输出文件不能覆盖输入影像。");
            if (mode == "cutline" &&
                (string.IsNullOrWhiteSpace(cutlineJsonPath) || !File.Exists(cutlineJsonPath)))
                throw new FileNotFoundException("找不到裁剪边界文件。", cutlineJsonPath);
            if (mode == "raster")
            {
                if (string.IsNullOrWhiteSpace(referenceRasterPath) || !File.Exists(referenceRasterPath))
                    throw new FileNotFoundException("找不到参考栅格文件。", referenceRasterPath);
                referenceRasterPath = Path.GetFullPath(referenceRasterPath);
                if (string.Equals(referenceRasterPath, outputFullPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("输出文件不能覆盖参考栅格。");
            }

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string pythonPath = RasterReprojectionService.GetPythonPath();
            string outputDirectory = Path.GetDirectoryName(outputFullPath)!;
            Directory.CreateDirectory(outputDirectory);
            string cancelFile = Path.Combine(outputDirectory, $".geovision-clip-{Guid.NewGuid():N}.cancel");

            string scriptPath = Path.Combine(baseDir, "Scripts", "raster_clip.py");
            if (!File.Exists(scriptPath))
                throw new FileNotFoundException("找不到影像裁剪脚本。", scriptPath);

            var startInfo = new ProcessStartInfo
            {
                FileName = pythonPath,
                WorkingDirectory = Path.GetDirectoryName(scriptPath)!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            startInfo.ArgumentList.Add("-X"); startInfo.ArgumentList.Add("utf8");
            startInfo.ArgumentList.Add(scriptPath);
            startInfo.ArgumentList.Add("--input");
            startInfo.ArgumentList.Add(inputFullPath);
            startInfo.ArgumentList.Add("--output");
            startInfo.ArgumentList.Add(outputFullPath);
            startInfo.ArgumentList.Add("--mode");
            startInfo.ArgumentList.Add(mode);
            startInfo.ArgumentList.Add("--cancel-file");
            startInfo.ArgumentList.Add(cancelFile);
            if (referenceRasterPath != null)
            {
                startInfo.ArgumentList.Add("--reference-raster");
                startInfo.ArgumentList.Add(referenceRasterPath);
                if (referenceValidOnly) startInfo.ArgumentList.Add("--reference-valid-only");
            }

            if (bounds != null)
            {
                startInfo.ArgumentList.Add("--bounds");
                startInfo.ArgumentList.Add(bounds.MinX.ToString("R", CultureInfo.InvariantCulture));
                startInfo.ArgumentList.Add(bounds.MinY.ToString("R", CultureInfo.InvariantCulture));
                startInfo.ArgumentList.Add(bounds.MaxX.ToString("R", CultureInfo.InvariantCulture));
                startInfo.ArgumentList.Add(bounds.MaxY.ToString("R", CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrWhiteSpace(cutlineJsonPath))
            {
                startInfo.ArgumentList.Add("--cutline-json");
                startInfo.ArgumentList.Add(cutlineJsonPath);
            }

            using var process = new Process { StartInfo = startInfo };
            var output = new ProcessOutputBuffer();
            process.OutputDataReceived += (_, e) =>
            {
                output.AppendLine(e.Data);
                if (e.Data == null) return;
                var match = ProgressRegex.Match(e.Data);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int percent))
                    progress?.Report(Math.Clamp(percent, 0, 100));
            };
            process.ErrorDataReceived += (_, e) => output.AppendLine(e.Data);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!process.Start()) throw new InvalidOperationException("无法启动影像裁剪进程。");
                using var registration = cancellationToken.Register(() =>
                {
                    try { File.WriteAllText(cancelFile, "cancel"); } catch { }
                });
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                await process.WaitForExitAsync();
                process.WaitForExit();
                cancellationToken.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(output.Length == 0
                        ? $"影像裁剪失败，退出码 {process.ExitCode}。" : output.ToString().Trim());
                if (!File.Exists(outputFullPath))
                    throw new FileNotFoundException("裁剪进程结束，但没有生成输出文件。", outputFullPath);
            }
            finally { RasterOutputCommit.TryDelete(cancelFile); }
        }
    }
}

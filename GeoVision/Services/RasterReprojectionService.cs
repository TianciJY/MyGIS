using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace GeoVision.Services
{
    public sealed record RasterReprojectionRequest(
        string InputPath,
        string OutputPath,
        string TargetCrs,
        string Resampling,
        double? Resolution,
        bool LoadResult);

    public static class RasterReprojectionService
    {
        public sealed record OutputEstimate(int Width, int Height, double PixelX, double PixelY,
            long EstimatedBytes, long FreeBytes, long RecommendedBytes);

        public static async Task<OutputEstimate> EstimateAsync(string input, string output, string target,
            double? resolution, CancellationToken token = default)
        {
            var info = new ProcessStartInfo(GetPythonPath())
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.ArgumentList.Add("-X"); info.ArgumentList.Add("utf8");
            foreach (string arg in new[] { GetScriptPath(), "--inspect", "--input", input,
                "--output", output, "--target-crs", target }) info.ArgumentList.Add(arg);
            if (resolution.HasValue)
            {
                info.ArgumentList.Add("--resolution");
                info.ArgumentList.Add(resolution.Value.ToString("R", CultureInfo.InvariantCulture));
            }
            using var process = new Process { StartInfo = info };
            token.ThrowIfCancellationRequested();
            if (!process.Start()) throw new IOException("无法启动输出网格预估。");
            using var registration = token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
            });
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(token);
            string result = await stdout;
            string error = await stderr;
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new InvalidDataException(FriendlyWorkerError(error));
            return JsonSerializer.Deserialize<OutputEstimate>(result)
                ?? throw new InvalidDataException("未获得有效的输出网格预估。");
        }

        private static readonly Regex ProgressRegex = new(
            @"\bReproject:\s*(?<percent>\d+(?:\.\d+)?)%",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string GetPythonPath()
        {
            for (DirectoryInfo? directory = new(AppDomain.CurrentDomain.BaseDirectory);
                 directory != null; directory = directory.Parent)
            {
                string bundled = Path.Combine(directory.FullName, "python_env", "runtime", "python", "python.exe");
                if (File.Exists(bundled)) return bundled;
            }
            return "python";
        }

        public static string GetScriptPath()
            => Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "Scripts", "raster_reproject.py");

        public static async Task RunAsync(
            RasterReprojectionRequest request,
            Action<Process>? onProcessCreated = null,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string inputPath = Path.GetFullPath(request.InputPath);
            string outputPath = Path.GetFullPath(request.OutputPath);
            if (!File.Exists(inputPath))
                throw new FileNotFoundException("输入影像不存在。", inputPath);
            if (string.Equals(inputPath, outputPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("输出文件不能覆盖输入影像。");

            string scriptPath = GetScriptPath();
            if (!File.Exists(scriptPath))
                throw new FileNotFoundException("找不到影像重投影脚本。", scriptPath);

            string? outputDirectory = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrWhiteSpace(outputDirectory))
                throw new InvalidOperationException("输出路径没有有效的文件夹。");
            Directory.CreateDirectory(outputDirectory);
            string cancelFile = Path.Combine(outputDirectory, $".geovision-reproject-{Guid.NewGuid():N}.cancel");

            var startInfo = new ProcessStartInfo
            {
                FileName = GetPythonPath(),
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
            startInfo.ArgumentList.Add(inputPath);
            startInfo.ArgumentList.Add("--output");
            startInfo.ArgumentList.Add(outputPath);
            startInfo.ArgumentList.Add("--target-crs");
            startInfo.ArgumentList.Add(request.TargetCrs);
            startInfo.ArgumentList.Add("--resampling");
            startInfo.ArgumentList.Add(request.Resampling);
            startInfo.ArgumentList.Add("--cancel-file");
            startInfo.ArgumentList.Add(cancelFile);
            if (request.Resolution.HasValue)
            {
                startInfo.ArgumentList.Add("--resolution");
                startInfo.ArgumentList.Add(
                    request.Resolution.Value.ToString("R", CultureInfo.InvariantCulture));
            }

            using var process = new Process { StartInfo = startInfo };
            var output = new ProcessOutputBuffer();
            process.OutputDataReceived += (_, e) => AppendLine(output, e.Data, progress);
            process.ErrorDataReceived += (_, e) => AppendLine(output, e.Data, progress);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!process.Start())
                    throw new InvalidOperationException("无法启动影像重投影进程。");
                onProcessCreated?.Invoke(process);
                using var registration = cancellationToken.Register(() =>
                {
                    // Let the worker close datasets and remove staging files.
                    // In particular, never kill it during the final commit.
                    try { File.WriteAllText(cancelFile, "cancel"); }
                    catch { /* Output device may have been disconnected. */ }
                });
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                await process.WaitForExitAsync();
                process.WaitForExit();
                cancellationToken.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(output.Length == 0
                        ? $"影像重投影失败，退出码 {process.ExitCode}。" : FriendlyWorkerError(output.ToString()));

                if (!File.Exists(outputPath))
                    throw new FileNotFoundException("重投影进程结束，但没有生成输出文件。", outputPath);
            }
            finally { RasterOutputCommit.TryDelete(cancelFile); }
        }

        private static void AppendLine(
            ProcessOutputBuffer output,
            string? line,
            IProgress<int>? progress)
        {
            output.AppendLine(line);
            if (line == null || progress == null)
                return;

            var match = ProgressRegex.Match(line);
            if (!match.Success ||
                !double.TryParse(
                    match.Groups["percent"].Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double percent))
            {
                return;
            }

            progress.Report(Math.Clamp((int)Math.Round(percent), 0, 100));
        }

        private static string FriendlyWorkerError(string text)
        {
            System.Diagnostics.Debug.WriteLine(text);
            string? message = text.Split('\n').LastOrDefault(line =>
                line.StartsWith("ValueError:", StringComparison.Ordinal) ||
                line.StartsWith("OSError:", StringComparison.Ordinal) ||
                line.StartsWith("RuntimeError:", StringComparison.Ordinal));
            return message == null ? text.Trim() : message[(message.IndexOf(':') + 1)..].Trim();
        }
    }
}

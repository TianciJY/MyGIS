using System.IO;

namespace GeoVision.Services;

// Keep the previous raster until the final same-volume rename. Restore its
// companion files if committing the replacement fails.
internal static class RasterOutputCommit
{
    internal static readonly string[] Sidecars = [".msk", ".ovr", ".aux.xml", ".msk.ovr"];

    internal static void Commit(string staged, string destination)
    {
        string token = Guid.NewGuid().ToString("N");
        var backups = new List<(string path, string backup)>();
        var installed = new List<string>();
        try
        {
            foreach (string suffix in Sidecars)
            {
                string path = destination + suffix;
                if (!File.Exists(path)) continue;
                string backup = path + "." + token + ".backup";
                File.Move(path, backup);
                backups.Add((path, backup));
            }
            foreach (string suffix in new[] { ".msk", ".aux.xml" })
            {
                if (!File.Exists(staged + suffix)) continue;
                File.Move(staged + suffix, destination + suffix);
                installed.Add(destination + suffix);
            }
            File.Move(staged, destination, overwrite: true);
        }
        catch
        {
            foreach (string path in installed) File.Delete(path);
            foreach (var (path, backup) in backups.AsEnumerable().Reverse())
                File.Move(backup, path, overwrite: true);
            throw;
        }
        foreach (var (_, backup) in backups) TryDelete(backup);
    }

    internal static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* Keep recoverable backups if another reader holds them. */ }
    }
}

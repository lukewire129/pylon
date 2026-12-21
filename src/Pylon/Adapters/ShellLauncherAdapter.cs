using System.Diagnostics;
using System.IO;
using Pylon.Core.Services;

namespace Pylon.Adapters;

public sealed class ShellLauncherAdapter : IShellLauncherService
{
    public bool OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (!Directory.Exists(trimmed))
        {
            return false;
        }

        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            var startInfo = new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(fullPath);

            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ShellLauncherAdapter] Failed to open folder '{trimmed}': {ex.Message}");
            return false;
        }
    }

    public bool RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (!File.Exists(trimmed) && !Directory.Exists(trimmed))
        {
            return false;
        }

        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            var startInfo = new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
            {
                UseShellExecute = true
            };

            using var _ = Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ShellLauncherAdapter] Failed to reveal '{trimmed}': {ex.Message}");
            return false;
        }
    }
}

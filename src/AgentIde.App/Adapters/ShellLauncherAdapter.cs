using System.Diagnostics;
using System.IO;
using AgentIde.Core.Core.Services;

namespace AgentIde.App.Adapters;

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
            var startInfo = new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(trimmed);

            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ShellLauncherAdapter] Failed to open folder '{trimmed}': {ex.Message}");
            return false;
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Pylon.Core.Services;

namespace Pylon.Adapters;

public sealed class ShellLauncherAdapter : IShellLauncherService
{
    private const int ErrorNoAssociation = 1155;
    private const int ErrorCancelled = 1223;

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

    public bool OpenFileWithDefaultApp(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (!File.Exists(trimmed))
        {
            return false;
        }

        var fullPath = Path.GetFullPath(trimmed);
        var workingDir = Path.GetDirectoryName(fullPath) ?? string.Empty;

        try
        {
            var startInfo = new ProcessStartInfo(fullPath)
            {
                UseShellExecute = true,
                WorkingDirectory = workingDir
            };

            using var _ = Process.Start(startInfo);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorNoAssociation)
        {
            return TryShowOpenWithDialog(fullPath);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ShellLauncherAdapter] Failed to open file '{trimmed}': {ex.Message}");
            return false;
        }
    }

    private static bool TryShowOpenWithDialog(string fullPath)
    {
        try
        {
            var openAsInfo = new ProcessStartInfo(fullPath)
            {
                UseShellExecute = true,
                Verb = "openas"
            };
            using var _ = Process.Start(openAsInfo);
            return true;
        }
        catch
        {
            try
            {
                var rundllInfo = new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {fullPath}")
                {
                    UseShellExecute = false
                };
                using var process = Process.Start(rundllInfo);
                return process is not null;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ShellLauncherAdapter] Failed to show Open With dialog for '{fullPath}': {ex.Message}");
                return false;
            }
        }
    }
}

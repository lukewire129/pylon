namespace Pylon.Core.Services;

/// <summary>
/// Lightweight metadata snapshot of a file on disk used to detect whether a specific open tab's
/// backing file actually changed when a folder watcher fires.
/// </summary>
public readonly record struct DiskFileStamp(bool Exists, long LastWriteTicksUtc, long Length)
{
    public static DiskFileStamp Capture(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return default;
        }

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                return default;
            }

            return new DiskFileStamp(true, info.LastWriteTimeUtc.Ticks, info.Length);
        }
        catch
        {
            return default;
        }
    }
}

using Grove.Core.Core.Services;

namespace Grove.Tests;

public sealed class GroveCleanerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"grove-clean-{Guid.NewGuid():N}");
    private readonly DateTime _now = DateTime.UtcNow;

    public GroveCleanerTests() => Directory.CreateDirectory(Path.Combine(_root, "contexts"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Write(string relative, TimeSpan age)
    {
        var path = Path.Combine(_root, relative);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, _now - age);
        return path;
    }

    private IEnumerable<string> Found(IReadOnlySet<string>? owners) =>
        GroveCleaner.Find(_root, owners, _now).Select(i => Path.GetRelativePath(_root, i.Path).Replace('\\', '/'));

    [Fact]
    public void StateBackups_KeepNewestFive_AndNeverTouchStateOrTicketBackup()
    {
        for (var i = 0; i < 7; i++)
        {
            Write($"state.json.bak-0.0.{i}-to-0.0.{i + 1}", TimeSpan.FromDays(7 - i));
        }

        Write("state.json", TimeSpan.FromDays(100));
        Write("state.json.bak-tickets", TimeSpan.FromDays(100));

        Assert.Equal(["state.json.bak-0.0.0-to-0.0.1", "state.json.bak-0.0.1-to-0.0.2"], Found(new HashSet<string>()).Order());
    }

    [Fact]
    public void Logs_AreRemovedOnlyWhenOld()
    {
        Write("startup-error.log", TimeSpan.FromDays(30));
        Write("doctor-report.txt", TimeSpan.FromDays(1));

        Assert.Equal(["startup-error.log"], Found(new HashSet<string>()));
    }

    [Fact]
    public void Contexts_KeepOwnedAndRecentFiles_RemoveOldOrphans()
    {
        Write("contexts/wt-keep.md", TimeSpan.FromDays(30));
        Write("contexts/wt-keep.meta.json", TimeSpan.FromDays(30));
        Write("contexts/proj-proj-keep.md", TimeSpan.FromDays(30));
        Write("contexts/wt-gone.md", TimeSpan.FromDays(30));
        Write("contexts/wt-gone.meta.json", TimeSpan.FromDays(30));
        Write("contexts/wt-new.md", TimeSpan.FromHours(1));
        Write("contexts/notes.txt", TimeSpan.FromDays(30));

        var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "wt-keep", "proj-proj-keep" };

        Assert.Equal(["contexts/wt-gone.md", "contexts/wt-gone.meta.json"], Found(owners).Order());
    }

    [Fact]
    public void Contexts_AreLeftAloneWhenStateCouldNotBeRead()
    {
        Write("contexts/wt-gone.md", TimeSpan.FromDays(30));

        Assert.Empty(Found(null));
    }

    [Fact]
    public void Delete_RemovesFiles_AndReportsOnesItCouldNotDelete()
    {
        var gone = Write("contexts/wt-gone.md", TimeSpan.FromDays(30));
        var locked = Path.GetFullPath(Write("contexts/wt-locked.md", TimeSpan.FromDays(30)));
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        var failed = GroveCleaner.Delete(GroveCleaner.Find(_root, new HashSet<string>(), _now));

        Assert.False(File.Exists(gone));
        Assert.Equal([locked], failed);
    }
}

using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 1: Windows in-place overwrite of state.json while a reader holds FileShare.ReadWrite
/// (without FileShare.Delete) can expose a truncated file. Load treats unreadable JSON as missing
/// state, so a concurrent GUI/TUI start can wipe the workspace.
/// Expected if fixed: concurrent readers always observe complete JSON, and Load never returns null
/// for a file that was valid before the overlapping write.
/// </summary>
public sealed class Finding01StateOverwriteRaceTests
{
    [Fact]
    public async Task ConcurrentReadDuringSave_NeverObservesTruncatedOrUnreadableState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(MakeState("seed"));

            var corruptReads = 0;
            var nullLoads = 0;
            var observedLengths = new HashSet<long>();
            using var stop = new CancellationTokenSource();

            var reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        // Match a typical reader that allows writers but not delete/replace.
                        using var stream = new FileStream(
                            statePath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite);
                        using var ms = new MemoryStream();
                        stream.CopyTo(ms);
                        var bytes = ms.ToArray();
                        observedLengths.Add(bytes.Length);
                        if (bytes.Length == 0)
                        {
                            Interlocked.Increment(ref corruptReads);
                            continue;
                        }

                        try
                        {
                            using var doc = JsonDocument.Parse(bytes);
                            if (!doc.RootElement.TryGetProperty("schemaVersion", out _))
                            {
                                Interlocked.Increment(ref corruptReads);
                            }
                        }
                        catch (JsonException)
                        {
                            Interlocked.Increment(ref corruptReads);
                        }
                    }
                    catch (IOException)
                    {
                        // Sharing violation is acceptable; truncated JSON is not.
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            });

            var loader = Task.Run(() =>
            {
                var local = new JsonAppStateStore(statePath);
                while (!stop.IsCancellationRequested)
                {
                    if (local.Load() is null && File.Exists(statePath) && new FileInfo(statePath).Length > 0)
                    {
                        Interlocked.Increment(ref nullLoads);
                    }
                }
            });

            for (var i = 0; i < 80; i++)
            {
                store.Save(MakeState("writer-" + i + "-" + new string('x', 4000)));
            }

            stop.Cancel();
            await Task.WhenAll(reader, loader).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(
                corruptReads == 0 && nullLoads == 0,
                $"Finding 1: overlapping reads saw truncated/unreadable state.json. corruptReads={corruptReads}, nullLoads={nullLoads}, distinctLengths={observedLengths.Count}, lengths=[{string.Join(",", observedLengths.Take(12))}]");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SaveWhileReaderHoldsShareReadWrite_DoesNotLeaveUnreadableFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f1b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(MakeState("before"));
            var before = File.ReadAllText(statePath, Encoding.UTF8);
            Assert.False(string.IsNullOrWhiteSpace(before));

            using (var held = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                store.Save(MakeState("after-held-reader"));
            }

            var loaded = new JsonAppStateStore(statePath).Load();
            Assert.NotNull(loaded);
            Assert.Contains(loaded!.Bots, b => b.Name == "after-held-reader");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static AppPersistedState MakeState(string botName) => new(
        AppPersistedState.CurrentSchemaVersion,
        DateTimeOffset.UtcNow,
        [new BotModel("bot-1", botName, "role", AgentType.Claude, "desc", BotStatus.Idle, "")],
        [],
        [new ProjectModel("proj-1", "Demo", @"C:\demo", "main", "", IsRealPath: true)],
        [],
        [],
        [],
        new AppUiState(AppThemeMode.Dark, null, true, [], null));
}

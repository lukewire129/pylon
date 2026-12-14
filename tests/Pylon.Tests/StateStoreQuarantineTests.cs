using Pylon.Core.Services;

namespace Pylon.Tests;

public class StateStoreQuarantineTests
{
    [Fact]
    public void UnreadableStateFile_IsCopiedAside_BeforeAFreshStateOverwritesIt()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-state-corrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var statePath = Path.Combine(tempRoot, "state.json");
        const string broken = "{ \"schemaVersion\": 1, \"bots\": [ { \"id\": \"b1\" ";

        try
        {
            File.WriteAllText(statePath, broken);
            var store = new JsonAppStateStore(statePath);

            Assert.Null(store.Load());
            Assert.Null(store.Load()); // a second failed load must not add another copy

            var copies = Directory.GetFiles(tempRoot, "state.corrupt.*.json");
            var copy = Assert.Single(copies);
            Assert.Equal(broken, File.ReadAllText(copy));
            Assert.Equal(copy, store.LastQuarantinedStatePath);

            // The startup path writes a fresh state over the broken file; the copy must survive it.
            var state = new WorkspaceStateService(new GitService(), seedData: null, botHarnessService: null, appStateStore: store);
            Assert.False(state.HasLoadedPersistedState);
            Assert.NotNull(new JsonAppStateStore(statePath).Load());
            Assert.Equal(broken, File.ReadAllText(copy));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MissingStateFile_IsNotQuarantined()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-state-missing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var store = new JsonAppStateStore(Path.Combine(tempRoot, "state.json"));
            Assert.Null(store.Load());
            Assert.Null(store.LastQuarantinedStatePath);
            Assert.Empty(Directory.GetFiles(tempRoot));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}

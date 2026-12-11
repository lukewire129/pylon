using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;

namespace Grove.Tests;

public sealed class WorktreeContextCleanupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grove-ctx-cleanup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static WorktreeModel Wt(string id) =>
        new(id, "p1", "t1", "feat", "feat/x", @"C:\repo\.wt\feat", "", "", WorkStatus.InProgress, 0, 0, true);

    [Fact]
    public void Delete_RemovesSnapshotAndMeta()
    {
        var svc = new WorktreeContextService(_dir);
        svc.UpdateFromHook(Wt("w1"), AgentType.Claude, "s1", transcriptPath: null);
        Assert.NotNull(svc.GetSnapshot("w1"));

        svc.Delete("w1");

        Assert.Null(svc.GetSnapshot("w1"));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void DeleteWorktree_RaisesWorktreeDeleted()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var target = state.GetAllWorktrees().First();
        WorktreeModel? seen = null;
        state.WorktreeDeleted += (_, wt) => seen = wt;

        Assert.True(state.DeleteWorktree(target.Id));

        Assert.Equal(target.Id, seen?.Id);
    }
}

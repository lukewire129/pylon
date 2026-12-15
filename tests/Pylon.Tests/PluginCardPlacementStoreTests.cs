using Pylon.Core.Plugins.Cards;

namespace Pylon.Tests;

public sealed class PluginCardPlacementStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pylon-tests-" + Guid.NewGuid().ToString("N"));

    private PluginCardPlacementStore Load() => PluginCardPlacementStore.ForStateFile(Path.Combine(_dir, "state.json"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void ACardOpensInAWindowUntilTheUserMovesIt()
    {
        var store = Load();

        Assert.False(store.PrefersPanel("pr-traffic"));
        Assert.Empty(store.OpenInPanel);
    }

    [Fact]
    public void PanelCardsComeBackInOrderAfterARestart()
    {
        var store = Load();
        store.PutInPanel("usage-ledger");
        store.PutInPanel("attention-queue");
        store.PutInPanel("usage-ledger");

        Assert.Equal(["usage-ledger", "attention-queue"], Load().OpenInPanel);
    }

    [Fact]
    public void ClosingInThePanelKeepsThePanelAsItsPlace()
    {
        Load().PutInPanel("pr-traffic");
        Load().CloseInPanel("pr-traffic");

        Assert.Empty(Load().OpenInPanel);
        Assert.True(Load().PrefersPanel("pr-traffic"));
    }

    [Fact]
    public void MovingToAWindowForgetsThePanel()
    {
        Load().PutInPanel("pr-traffic");
        Load().PutInWindow("pr-traffic");

        Assert.Empty(Load().OpenInPanel);
        Assert.False(Load().PrefersPanel("pr-traffic"));
    }

    [Fact]
    public void ABrokenFileMeansWindows()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, PluginCardPlacementStore.FileName), "{ nope");

        Assert.Empty(Load().OpenInPanel);
        Assert.False(Load().PrefersPanel("pr-traffic"));
    }
}

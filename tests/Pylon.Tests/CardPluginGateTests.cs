using Pylon.Core.Domain;
using Pylon.Core.Plugins.AttentionQueue;
using Pylon.Core.Plugins.InstructionHealth;
using Pylon.Core.Plugins.PrTraffic;
using Pylon.Core.Plugins.SafetyScan;
using Pylon.Core.Plugins.UsageLedger;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;
using Xunit;

namespace Pylon.Tests;

/// <summary>
/// The core makes a summary for each of the newer cards. It must not scan folders or call gh / glab for a card
/// whose plugin the user never switched on.
/// </summary>
public sealed class CardPluginGateTests
{
    [Fact]
    public async Task EachCardSummary_AsksWhetherItsPluginIsOn_BeforeDoingAnything()
    {
        var git = new GitService();
        var state = new WorkspaceStateService(git, seedData: null);
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var shell = new MainShellViewModel(
            state, api, dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService()),
            new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()));
        try
        {
            var asked = new List<string>();
            shell.IsCardPluginOn = id =>
            {
                lock (asked) { asked.Add(id); }
                return false;
            };

            shell.PublishAttentionQueue();
            shell.PublishUsageLedger();
            await shell.PublishPrTrafficAsync();
            await shell.PublishInstructionHealthAsync();
            await shell.PublishSafetyScanAsync();

            Assert.Equal(
                [AttentionQueuePaths.PluginId, UsageLedgerPaths.PluginId, PrTrafficPaths.PluginId,
                 InstructionHealthPaths.PluginId, SafetyScanPaths.PluginId],
                asked);
        }
        finally
        {
            shell.Shutdown();
        }
    }
}

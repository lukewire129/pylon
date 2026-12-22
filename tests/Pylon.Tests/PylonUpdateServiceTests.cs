using Pylon.Core.Services;

namespace Pylon.Tests;

public sealed class PylonUpdateServiceTests
{
    [Fact]
    public void ComputeUpdatedPath_AddsDeduplicatesAndRemovesCaseInsensitively()
    {
        var initial = @"C:\Windows\System32;C:\Tools\";

        var added = PylonPathEnvironmentHelper.ComputeUpdatedPath(initial, @"C:\Users\me\AppData\Local\PylonCli\current\", add: true, out var changedAdd);
        Assert.True(changedAdd);
        Assert.Equal(@"C:\Windows\System32;C:\Tools\;C:\Users\me\AppData\Local\PylonCli\current", added);

        // Adding again with different casing/trailing slash is a no-op
        var dup = PylonPathEnvironmentHelper.ComputeUpdatedPath(added, @"c:\users\me\appdata\local\pyloncli\current\", add: true, out var changedDup);
        Assert.False(changedDup);
        Assert.Equal(added, dup);

        // Removing removes matching entry case-insensitively
        var removed = PylonPathEnvironmentHelper.ComputeUpdatedPath(added, @"c:\users\me\appdata\local\pyloncli\current", add: false, out var changedRemove);
        Assert.True(changedRemove);
        Assert.Equal(@"C:\Windows\System32;C:\Tools\", removed);

        // Removing missing entry is a no-op
        var removedAgain = PylonPathEnvironmentHelper.ComputeUpdatedPath(removed, @"c:\users\me\appdata\local\pyloncli\current", add: false, out var changedRemoveAgain);
        Assert.False(changedRemoveAgain);
        Assert.Equal(removed, removedAgain);
    }

    [Fact]
    public void BackupStateJson_CreatesBackupAndKeepsNewestFive()
    {
        var tempRoot = Directory.CreateTempSubdirectory("pylon-update-bak-");
        try
        {
            var statePath = Path.Combine(tempRoot.FullName, "state.json");
            File.WriteAllText(statePath, """{"works":[]}""");

            var baseTime = DateTime.UtcNow.AddMinutes(-20);
            for (var i = 1; i <= 7; i++)
            {
                var bak = PylonStateBackupHelper.BackupStateJson($"0.0.{i}", $"0.0.{i + 1}", tempRoot.FullName);
                Assert.NotNull(bak);
                File.SetLastWriteTimeUtc(bak!, baseTime.AddMinutes(i));
            }

            var remaining = Directory.GetFiles(tempRoot.FullName, "state.json.bak-*-to-*")
                .Select(Path.GetFileName)
                .OrderBy(n => n)
                .ToArray();

            Assert.Equal(5, remaining.Length);
            Assert.DoesNotContain("state.json.bak-0.0.1-to-0.0.2", remaining);
            Assert.DoesNotContain("state.json.bak-0.0.2-to-0.0.3", remaining);
            Assert.Contains("state.json.bak-0.0.7-to-0.0.8", remaining);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolvePrerelease_DetectsHyphenatedVersionsAndRespectsOverride()
    {
        Assert.False(PylonUpdateConfig.ResolvePrerelease("1.0.0", explicitOverride: false));
        Assert.True(PylonUpdateConfig.ResolvePrerelease("1.0.0", explicitOverride: true));
        Assert.True(PylonUpdateConfig.ResolvePrerelease("1.0.0-beta.1", explicitOverride: null));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ReturnsUnsupportedGracefully_WhenNotInstalledOrNoRepo()
    {
        var svc = new PylonUpdateService(PylonUpdateChannels.Cli, repoUrlOverride: string.Empty);
        var result = await svc.CheckForUpdatesAsync();

        Assert.False(result.IsSupported);
        Assert.False(result.IsUpdateAvailable);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void EnsureInstalledCliOnUserPath_LeavesThePathAloneForADevelopmentBuild()
    {
        // The test host has no Velopack sq.version beside it, like a development build of the app or CLI.
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "sq.version")));
        Assert.False(PylonPathEnvironmentHelper.EnsureInstalledCliOnUserPath());
    }

    [Fact]
    public void StripWaitPidArgs_RemovesWaitPidPairAndEqualsForm_WhilePreservingOtherFlags()
    {
        var stripped = PylonUpdateService.StripWaitPidArgs([
            "--silent", "apply", "--package", "a.nupkg", "--waitPid", "12345", "--norestart", "--rootDir", "C:\\app"
        ]);
        Assert.Equal(["--silent", "apply", "--package", "a.nupkg", "--norestart", "--rootDir", "C:\\app"], stripped);

        var strippedEquals = PylonUpdateService.StripWaitPidArgs([
            "--silent", "apply", "--waitPid=99999", "--package", "a.nupkg"
        ]);
        Assert.Equal(["--silent", "apply", "--package", "a.nupkg"], strippedEquals);
    }

    [Fact]
    public void SiblingUpdateService_ReadsInstalledVersionFromTargetVelopackDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tempRoot = Directory.CreateTempSubdirectory("pylon-sibling-vpk-");
        try
        {
            var currentDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "current"));
            Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "packages"));
            File.WriteAllText(Path.Combine(tempRoot.FullName, "Update.exe"), string.Empty);
            var exePath = Path.Combine(currentDir.FullName, "Pylon.exe");
            File.WriteAllText(exePath, string.Empty);
            File.WriteAllText(
                Path.Combine(currentDir.FullName, "sq.version"),
                """
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
                  <metadata>
                    <id>Pylon</id>
                    <version>0.0.5</version>
                    <authors>test</authors>
                    <description>test</description>
                    <channel>win-app</channel>
                  </metadata>
                </package>
                """);

            var svc = new PylonUpdateService(
                PylonUpdateChannels.App,
                repoUrlOverride: "https://github.com/example/pylon",
                targetExecutablePathOverride: exePath);

            Assert.True(svc.IsInstalled);
            Assert.Equal("0.0.5", svc.CurrentVersion);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }
}

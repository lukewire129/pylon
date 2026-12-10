using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;

namespace Grove.Tests;

public sealed class GroveDoctorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"grove-doctor-{Guid.NewGuid():N}");
    private readonly string _self;

    public GroveDoctorTests()
    {
        Directory.CreateDirectory(_dir);
        _self = Path.Combine(_dir, "grove.exe");
        File.WriteAllText(_self, string.Empty);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private GroveDoctorInput Input(
        string? stateJson = null,
        IReadOnlyList<GroveProcessInfo>? processes = null,
        bool hookCurrent = true,
        IReadOnlyList<string>? onPath = null)
    {
        var statePath = Path.Combine(_dir, "state.json");
        if (stateJson is null)
        {
            File.Delete(statePath);
        }
        else
        {
            File.WriteAllText(statePath, stateJson);
        }

        return new GroveDoctorInput(statePath, _self, "1.0.0+abc", processes ?? [], true, hookCurrent, true, onPath ?? [_self]);
    }

    private static DoctorFinding State(IReadOnlyList<DoctorFinding> f) => f.Single(x => x.Title == "저장 파일");

    [Fact]
    public void HealthyInstall_HasNoWarnings()
    {
        var findings = GroveDoctor.Check(Input($$"""{ "schemaVersion": {{AppPersistedState.CurrentSchemaVersion}}, "works": [] }"""));
        Assert.All(findings, f => Assert.Equal(DoctorLevel.Ok, f.Level));
        Assert.Equal(0, GroveDoctor.ExitCode(findings));
    }

    [Fact]
    public void StateFile_FlagsTicketFormat_NewerVersion_AndBrokenJson_ButNotOlderVersions()
    {
        Assert.Equal(DoctorLevel.Ok, State(GroveDoctor.Check(Input())).Level); // not created yet
        Assert.Equal(DoctorLevel.Ok, State(GroveDoctor.Check(Input("""{ "schemaVersion": 5, "works": [] }"""))).Level);

        var ticketFormat = GroveDoctor.Check(Input("""{ "schemaVersion": 5, "tickets": [] }"""));
        Assert.Equal(DoctorLevel.Error, State(ticketFormat).Level);
        Assert.Equal(2, GroveDoctor.ExitCode(ticketFormat));

        var newer = State(GroveDoctor.Check(Input($$"""{ "schemaVersion": {{AppPersistedState.CurrentSchemaVersion + 1}}, "works": [] }""")));
        Assert.Equal(DoctorLevel.Error, newer.Level);
        Assert.Contains("최신 버전", newer.Fix);

        Assert.Equal(DoctorLevel.Error, State(GroveDoctor.Check(Input("{ not json"))).Level);
    }

    [Fact]
    public void OtherGroveBuilds_AreWarnings_SameBuildIsNot()
    {
        var sameBuild = new GroveProcessInfo(10, @"C:\a\grove.exe", "1.0.0+abc", IsDaemon: false);
        Assert.All(GroveDoctor.Check(Input("""{ "schemaVersion": 6 }""", [sameBuild])), f => Assert.Equal(DoctorLevel.Ok, f.Level));

        var oldDaemon = new GroveProcessInfo(11, @"C:\dev\bin\Debug\grove.exe", "1.0.0+old", IsDaemon: true);
        var findings = GroveDoctor.Check(Input("""{ "schemaVersion": 6 }""", [sameBuild, oldDaemon]));
        var warn = Assert.Single(findings, f => f.Level == DoctorLevel.Warn);
        Assert.Contains("데몬 pid 11", warn.Detail);
        Assert.Contains("grove --daemon stop", warn.Fix);
        Assert.Equal(1, GroveDoctor.ExitCode(findings));
    }

    [Fact]
    public void StaleHook_AndADifferentGroveFirstOnPath_AreWarnings()
    {
        var other = Path.Combine(_dir, "other", "grove.exe");
        var findings = GroveDoctor.Check(Input("""{ "schemaVersion": 6 }""", hookCurrent: false, onPath: [other, _self]));

        Assert.Equal(DoctorLevel.Warn, findings.Single(f => f.Title == "에이전트 훅").Level);
        var path = findings.Single(f => f.Title == "PATH의 grove");
        Assert.Equal(DoctorLevel.Warn, path.Level);
        Assert.Contains(other, path.Detail);
    }

    [Fact]
    public void FindOnPath_ListsEachDirectoryOnceInOrder()
    {
        var second = Path.Combine(_dir, "b");
        Directory.CreateDirectory(second);
        File.WriteAllText(Path.Combine(second, "grove.exe"), string.Empty);

        var pathEnv = string.Join(Path.PathSeparator, _dir, Path.Combine(_dir, "missing"), second, _dir);
        Assert.Equal([_self, Path.Combine(second, "grove.exe")], GroveDoctor.FindOnPath("grove.exe", pathEnv));
    }
}

using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests;

public sealed class PylonDoctorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pylon-doctor-{Guid.NewGuid():N}");
    private readonly string _self;

    public PylonDoctorTests()
    {
        Directory.CreateDirectory(_dir);
        _self = Path.Combine(_dir, "pylon.exe");
        File.WriteAllText(_self, string.Empty);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private PylonDoctorInput Input(
        string? stateJson = null,
        IReadOnlyList<PylonProcessInfo>? processes = null,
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

        return new PylonDoctorInput(statePath, _self, "1.0.0+abc", processes ?? [], true, hookCurrent, true, onPath ?? [_self]);
    }

    private static DoctorFinding State(IReadOnlyList<DoctorFinding> f) => f.Single(x => x.Title == "저장 파일");

    [Fact]
    public void HealthyInstall_HasNoWarnings()
    {
        var findings = PylonDoctor.Check(Input($$"""{ "schemaVersion": {{AppPersistedState.CurrentSchemaVersion}}, "works": [] }"""));
        Assert.All(findings, f => Assert.Equal(DoctorLevel.Ok, f.Level));
        Assert.Equal(0, PylonDoctor.ExitCode(findings));
    }

    [Fact]
    public void StateFile_FlagsTicketFormat_NewerVersion_AndBrokenJson_ButNotOlderVersions()
    {
        Assert.Equal(DoctorLevel.Ok, State(PylonDoctor.Check(Input())).Level); // not created yet
        Assert.Equal(DoctorLevel.Ok, State(PylonDoctor.Check(Input("""{ "schemaVersion": 5, "works": [] }"""))).Level);

        var ticketFormat = PylonDoctor.Check(Input("""{ "schemaVersion": 5, "tickets": [] }"""));
        Assert.Equal(DoctorLevel.Error, State(ticketFormat).Level);
        Assert.Equal(2, PylonDoctor.ExitCode(ticketFormat));

        var newer = State(PylonDoctor.Check(Input($$"""{ "schemaVersion": {{AppPersistedState.CurrentSchemaVersion + 1}}, "works": [] }""")));
        Assert.Equal(DoctorLevel.Error, newer.Level);
        Assert.Contains("최신 버전", newer.Fix);

        Assert.Equal(DoctorLevel.Error, State(PylonDoctor.Check(Input("{ not json"))).Level);
    }

    [Fact]
    public void OtherPylonBuilds_AreWarnings_SameBuildIsNot()
    {
        var sameBuild = new PylonProcessInfo(10, @"C:\a\pylon.exe", "1.0.0+abc", IsDaemon: false);
        Assert.All(PylonDoctor.Check(Input("""{ "schemaVersion": 6 }""", [sameBuild])), f => Assert.Equal(DoctorLevel.Ok, f.Level));

        var oldDaemon = new PylonProcessInfo(11, @"C:\dev\bin\Debug\pylon.exe", "1.0.0+old", IsDaemon: true);
        var findings = PylonDoctor.Check(Input("""{ "schemaVersion": 6 }""", [sameBuild, oldDaemon]));
        var warn = Assert.Single(findings, f => f.Level == DoctorLevel.Warn);
        Assert.Contains("데몬 pid 11", warn.Detail);
        Assert.Contains("pylon --daemon stop", warn.Fix);
        Assert.Equal(1, PylonDoctor.ExitCode(findings));
    }

    [Fact]
    public void StaleHook_AndADifferentPylonFirstOnPath_AreWarnings()
    {
        var other = Path.Combine(_dir, "other", "pylon.exe");
        var findings = PylonDoctor.Check(Input("""{ "schemaVersion": 6 }""", hookCurrent: false, onPath: [other, _self]));

        Assert.Equal(DoctorLevel.Warn, findings.Single(f => f.Title == "에이전트 훅").Level);
        var path = findings.Single(f => f.Title == "PATH의 pylon");
        Assert.Equal(DoctorLevel.Warn, path.Level);
        Assert.Contains(other, path.Detail);
    }

    [Fact]
    public void FindOnPath_ListsEachDirectoryOnceInOrder()
    {
        var second = Path.Combine(_dir, "b");
        Directory.CreateDirectory(second);
        File.WriteAllText(Path.Combine(second, "pylon.exe"), string.Empty);

        var pathEnv = string.Join(Path.PathSeparator, _dir, Path.Combine(_dir, "missing"), second, _dir);
        Assert.Equal([_self, Path.Combine(second, "pylon.exe")], PylonDoctor.FindOnPath("pylon.exe", pathEnv));
    }
}

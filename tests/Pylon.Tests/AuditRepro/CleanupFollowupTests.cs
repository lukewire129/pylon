using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Regression tests for PR #65 break-test findings:
/// 1) Existing specialist bot harnesses with legacy HTTP API instructions (/api/projects, /api/works,
///    /api/worktrees, /api/hooks/agent) are migrated on upgrade/scaffold without clobbering user edits.
/// 2) README.md no longer claims a removed local HTTP API exists.
/// </summary>
public sealed class CleanupFollowupTests
{
    [Fact]
    public void ExistingSpecialistHarness_MigratesLegacyHttpApiGuidance_WhilePreservingUserEdits()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pylon-pr65-migrate-" + Guid.NewGuid().ToString("N"));
        var harnessDir = Path.Combine(tempRoot, "qa-bot");
        Directory.CreateDirectory(harnessDir);
        try
        {
            var agentsPath = Path.Combine(harnessDir, BotHarnessService.AgentsFileName);
            var soulPath = Path.Combine(harnessDir, BotHarnessService.SoulFileName);
            File.WriteAllText(agentsPath, """
                # AGENTS.md - QA Bot
                - 사용자 커스텀 규칙 유지
                - 프로젝트·작업·워크트리 현황 조회는 필요 시 Pylon 로컬 읽기 전용 API(`/api/projects`, `/api/works`, `/api/worktrees`)를 참고합니다.
                """);
            File.WriteAllText(soulPath, """
                # SOUL.md - QA Bot
                - 사용자 커스텀 성향 유지
                - 작업 실행은 작업(Work)·워크트리 단위 인터랙티브 터미널 세션 및 Pylon 훅 연동(`/api/works`, `/api/hooks/agent`)으로 상태를 추적합니다.
                """);

            var bot = new BotModel(
                "bot-qa-legacy",
                "QA Bot",
                "품질 검증",
                AgentType.Codex,
                "QA 전담",
                BotStatus.Idle,
                "대기",
                harnessDir,
                BotRolePreset.QA);

            var service = new BotHarnessService(tempRoot);
            var result = service.ScaffoldHarness(bot);

            Assert.Contains(agentsPath, result.PreservedFiles);
            Assert.Contains(soulPath, result.PreservedFiles);

            var updatedAgents = File.ReadAllText(agentsPath);
            var updatedSoul = File.ReadAllText(soulPath);

            Assert.Contains("사용자 커스텀 규칙 유지", updatedAgents);
            Assert.Contains("PYLON_PROJECTS", updatedAgents);
            Assert.DoesNotContain("/api/projects", updatedAgents, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/api/works", updatedAgents, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/api/worktrees", updatedAgents, StringComparison.OrdinalIgnoreCase);

            Assert.Contains("사용자 커스텀 성향 유지", updatedSoul);
            Assert.Contains("pylon-hooks", updatedSoul);
            Assert.DoesNotContain("/api/works", updatedSoul, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/api/hooks/agent", updatedSoul, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Readme_DoesNotDocumentRemovedLocalHttpApi()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? readmePath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "README.md");
            if (File.Exists(candidate))
            {
                readmePath = candidate;
                break;
            }

            dir = dir.Parent;
        }

        Assert.NotNull(readmePath);
        var readme = File.ReadAllText(readmePath!);
        Assert.DoesNotContain("로컬 HTTP API", readme, StringComparison.OrdinalIgnoreCase);
    }
}

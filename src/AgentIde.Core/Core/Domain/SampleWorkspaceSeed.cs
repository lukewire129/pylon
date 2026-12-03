namespace AgentIde.Core.Core.Domain;

public sealed record SeedData(
    List<BotModel> Bots,
    List<ProjectModel> Projects,
    List<WorktreeModel> Worktrees,
    List<SubtaskModel> Subtasks,
    List<TicketModel> Tickets,
    List<A2AEvent> A2AEvents,
    List<ProjectGroupModel>? ProjectGroups = null,
    List<WorkflowRuleModel>? WorkflowRules = null);

public static class SampleWorkspaceSeed
{
    public const string Ticket1Id = "ticket-1";
    public const string Ticket2Id = "ticket-2";
    public const string Ticket3Id = "ticket-3";

    public static BotModel CreateDefaultChiefBot(string? harnessPath = null)
    {
        var defaultBotsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agentide",
            "bots");
        var resolvedHarness = string.IsNullOrWhiteSpace(harnessPath)
            ? Path.Combine(defaultBotsRoot, "chief")
            : Path.GetFullPath(harnessPath.Trim());

        return new BotModel(
            DefaultBotIds.Chief,
            "메인 비서",
            "기본 대화 창구 · 업무 분류 · 전문 봇 위임",
            AgentType.Claude,
            "오너와 가장 먼저 대화하며 요구사항을 정리하고 업무 프로세스에 따라 전문 봇에게 작업을 위임합니다.",
            BotStatus.Idle,
            "대화 대기 중",
            resolvedHarness,
            BotRolePreset.Chief,
            LastWorkingDirectory: string.Empty,
            IsChief: true);
    }

    public static List<WorkflowRuleModel> CreateDefaultWorkflowRules()
    {
        return
        [
            new WorkflowRuleModel(
                "wf-design-review",
                "새 기능 설계 · 아키텍처 변경 요청",
                [
                    new WorkflowStepModel("bot-arch", "도메인 경계·API 계약 설계"),
                    new WorkflowStepModel("bot-qa", "회귀 테스트 및 경계값 검증")
                ],
                "구현 전 인터페이스 계약을 먼저 합의하고, 완료 후 QA 검증을 거칩니다.",
                IsEnabled: true,
                Order: 0),
            new WorkflowRuleModel(
                "wf-ui-revamp",
                "화면 레이아웃 · UI/UX 개선 요청",
                [
                    new WorkflowStepModel("bot-ui", "WPF·WebView2 화면 구현"),
                    new WorkflowStepModel("bot-qa", "다크/라이트 테마·최소 폭 검증")
                ],
                "테마 토큰만 사용하고 로딩·빈 상태·오류·오래된 데이터 4상태를 포함합니다.",
                IsEnabled: true,
                Order: 1),
            new WorkflowRuleModel(
                "wf-security-check",
                "인증 · 토큰 · 보안 정책 점검 요청",
                [
                    new WorkflowStepModel("bot-sec", "인증·토큰 보안 정책 점검"),
                    new WorkflowStepModel("bot-qa", "실패·재사용 경계 시나리오 테스트")
                ],
                "인증·권한 변경은 보안봇 검토 후 승인 게이트를 통과해야 합니다.",
                IsEnabled: true,
                Order: 2),
            new WorkflowRuleModel(
                "wf-release-cleanup",
                "작업 완료 · 빌드 확인 및 워크트리 정리",
                [
                    new WorkflowStepModel("bot-ci", "빌드 검증 및 완료 워크트리 정리")
                ],
                "단위 테스트 전량 통과 확인 후 완료된 워크트리를 안전하게 아카이브합니다.",
                IsEnabled: true,
                Order: 3)
        ];
    }

    public static SeedData Create(string? detectedRepoPath = null, string? botsRootDirectory = null)
    {
        var realRepoPath = ResolveRealRepoPath(detectedRepoPath);
        var hasRealRepo = Directory.Exists(realRepoPath);

        var defaultBotsRoot = !string.IsNullOrWhiteSpace(botsRootDirectory)
            ? Path.GetFullPath(botsRootDirectory.Trim())
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".agentide",
                "bots");

        var bots = new List<BotModel>
        {
            CreateDefaultChiefBot(Path.Combine(defaultBotsRoot, "chief")),
            new(
                "bot-arch",
                "아키텍트봇",
                "도메인 설계 · API 계약",
                AgentType.Claude,
                "결제 도메인 경계 분리 및 워크트리 간 인터페이스 정합성 검토",
                BotStatus.Working,
                "CheckoutPlatform 결제 서비스 경계 리팩토링",
                Path.Combine(defaultBotsRoot, "bot-arch"),
                BotRolePreset.Orchestrator),
            new(
                "bot-ui",
                "UI봇",
                "WPF · WebView2 UI",
                AgentType.Agy,
                "결제 수단 선택 화면 및 워크스페이스 그래프 인터랙션 구현",
                BotStatus.WaitingApproval,
                "카드 저장 스키마 마이그레이션 승인 대기",
                Path.Combine(defaultBotsRoot, "bot-ui"),
                BotRolePreset.Frontend),
            new(
                "bot-qa",
                "검증봇",
                "통합 테스트 · 회귀 검증",
                AgentType.Codex,
                "단위/E2E 회귀 테스트 작성 및 결제 실패 복구 시나리오 검증",
                BotStatus.Working,
                "토큰 만료 시나리오 E2E 스위트 실행",
                Path.Combine(defaultBotsRoot, "bot-qa"),
                BotRolePreset.QA),
            new(
                "bot-sec",
                "보안봇",
                "인증 · 토큰 회전",
                AgentType.Copilot,
                "OAuth 리프레시 토큰 회전 정책 및 세션 보안 헤더 점검",
                BotStatus.Working,
                "리프레시 토큰 재사용 탐지 로직 보강",
                Path.Combine(defaultBotsRoot, "bot-sec"),
                BotRolePreset.Backend),
            new(
                "bot-ci",
                "릴리스봇",
                "빌드 · 워크트리 정리",
                AgentType.ScriptOnly,
                "자동 빌드 검증 및 완료된 Git 워크트리 아카이브 스크립트 실행",
                BotStatus.Idle,
                "대기 중",
                Path.Combine(defaultBotsRoot, "bot-ci"),
                BotRolePreset.Custom)
        };

        var projectGroups = new List<ProjectGroupModel>
        {
            new(DefaultProjectGroupIds.Company, "회사 프로젝트", IsDefault: true),
            new(DefaultProjectGroupIds.Personal, "개인 프로젝트", IsDefault: true)
        };

        var projects = new List<ProjectModel>
        {
            new(
                "proj-checkout",
                "CheckoutPlatform",
                @"C:\workspaces\CheckoutPlatform",
                "main",
                "결제 승인·정산 코어 API 및 체크아웃 프론트엔드 저장소",
                false,
                DefaultProjectGroupIds.Company),
            new(
                "proj-agentide",
                "AgentIde",
                realRepoPath,
                "main",
                "멀티 봇 · Git Worktree 오케스트레이션 WPF IDE 저장소",
                hasRealRepo,
                DefaultProjectGroupIds.Personal),
            new(
                "proj-auth",
                "AuthGateway",
                @"C:\workspaces\AuthGateway",
                "main",
                "OAuth2 / OIDC 토큰 발급 및 리프레시 게이트웨이",
                false,
                DefaultProjectGroupIds.Company)
        };

        var worktrees = new List<WorktreeModel>
        {
            // 티켓 #1: CheckoutPlatform 아래 3개 워크트리 (같은 프로젝트 아래 다중 워크트리 시연)
            new(
                "wt-payment-core",
                "proj-checkout",
                Ticket1Id,
                "wt-payment-core",
                "feat/payment-core-split",
                @"C:\workspaces\CheckoutPlatform\.wt\payment-core",
                "bot-arch",
                "결제 승인 파이프라인과 PG 어댑터 인터페이스 분리 및 멱등키 도입",
                WorkStatus.InProgress,
                42,
                3,
                false,
                "PG 승인 타임아웃 재시도 시 중복 결제 차단 멱등키(Idempotency-Key) 경로를 디버깅하고 PG 어댑터 경계를 분리합니다."),
            new(
                "wt-payment-ui",
                "proj-checkout",
                Ticket1Id,
                "wt-payment-ui",
                "feat/checkout-ui-revamp",
                @"C:\workspaces\CheckoutPlatform\.wt\payment-ui",
                "bot-ui",
                "결제 수단 선택 카드 레이아웃 개편 및 간편결제 원클릭 흐름 적용",
                WorkStatus.PendingApproval,
                28,
                3,
                false,
                "결제 수단 전환 시 카드 토큰 저장 동의 배너 상태 꼬임 및 스키마 마이그레이션 반영 전후 UI 동작을 검증합니다."),
            new(
                "wt-payment-tests",
                "proj-checkout",
                Ticket1Id,
                "wt-payment-tests",
                "test/payment-regression",
                @"C:\workspaces\CheckoutPlatform\.wt\payment-tests",
                "bot-qa",
                "부분 취소·타임아웃 재시도 경계값 통합 테스트 케이스 구축",
                WorkStatus.Planned,
                11,
                2,
                false,
                "부분 환불 누적 금액 소수점 반올림 오차와 타임아웃 재시도 중복 호출 시나리오를 재현·디버깅하기 위한 테스트 전용 워크트리입니다."),
            // 티켓 #1: 실제 디스크 레포에 연결된 워크트리
            new(
                "wt-ide-main",
                "proj-agentide",
                Ticket1Id,
                "agentide-main",
                "main",
                realRepoPath,
                "bot-ui",
                "실제 AgentIde 로컬 워크트리 — 실시간 파일 트리, Git Diff, PowerShell 연동",
                WorkStatus.InProgress,
                19,
                2,
                hasRealRepo,
                "메인 비서·업무 프로세스 연동, 하네스 폴더 트리 및 티켓 활성 프로젝트 표시 기능을 실환경에서 점검합니다."),

            // 티켓 #2: AuthGateway 아래 2개 워크트리 + AgentIde 1개
            new(
                "wt-token-rotation",
                "proj-auth",
                Ticket2Id,
                "wt-token-rotation",
                "feat/refresh-token-rotation",
                @"C:\workspaces\AuthGateway\.wt\token-rotation",
                "bot-sec",
                "리프레시 토큰 1회용 회전 및 재사용 감지 시 패밀리 전체 폐기 구현",
                WorkStatus.InProgress,
                34,
                2,
                false,
                "만료된 리프레시 토큰 재사용 공격 탐지 시 동일 패밀리 세션을 즉시 무효화하고 401 응답 코드를 추적 디버깅합니다."),
            new(
                "wt-e2e-suite",
                "proj-auth",
                Ticket2Id,
                "wt-e2e-suite",
                "test/auth-e2e-renewal",
                @"C:\workspaces\AuthGateway\.wt\e2e-suite",
                "bot-qa",
                "동시 요청 경쟁 상태에서의 토큰 갱신 E2E 테스트 통과 확인",
                WorkStatus.Completed,
                16,
                2,
                false,
                "다중 API 동시 401 만료 상황에서 단일 갱신 락이 데드락 없이 모든 대기 요청을 재시도하는지 E2E 검증했습니다."),
            new(
                "wt-token-hooks",
                "proj-agentide",
                Ticket2Id,
                "wt-token-hooks",
                "feat/local-api-token",
                realRepoPath,
                "bot-ci",
                "로컬 Kestrel API 세션 토큰 환경변수 주입 및 헬스체크 스크립트 점검",
                WorkStatus.InProgress,
                8,
                1,
                hasRealRepo,
                "봇 터미널 실행 시 AGENTIDE_API·AGENTIDE_TOKEN 환경변수 주입과 로컬 Kestrel 인증 헤더 동작을 점검합니다."),

            // 티켓 #3: 완료된 티켓
            new(
                "wt-cli-cleanup",
                "proj-agentide",
                Ticket3Id,
                "wt-cli-cleanup",
                "chore/worktree-prune",
                realRepoPath,
                "bot-ci",
                "병합 완료된 임시 워크트리 자동 정리 및 로그 아카이브 완료",
                WorkStatus.Completed,
                24,
                1,
                hasRealRepo,
                "병합 완료된 임시 워크트리와 미사용 로컬 브랜치를 안전하게 정리하고 아카이브 로그를 검증했습니다.")
        };

        var subtasks = new List<SubtaskModel>
        {
            new("sub-1", Ticket1Id, "wt-payment-core", "bot-arch", "멱등키 저장소 인터페이스", "결제 요청 중복 방지를 위한 멱등키 계약 정의", WorkStatus.Completed, 14),
            new("sub-2", Ticket1Id, "wt-payment-core", "bot-arch", "PG 타임아웃 서킷브레이커", "외부 PG 응답 지연 시 폴백 전환 처리", WorkStatus.InProgress, 18),
            new("sub-3", Ticket1Id, "wt-payment-ui", "bot-ui", "카드 저장 동의 배너", "결제 카드 토큰 저장 동의 UI 및 스키마 변경 승인 요청", WorkStatus.PendingApproval, 12),
            new("sub-4", Ticket1Id, "wt-payment-ui", "bot-ui", "실패 오류 인라인 가이드", "잔액 부족·한도 초과 오류별 복구 버튼 표시", WorkStatus.Completed, 9),
            new("sub-5", Ticket1Id, "wt-payment-tests", "bot-qa", "부분 환불 경계값 시나리오", "소수점 및 부분 취소 누적 금액 검증", WorkStatus.Planned, 4),
            new("sub-6", Ticket1Id, "wt-ide-main", "bot-ui", "WebView2 그래프 브리지", "노드 클릭 시 오른쪽 인스펙터와 터미널 탭 연동", WorkStatus.InProgress, 11),
            new("sub-7", Ticket2Id, "wt-token-rotation", "bot-sec", "토큰 패밀리 무효화", "재사용 감지 시 전체 리프레시 체인 즉시 폐기", WorkStatus.InProgress, 15),
            new("sub-8", Ticket2Id, "wt-e2e-suite", "bot-qa", "동시 401 재시도 큐", "다중 API 동시 만료 시 단일 갱신 락 검증", WorkStatus.Completed, 6),
            new("sub-9", Ticket3Id, "wt-cli-cleanup", "bot-ci", "워크트리 프룬 리포트", "정리된 브랜치 목록 요약 출력", WorkStatus.Completed, 7)
        };

        var now = DateTimeOffset.Now;
        var tickets = new List<TicketModel>
        {
            new(
                Ticket1Id,
                "티켓 #1 · 결제 모듈 리팩토링 & UI 개편",
                "결제 코어 분리(3개 워크트리 병렬 진행) 및 AgentIde UI 연동을 동시 추진합니다.",
                WorkStatus.PendingApproval,
                true,
                "wt-payment-ui: 결제 카드 토큰 저장 스키마 마이그레이션 반영 승인 필요",
                ["bot-arch", "bot-ui", "bot-qa"],
                ["proj-checkout", "proj-agentide"],
                now.AddHours(-3)),
            new(
                Ticket2Id,
                "티켓 #2 · 로그인 토큰 갱신 & E2E 검증",
                "OAuth 리프레시 토큰 회전 보안 강화와 동시성 E2E 회귀 검증을 수행합니다.",
                WorkStatus.InProgress,
                false,
                null,
                ["bot-sec", "bot-qa", "bot-ci"],
                ["proj-auth", "proj-agentide"],
                now.AddHours(-1.5)),
            new(
                Ticket3Id,
                "티켓 #3 · 워크트리 자동 정리 및 CLI 연동",
                "완료된 작업 워크트리를 안전하게 정리하고 CLI 훅을 표준화했습니다.",
                WorkStatus.Completed,
                false,
                null,
                ["bot-arch", "bot-ci"],
                ["proj-agentide"],
                now.AddDays(-1))
        };

        var a2aEvents = new List<A2AEvent>
        {
            new("a2a-1", Ticket1Id, "bot-arch", "bot-ui", "PaymentIntentDto v2 스키마 공유 완료", now.AddMinutes(-8), true),
            new("a2a-2", Ticket1Id, "bot-ui", "bot-qa", "결제 수단 전환 UI 테스트 셀렉터 전달", now.AddMinutes(-3), true),
            new("a2a-3", Ticket2Id, "bot-sec", "bot-qa", "토큰 재사용 감지 401 에러 코드 확정", now.AddMinutes(-5), true)
        };

        var workflowRules = CreateDefaultWorkflowRules();

        return new SeedData(bots, projects, worktrees, subtasks, tickets, a2aEvents, projectGroups, workflowRules);
    }

    private static string ResolveRealRepoPath(string? detectedRepoPath)
    {
        if (!string.IsNullOrWhiteSpace(detectedRepoPath) && Directory.Exists(detectedRepoPath))
        {
            return detectedRepoPath;
        }

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var gitMarker = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(gitMarker) || File.Exists(gitMarker))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return Directory.GetCurrentDirectory();
    }
}

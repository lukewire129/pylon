using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public sealed record VirtualFileEntry(
    string RelativePath,
    string CurrentContent,
    string? PreviousContent,
    string? GitStatusCode,
    string? GitStatusLabel);

public static class DemoFileRepository
{
    private static readonly Dictionary<string, List<VirtualFileEntry>> WorktreeFiles = CreateSeedFiles();

    public static IReadOnlyList<VirtualFileEntry> GetFilesForWorktree(string worktreeId)
    {
        if (WorktreeFiles.TryGetValue(worktreeId, out var files))
        {
            return files;
        }

        return WorktreeFiles["wt-payment-core"];
    }

    public static VirtualFileEntry? FindFile(string worktreeId, string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var files = GetFilesForWorktree(worktreeId);
        foreach (var file in files)
        {
            if (string.Equals(file.RelativePath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        return null;
    }

    public static IReadOnlyList<FileTreeNode> BuildFileTree(string worktreeId, string rootDisplayPath)
    {
        var files = GetFilesForWorktree(worktreeId);
        var rootNodes = new List<FileTreeNode>();

        foreach (var file in files)
        {
            var segments = file.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            InsertPath(rootNodes, segments, 0, file, worktreeId, rootDisplayPath);
        }

        SortTree(rootNodes);
        return rootNodes;
    }

    private static void InsertPath(
        List<FileTreeNode> siblings,
        string[] segments,
        int index,
        VirtualFileEntry entry,
        string worktreeId,
        string rootDisplayPath)
    {
        var segment = segments[index];
        var isLast = index == segments.Length - 1;
        var currentRel = string.Join("/", segments.Take(index + 1));
        var currentFull = $"{rootDisplayPath}\\{currentRel.Replace('/', '\\')}";

        if (isLast)
        {
            siblings.Add(new FileTreeNode
            {
                Name = segment,
                FullPath = currentFull,
                RelativePath = currentRel,
                IsDirectory = false,
                IsVirtual = true,
                Extension = Path.GetExtension(segment),
                WorktreeId = worktreeId
            });
            return;
        }

        var existingDir = siblings.FirstOrDefault(
            n => n.IsDirectory && string.Equals(n.Name, segment, StringComparison.OrdinalIgnoreCase));

        if (existingDir is null)
        {
            existingDir = new FileTreeNode
            {
                Name = segment,
                FullPath = currentFull,
                RelativePath = currentRel,
                IsDirectory = true,
                IsVirtual = true,
                WorktreeId = worktreeId
            };
            siblings.Add(existingDir);
        }

        InsertPath(existingDir.Children, segments, index + 1, entry, worktreeId, rootDisplayPath);
    }

    private static void SortTree(List<FileTreeNode> nodes)
    {
        nodes.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
            {
                return a.IsDirectory ? -1 : 1;
            }

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        foreach (var node in nodes)
        {
            if (node.Children.Count > 0)
            {
                SortTree(node.Children);
            }
        }
    }

    private static Dictionary<string, List<VirtualFileEntry>> CreateSeedFiles()
    {
        return new Dictionary<string, List<VirtualFileEntry>>(StringComparer.OrdinalIgnoreCase)
        {
            ["wt-payment-core"] =
            [
                new(
                    "docs/architecture.md",
                    """
                    # 결제 모듈 리팩토링 설계서

                    ## 목표
                    - `PaymentOrchestrator`에서 PG 어댑터 종속성을 분리합니다.
                    - 모든 승인 요청에 **멱등키(`IdempotencyKey`)**를 강제합니다.
                    - 외부 PG 타임아웃 발생 시 서킷브레이커로 안전하게 폴백합니다.

                    ## 워크트리 분업 구조

                    | 워크트리 | 담당 봇 | 핵심 범위 |
                    |---|---|---|
                    | `wt-payment-core` | 아키텍트봇 (`claude`) | 도메인 서비스, 멱등키 저장소 |
                    | `wt-payment-ui` | UI봇 (`agy`) | 결제 수단 카드 UI, 동의 배너 |
                    | `wt-payment-tests` | 검증봇 (`codex`) | 부분 취소 · 타임아웃 통합 테스트 |

                    ## 체크리스트
                    1. `IPaymentGatewayClient` 타임아웃 4초 정책 적용
                    2. 중복 승인 요청 시 기존 영수증 스냅샷 반환
                    3. A2A 메시지로 `UI봇`에 v2 DTO 계약 전달 완료
                    """,
                    """
                    # 결제 모듈 리팩토링 설계서

                    ## 목표
                    - `PaymentOrchestrator`에서 PG 어댑터 종속성을 분리합니다.
                    - 외부 PG 타임아웃 처리를 정리합니다.
                    """,
                    "M",
                    "수정됨"),
                new(
                    "src/Payments/PaymentOrchestrator.cs",
                    """
                    namespace CheckoutPlatform.Payments;

                    public sealed class PaymentOrchestrator
                    {
                        private const int DefaultTimeoutSeconds = 4;
                        private readonly IIdempotencyStore _idempotencyStore;
                        private readonly IPaymentGatewayClient _gatewayClient;

                        public PaymentOrchestrator(
                            IIdempotencyStore idempotencyStore,
                            IPaymentGatewayClient gatewayClient)
                        {
                            _idempotencyStore = idempotencyStore;
                            _gatewayClient = gatewayClient;
                        }

                        public async Task<PaymentReceipt> AuthorizeAsync(
                            PaymentCommand command,
                            CancellationToken cancellationToken)
                        {
                            if (string.IsNullOrWhiteSpace(command.IdempotencyKey))
                            {
                                throw new ArgumentException("멱등키는 필수입니다.", nameof(command));
                            }

                            var cached = await _idempotencyStore.FindAsync(
                                command.IdempotencyKey,
                                cancellationToken);
                            if (cached is not null)
                            {
                                return cached;
                            }

                            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(DefaultTimeoutSeconds));

                            var receipt = await _gatewayClient.ChargeAsync(command, timeoutCts.Token);
                            await _idempotencyStore.SaveAsync(command.IdempotencyKey, receipt, cancellationToken);
                            return receipt;
                        }
                    }
                    """,
                    """
                    namespace CheckoutPlatform.Payments;

                    public sealed class PaymentOrchestrator
                    {
                        private readonly IPaymentGatewayClient _gatewayClient;

                        public PaymentOrchestrator(IPaymentGatewayClient gatewayClient)
                        {
                            _gatewayClient = gatewayClient;
                        }

                        public async Task<PaymentReceipt> AuthorizeAsync(
                            PaymentCommand command,
                            CancellationToken cancellationToken)
                        {
                            return await _gatewayClient.ChargeAsync(command, cancellationToken);
                        }
                    }
                    """,
                    "M",
                    "수정됨"),
                new(
                    "src/Payments/IIdempotencyStore.cs",
                    """
                    namespace CheckoutPlatform.Payments;

                    public interface IIdempotencyStore
                    {
                        Task<PaymentReceipt?> FindAsync(string key, CancellationToken cancellationToken);
                        Task SaveAsync(string key, PaymentReceipt receipt, CancellationToken cancellationToken);
                    }
                    """,
                    string.Empty,
                    "A",
                    "추가됨")
            ],
            ["wt-payment-ui"] =
            [
                new(
                    "docs/approval-request.md",
                    """
                    # 승인 요청: 결제 카드 토큰 저장 스키마 반영

                    > **승인 대상:** `wt-payment-ui` (`feat/checkout-ui-revamp`)

                    ## 변경 요약
                    - 결제 수단 선택 화면에 **간편결제 카드 저장 동의 배너**를 추가했습니다.
                    - 저장 동의 체크 시 `PaymentIntentDto.SaveCardToken` 필드가 서버로 전달됩니다.

                    ## 검토 포인트
                    - 기존 비회원 결제 흐름에는 영향이 없습니다.
                    - 잔액 부족 / 한도 초과 오류 시 모달 대신 **인라인 복구 가이드**가 노출됩니다.
                    """,
                    """
                    # 승인 요청 초안

                    - 결제 수단 선택 화면 UI 변경 예정
                    """,
                    "M",
                    "수정됨"),
                new(
                    "src/Checkout.UI/PaymentMethodSelector.xaml",
                    """
                    <UserControl x:Class="Checkout.UI.PaymentMethodSelector"
                                 xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                        <StackPanel Spacing="12">
                            <TextBlock Text="결제 수단 선택" FontSize="16" FontWeight="SemiBold" />
                            <CheckBox Content="다음 결제를 위해 카드 토큰 안전하게 저장"
                                      IsChecked="{Binding SaveCardToken}" />
                            <Border Visibility="{Binding HasInlineError, Converter={StaticResource BoolToVis}}"
                                    Padding="12">
                                <TextBlock Text="{Binding InlineErrorMessage}" />
                            </Border>
                        </StackPanel>
                    </UserControl>
                    """,
                    """
                    <UserControl x:Class="Checkout.UI.PaymentMethodSelector"
                                 xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                        <StackPanel>
                            <TextBlock Text="결제 수단" />
                        </StackPanel>
                    </UserControl>
                    """,
                    "M",
                    "수정됨"),
                new(
                    "src/Checkout.UI/PaymentMethodViewModel.cs",
                    """
                    namespace Checkout.UI;

                    public sealed class PaymentMethodViewModel
                    {
                        public bool SaveCardToken { get; set; }
                        public bool HasInlineError => !string.IsNullOrWhiteSpace(InlineErrorMessage);
                        public string? InlineErrorMessage { get; private set; }

                        public void ApplyFailure(string errorCode)
                        {
                            InlineErrorMessage = errorCode switch
                            {
                                "INSUFFICIENT_FUNDS" => "잔액이 부족합니다. 다른 결제 수단을 선택해 주세요.",
                                "LIMIT_EXCEEDED" => "카드 한도를 초과했습니다. 한도 확인 후 다시 시도해 주세요.",
                                _ => "결제 승인이 완료되지 않았습니다. 잠시 후 다시 시도해 주세요."
                            };
                        }
                    }
                    """,
                    string.Empty,
                    "A",
                    "추가됨")
            ],
            ["wt-payment-tests"] =
            [
                new(
                    "README.md",
                    """
                    # 결제 회귀 테스트 계획

                    - 부분 환불 누적 금액 검증
                    - PG 4초 타임아웃 재시도 멱등성 검증
                    - 중복 클릭 방어 시나리오
                    """,
                    null,
                    null,
                    null),
                new(
                    "tests/PaymentOrchestratorTests.cs",
                    """
                    using Xunit;

                    namespace CheckoutPlatform.Tests;

                    public sealed class PaymentOrchestratorTests
                    {
                        [Fact]
                        public void DuplicateIdempotencyKey_ReturnsCachedReceipt()
                        {
                            const string key = "order-2026-001";
                            Assert.False(string.IsNullOrWhiteSpace(key));
                        }
                    }
                    """,
                    string.Empty,
                    "A",
                    "추가됨")
            ],
            ["wt-token-rotation"] =
            [
                new(
                    "docs/token-rotation-spec.md",
                    """
                    # OAuth 리프레시 토큰 회전 명세

                    ## 보안 규칙
                    1. 리프레시 토큰은 **1회 사용 후 즉시 폐기**됩니다.
                    2. 이미 사용된 토큰이 다시 제출되면 해당 **토큰 패밀리 전체를 즉시 무효화**하고 `401 TOKEN_REUSE_DETECTED`를 반환합니다.
                    3. 클라이언트 동시 요청은 단일 갱신 락으로 병합합니다.
                    """,
                    """
                    # OAuth 리프레시 토큰 명세

                    - 리프레시 토큰 만료 시간 14일 유지
                    """,
                    "M",
                    "수정됨"),
                new(
                    "src/Auth/RefreshTokenRotationService.cs",
                    """
                    namespace AuthGateway.Auth;

                    public sealed class RefreshTokenRotationService
                    {
                        public RotationResult Rotate(RefreshTokenRecord current, DateTimeOffset now)
                        {
                            if (current.IsRevoked || current.UsedAt is not null)
                            {
                                return RotationResult.FamilyRevoked("TOKEN_REUSE_DETECTED");
                            }

                            if (current.ExpiresAt <= now)
                            {
                                return RotationResult.Expired("TOKEN_EXPIRED");
                            }

                            var nextToken = Guid.NewGuid().ToString("N");
                            return RotationResult.Issued(nextToken, current.FamilyId);
                        }
                    }
                    """,
                    """
                    namespace AuthGateway.Auth;

                    public sealed class RefreshTokenRotationService
                    {
                        public RotationResult Rotate(RefreshTokenRecord current, DateTimeOffset now)
                        {
                            if (current.ExpiresAt <= now)
                            {
                                return RotationResult.Expired("TOKEN_EXPIRED");
                            }

                            return RotationResult.Issued(current.TokenValue, current.FamilyId);
                        }
                    }
                    """,
                    "M",
                    "수정됨")
            ],
            ["wt-e2e-suite"] =
            [
                new(
                    "docs/e2e-report.md",
                    """
                    # 인증 토큰 E2E 회귀 검증 결과

                    - **총 케이스:** 14 / 14 통과
                    - **동시 401 갱신 경쟁 테스트:** 단일 리프레시 호출로 수렴 확인
                    - **재사용 탐지 테스트:** 패밀리 전체 폐기 및 세션 만료 응답 확인
                    """,
                    null,
                    null,
                    null),
                new(
                    "tests/TokenRenewalE2ETests.cs",
                    """
                    using Xunit;

                    namespace AuthGateway.E2E;

                    public sealed class TokenRenewalE2ETests
                    {
                        [Fact]
                        public void ConcurrentRequests_TriggerSingleRefresh()
                        {
                            const int concurrentCalls = 8;
                            Assert.Equal(8, concurrentCalls);
                        }
                    }
                    """,
                    string.Empty,
                    "A",
                    "추가됨")
            ]
        };
    }
}

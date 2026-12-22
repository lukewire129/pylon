using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;

namespace Pylon.Tests;

internal sealed class FakePowerShellSession : IPowerShellSession
{
    public PowerShellSessionOptions Options { get; }
    public bool IsDisposed { get; private set; }
    public bool IsRunning { get; private set; }
    public bool HasActiveChildProcess { get; set; }
    public string ShellDisplayName => "pwsh-fake";
    public bool WasReattached { get; init; }

    public event EventHandler<string>? OutputReceived;
    public event EventHandler<int>? Exited;

    public FakePowerShellSession(PowerShellSessionOptions options)
    {
        Options = options;
    }

    public void Start()
    {
        // Output first: a test that waits for IsRunning then sees the start banner already delivered.
        OutputReceived?.Invoke(this, "fake-started\r\n");
        IsRunning = true;
    }

    public Task SendInputAsync(string data)
    {
        OutputReceived?.Invoke(this, data);
        return Task.CompletedTask;
    }

    public Task SendCommandAsync(string command)
    {
        OutputReceived?.Invoke(this, $"echo:{command}\r\n");
        return Task.CompletedTask;
    }

    public void Resize(int cols, int rows)
    {
    }

    public void Restart()
    {
        IsRunning = true;
    }

    /// <summary>Let go of without ending the shell (the default Detach also disposes).</summary>
    public bool IsDetached { get; private set; }

    public void Detach()
    {
        IsDetached = true;
        Dispose();
    }

    public void Dispose()
    {
        IsRunning = false;
        IsDisposed = true;
        Exited?.Invoke(this, 0);
    }

    public void EmitOutput(string chunk)
    {
        OutputReceived?.Invoke(this, chunk);
    }
}

internal sealed class FakePowerShellSessionFactory : IPowerShellSessionFactory
{
    public List<FakePowerShellSession> CreatedSessions { get; } = [];

    /// <summary>Sessions created from now on act as if they joined a shell the daemon kept running.</summary>
    public bool ReattachExisting { get; set; }

    public IPowerShellSession Create(PowerShellSessionOptions options)
    {
        var session = new FakePowerShellSession(options) { WasReattached = ReattachExisting };
        CreatedSessions.Add(session);
        return session;
    }
}

internal sealed class FakeFolderPickerService : IFolderPickerService
{
    public string? NextResult { get; set; }

    public string? PickFolder(string title)
    {
        return NextResult;
    }
}

internal sealed class FakeLocalApiInfo : ILocalApiInfo
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:54321";
    public string SessionToken { get; set; } = "test-session-token";
    public bool IsRunning { get; set; } = true;
    public event EventHandler? Ready { add { } remove { } }
}

internal sealed class FakeShellLauncherService : IShellLauncherService
{
    public bool NextResult { get; set; } = true;
    public List<string> OpenedPaths { get; } = [];
    public List<string> RevealedPaths { get; } = [];
    public List<string> OpenedFilesWithDefaultApp { get; } = [];

    public bool OpenFolder(string path)
    {
        OpenedPaths.Add(path);
        return NextResult;
    }

    public bool RevealInExplorer(string path)
    {
        RevealedPaths.Add(path);
        return NextResult;
    }

    public bool OpenFileWithDefaultApp(string path)
    {
        OpenedFilesWithDefaultApp.Add(path);
        return NextResult;
    }
}

internal sealed class FakeGitService : IGitService
{
    public bool IsGitRepositoryResult { get; set; } = true;
    public List<DiscoveredWorktree> Worktrees { get; set; } = [];
    public List<GitBranchInfo> Branches { get; set; } = [new("main", IsCurrent: true, IsRemote: false)];
    public GitOperationResult NextAddWorktreeResult { get; set; } = new(true, "ok");
    public List<GitFileChange> ChangedFiles { get; set; } = [];
    public GitOperationResult NextDeleteBranchResult { get; set; } = new(true, "ok");
    public List<(string RepoPath, string WorktreePath, bool Force)> RemoveWorktreeCalls { get; } = [];
    public List<(string RepoPath, string BranchName, bool Force)> DeleteBranchCalls { get; } = [];

    public Task<int> GetUnpushedCommitCountAsync(string workingDirectory, CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    /// <summary>Commits the worktree has that main doesn't; null = no main/master to compare with.</summary>
    public (string BaseBranch, int Count)? CommitsNotInMain { get; set; } = ("main", 0);

    public Task<(string BaseBranch, int Count)?> GetCommitsNotInMainAsync(string workingDirectory, string revision = "HEAD", CancellationToken cancellationToken = default) =>
        Task.FromResult(CommitsNotInMain);

    public Task<GitOperationResult> RemoveWorktreeAsync(string repositoryPath, string worktreePath, bool force = false, CancellationToken cancellationToken = default)
    {
        RemoveWorktreeCalls.Add((repositoryPath, worktreePath, force));
        return Task.FromResult(new GitOperationResult(true, "ok"));
    }

    public Task<GitOperationResult> DeleteLocalBranchAsync(string repositoryPath, string branchName, bool force = false, CancellationToken cancellationToken = default)
    {
        DeleteBranchCalls.Add((repositoryPath, branchName, force));
        return Task.FromResult(NextDeleteBranchResult);
    }
    public List<(string RepoPath, string TargetPath, string BranchName, bool CreateNewBranch, string? BaseBranch)> AddWorktreeCalls { get; } = [];
    public List<(string RepoPath, string BranchName, string? BaseBranch, bool CheckoutAfterCreate)> CreateBranchCalls { get; } = [];

    public Task<string> GetCurrentBranchAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        return Task.FromResult("main");
    }

    public Task<IReadOnlyList<DiscoveredWorktree>> ListWorktreesAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiscoveredWorktree>>(Worktrees.ToList());
    }

    public Task<IReadOnlyList<GitFileChange>> GetChangedFilesAsync(
        string worktreeId,
        string directoryPath,
        bool isRealPath,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<GitFileChange>>(ChangedFiles);
    }

    public Task<DiffPair> GetFileDiffContentsAsync(
        GitFileChange change,
        string rootPath,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new DiffPair(string.Empty, string.Empty, change.StatusLabel));
    }

    public Task<bool> IsGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(IsGitRepositoryResult);
    }

    public Task<IReadOnlyList<GitBranchInfo>> ListBranchesAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<GitBranchInfo>>(Branches.ToList());
    }

    public Task<GitOperationResult> AddWorktreeAsync(
        string repositoryPath,
        string targetPath,
        string branchName,
        bool createNewBranch,
        string? baseBranch = null,
        CancellationToken cancellationToken = default)
    {
        AddWorktreeCalls.Add((repositoryPath, targetPath, branchName, createNewBranch, baseBranch));
        var result = NextAddWorktreeResult.Succeeded
            ? NextAddWorktreeResult with
            {
                CreatedPath = NextAddWorktreeResult.CreatedPath ?? targetPath,
                BranchName = NextAddWorktreeResult.BranchName ?? branchName
            }
            : NextAddWorktreeResult;
        return Task.FromResult(result);
    }

    public Task<GitOperationResult> CreateBranchAsync(
        string repositoryPath,
        string branchName,
        string? baseBranch = null,
        bool checkoutAfterCreate = true,
        CancellationToken cancellationToken = default)
    {
        CreateBranchCalls.Add((repositoryPath, branchName, baseBranch, checkoutAfterCreate));
        return Task.FromResult(new GitOperationResult(true, "ok") { CreatedPath = repositoryPath, BranchName = branchName });
    }
}

using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pylon.Core.Services;

public sealed record PowerShellSessionOptions(
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string? StartupCommand = null,
    int InitialCols = 120,
    int InitialRows = 30,
    string? SessionKey = null,
    // Daemon only: end a shell already running under SessionKey and start a new one instead of joining it.
    bool ReplaceExisting = false);

public interface IPowerShellSession : IDisposable
{
    event EventHandler<string>? OutputReceived;
    event EventHandler<int>? Exited;

    bool IsRunning { get; }
    string ShellDisplayName { get; }

    void Start();
    Task SendInputAsync(string data);
    Task SendCommandAsync(string command);
    void Resize(int cols, int rows);
    void Restart();
    void Detach() => Dispose();

    /// <summary>
    /// True when Start joined a shell that was already running (a daemon session that outlived the app).
    /// Its replay then already holds the earlier output, so a saved transcript must not be shown in front of it.
    /// </summary>
    bool WasReattached => false;

    /// <summary>
    /// True when the shell currently owns a running child process (e.g. dev server, watcher, agent CLI).
    /// False when the shell is idle at its prompt or has exited.
    /// </summary>
    bool HasActiveChildProcess => false;
}

public interface IPowerShellSessionFactory
{
    IPowerShellSession Create(PowerShellSessionOptions options);
}

public sealed class PowerShellSessionFactory : IPowerShellSessionFactory
{
    public IPowerShellSession Create(PowerShellSessionOptions options)
    {
        return new PowerShellSession(options);
    }
}

public sealed class PowerShellSession : IPowerShellSession
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint InfiniteWait = 0xFFFFFFFF;
    private static readonly IntPtr ProcThreadAttributePseudoConsole = new(0x00020016);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly PowerShellSessionOptions _options;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private IntPtr _pseudoConsoleHandle;
    // The ConPTY that created _pseudoConsoleHandle; it must also resize and close it.
    private ConPtyApi _ptyApi = ConPtyApi.Inbox;
    private IntPtr _processHandle;
    private IntPtr _threadHandle;
    private int _processId;
    private SafeFileHandle? _inputWriteHandle;
    private SafeFileHandle? _outputReadHandle;
    private FileStream? _inputWriteStream;
    private FileStream? _outputReadStream;
    private Thread? _readerThread;
    private int _currentCols;
    private int _currentRows;
    private volatile bool _isRunning;
    private bool _disposed;

    /// <summary>Whether the running pseudo-console is the bundled OpenConsole (false: the one built into Windows).</summary>
    public bool UsesBundledConPty => _ptyApi.IsBundled;

    public event EventHandler<string>? OutputReceived;
    public event EventHandler<int>? Exited;

    public bool IsRunning => _isRunning;

    public bool HasActiveChildProcess
    {
        get
        {
            int pid;
            lock (_sync)
            {
                if (!_isRunning || _disposed || _processId <= 0)
                {
                    return false;
                }

                pid = _processId;
            }

            return ProcessHasActiveChild(pid);
        }
    }

    public static bool ProcessHasActiveChild(int parentPid)
    {
        if (parentPid <= 0 || !OperatingSystem.IsWindows())
        {
            return false;
        }

        return NativeMethods.HasActiveChildProcess(parentPid);
    }

    public string ShellDisplayName { get; private set; } = "PowerShell";

    public PowerShellSession(PowerShellSessionOptions options)
    {
        _options = options;
        // 0 means "size not known yet" (the view resizes once it has measured itself).
        _currentCols = ClampCols(options.InitialCols > 0 ? options.InitialCols : 120);
        _currentRows = ClampRows(options.InitialRows > 0 ? options.InitialRows : 30);
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _isRunning)
            {
                return;
            }

            StartConPtyLocked();
        }
    }

    public async Task SendInputAsync(string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        FileStream? stream;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (!_isRunning || _inputWriteStream is null)
            {
                StartConPtyLocked();
            }

            stream = _inputWriteStream;
        }

        if (stream is null)
        {
            return;
        }

        var bytes = Utf8NoBom.GetBytes(data);
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(bytes).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Pipe closed while terminal was shutting down.
        }
        catch (ObjectDisposedException)
        {
            // Session disposed concurrently.
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SendCommandAsync(string command)
    {
        return SendInputAsync(command + "\r");
    }

    public void Resize(int cols, int rows)
    {
        var clampedCols = ClampCols(cols);
        var clampedRows = ClampRows(rows);

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (_currentCols == clampedCols && _currentRows == clampedRows)
            {
                return;
            }

            _currentCols = clampedCols;
            _currentRows = clampedRows;

            if (_pseudoConsoleHandle != IntPtr.Zero && _isRunning)
            {
                var size = new ConPtyApi.Coord((short)clampedCols, (short)clampedRows);
                _ptyApi.Resize(_pseudoConsoleHandle, size);
            }
        }
    }

    public void Restart()
    {
        StopInternal();
        Start();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        StopInternal();
        _writeLock.Dispose();
    }

    private void StartConPtyLocked()
    {
        var shellExe = ResolveShellExecutable();
        ShellDisplayName = Path.GetFileNameWithoutExtension(shellExe);

        var workingDir = Directory.Exists(_options.WorkingDirectory)
            ? _options.WorkingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!NativeMethods.CreatePipe(out var ptyInputRead, out var ptyInputWrite, IntPtr.Zero, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ConPTY 입력 파이프 생성에 실패했습니다.");
        }

        if (!NativeMethods.CreatePipe(out var ptyOutputRead, out var ptyOutputWrite, IntPtr.Zero, 0))
        {
            ptyInputRead.Dispose();
            ptyInputWrite.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ConPTY 출력 파이프 생성에 실패했습니다.");
        }

        IntPtr hPC = IntPtr.Zero;
        var ptyApi = ConPtyApi.Preferred;
        IntPtr attrList = IntPtr.Zero;
        IntPtr envBlockPtr = IntPtr.Zero;
        var attrListInitialized = false;

        try
        {
            var size = new ConPtyApi.Coord((short)_currentCols, (short)_currentRows);
            var hr = ptyApi.Create(size, ptyInputRead, ptyOutputWrite, 0, out hPC);
            if ((hr != 0 || hPC == IntPtr.Zero) && ptyApi.IsBundled)
            {
                // The bundled OpenConsole could not start (blocked, damaged install): run on the inbox ConPTY.
                ptyApi = ConPtyApi.Inbox;
                hPC = IntPtr.Zero;
                hr = ptyApi.Create(size, ptyInputRead, ptyOutputWrite, 0, out hPC);
            }

            if (hr != 0 || hPC == IntPtr.Zero)
            {
                throw new Win32Exception(hr, $"CreatePseudoConsole 실패 (HRESULT: 0x{hr:X8}).");
            }

            var attrListSize = IntPtr.Zero;
            NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrListSize);
            attrList = Marshal.AllocHGlobal(attrListSize);

            if (!NativeMethods.InitializeProcThreadAttributeList(attrList, 1, 0, ref attrListSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList 실패.");
            }

            attrListInitialized = true;

            // Win32 ConPTY contract: lpValue is the HPCON handle value itself, not a pointer to it.
            if (!NativeMethods.UpdateProcThreadAttribute(
                    attrList,
                    0,
                    ProcThreadAttributePseudoConsole,
                    hPC,
                    new IntPtr(IntPtr.Size),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute(PSEUDOCONSOLE) 실패.");
            }

            var startupInfo = new StartupInfoExW
            {
                StartupInfo = new StartupInfoW
                {
                    cb = Marshal.SizeOf<StartupInfoExW>(),
                    // Prevent inheriting redirected parent stdio handles so the child binds to ConPTY CONIN$/CONOUT$.
                    dwFlags = StartfUseStdHandles,
                    hStdInput = IntPtr.Zero,
                    hStdOutput = IntPtr.Zero,
                    hStdError = IntPtr.Zero
                },
                lpAttributeList = attrList
            };

            var commandLine = new StringBuilder(BuildShellCommandLine(shellExe, _options.StartupCommand));
            envBlockPtr = AllocateUnicodeEnvironmentBlock(_options.EnvironmentVariables, _options.SessionKey);

            if (!NativeMethods.CreateProcessW(
                    null,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                    envBlockPtr,
                    workingDir,
                    ref startupInfo,
                    out var processInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"ConPTY 셸 프로세스 시작 실패: {shellExe}");
            }

            // Close parent-side copies of the PTY pipe ends now owned by ConPTY so EOF propagates cleanly.
            ptyInputRead.Dispose();
            ptyOutputWrite.Dispose();

            _pseudoConsoleHandle = hPC;
            _ptyApi = ptyApi;
            _processHandle = processInfo.hProcess;
            _threadHandle = processInfo.hThread;
            _processId = processInfo.dwProcessId;
            _inputWriteHandle = ptyInputWrite;
            _outputReadHandle = ptyOutputRead;
            _inputWriteStream = new FileStream(ptyInputWrite, FileAccess.Write, bufferSize: 4096, isAsync: false);
            _outputReadStream = new FileStream(ptyOutputRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
            _isRunning = true;

            var readStream = _outputReadStream;
            var readerThread = new Thread(() => ReadOutputLoop(readStream))
            {
                IsBackground = true,
                Name = $"ConPTY-Read-{_processId}"
            };
            _readerThread = readerThread;
            readerThread.Start();

            var procHandle = _processHandle;
            var ptyHandle = _pseudoConsoleHandle;
            _ = Task.Run(() => WaitForProcessExit(procHandle, ptyHandle));
        }
        catch
        {
            if (hPC != IntPtr.Zero)
            {
                ptyApi.Close(hPC);
            }

            ptyInputRead.Dispose();
            ptyInputWrite.Dispose();
            ptyOutputRead.Dispose();
            ptyOutputWrite.Dispose();
            throw;
        }
        finally
        {
            if (attrListInitialized)
            {
                NativeMethods.DeleteProcThreadAttributeList(attrList);
            }

            if (attrList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(attrList);
            }

            if (envBlockPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(envBlockPtr);
            }
        }
    }

    private void ReadOutputLoop(FileStream outputStream)
    {
        var buffer = new byte[4096];
        var charBuffer = new char[4096];
        var decoder = Encoding.UTF8.GetDecoder();

        try
        {
            while (true)
            {
                var bytesRead = outputStream.Read(buffer, 0, buffer.Length);
                if (bytesRead <= 0)
                {
                    break;
                }

                var charsDecoded = decoder.GetChars(buffer, 0, bytesRead, charBuffer, 0, flush: false);
                if (charsDecoded > 0)
                {
                    var text = new string(charBuffer, 0, charsDecoded);
                    OutputReceived?.Invoke(this, text);
                }
            }
        }
        catch (IOException)
        {
            // Pipe closed during shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Stream disposed during shutdown.
        }
    }

    private void WaitForProcessExit(IntPtr processHandle, IntPtr expectedPtyHandle)
    {
        if (processHandle == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.WaitForSingleObject(processHandle, InfiniteWait);

        var exitCode = 0;
        if (NativeMethods.GetExitCodeProcess(processHandle, out var rawCode))
        {
            exitCode = unchecked((int)rawCode);
        }

        IntPtr ptyToClose = IntPtr.Zero;
        var ptyApi = ConPtyApi.Inbox;
        var shouldRaise = false;

        lock (_sync)
        {
            if (_pseudoConsoleHandle == expectedPtyHandle && expectedPtyHandle != IntPtr.Zero)
            {
                _isRunning = false;
                ptyToClose = _pseudoConsoleHandle;
                ptyApi = _ptyApi;
                _pseudoConsoleHandle = IntPtr.Zero;
                shouldRaise = !_disposed;
            }
        }

        if (ptyToClose != IntPtr.Zero)
        {
            ptyApi.Close(ptyToClose);
        }

        if (shouldRaise)
        {
            Exited?.Invoke(this, exitCode);
        }
    }

    private void StopInternal()
    {
        IntPtr ptyHandle;
        ConPtyApi ptyApi;
        IntPtr procHandle;
        IntPtr threadHandle;
        int pid;
        FileStream? inputStream;
        FileStream? outputStream;
        SafeFileHandle? inputHandle;
        SafeFileHandle? outputHandle;
        Thread? readerThread;

        lock (_sync)
        {
            _isRunning = false;
            ptyHandle = _pseudoConsoleHandle;
            ptyApi = _ptyApi;
            procHandle = _processHandle;
            threadHandle = _threadHandle;
            pid = _processId;
            inputStream = _inputWriteStream;
            outputStream = _outputReadStream;
            inputHandle = _inputWriteHandle;
            outputHandle = _outputReadHandle;
            readerThread = _readerThread;

            _pseudoConsoleHandle = IntPtr.Zero;
            _processHandle = IntPtr.Zero;
            _threadHandle = IntPtr.Zero;
            _processId = 0;
            _inputWriteStream = null;
            _outputReadStream = null;
            _inputWriteHandle = null;
            _outputReadHandle = null;
            _readerThread = null;
        }

        if (pid > 0)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                }
            }
            catch
            {
                if (procHandle != IntPtr.Zero)
                {
                    NativeMethods.TerminateProcess(procHandle, 1);
                }
            }
        }

        try
        {
            inputStream?.Dispose();
        }
        catch
        {
            // Ignore shutdown races.
        }

        inputHandle?.Dispose();

        // Closing the pseudo-console while the reader thread is still active lets ConPTY flush and deliver EOF cleanly.
        if (ptyHandle != IntPtr.Zero)
        {
            ptyApi.Close(ptyHandle);
        }

        if (readerThread is not null && readerThread.IsAlive)
        {
            readerThread.Join(millisecondsTimeout: 1000);
        }

        try
        {
            outputStream?.Dispose();
        }
        catch
        {
            // Ignore shutdown races.
        }

        outputHandle?.Dispose();

        if (threadHandle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(threadHandle);
        }

        if (procHandle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(procHandle);
        }
    }

    private static string BuildShellCommandLine(string shellExe, string? startupCommand)
    {
        var isWindowsPowerShell = string.Equals(
            Path.GetFileNameWithoutExtension(shellExe),
            "powershell",
            StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(startupCommand))
        {
            return isWindowsPowerShell
                ? $"\"{shellExe}\" -NoLogo -NoExit -Command \"[Console]::InputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)\""
                : $"\"{shellExe}\" -NoLogo";
        }

        var prefix = isWindowsPowerShell
            ? "[Console]::InputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); "
            : string.Empty;
        var escaped = (prefix + startupCommand.Trim()).Replace("\"", "\\\"");
        return $"\"{shellExe}\" -NoLogo -NoExit -Command \"{escaped}\"";
    }

    private static IntPtr AllocateUnicodeEnvironmentBlock(
        IReadOnlyDictionary<string, string> overrides,
        string? sessionKey = null)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Pick up PATH entries registered after this process started (installer, newly installed agent CLIs).
        EnvironmentPath.Refresh();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && !string.IsNullOrWhiteSpace(key))
            {
                merged[key] = entry.Value?.ToString() ?? string.Empty;
            }
        }

        merged.Remove("PYLON_DAEMON_CHILD");
        merged["TERM"] = "xterm-256color";
        merged["COLORTERM"] = "truecolor";
        // Marks agents started from a Pylon terminal; the Pylon hook ignores sessions without it.
        merged["PYLON_SESSION"] = "1";
        if (!string.IsNullOrWhiteSpace(sessionKey))
        {
            merged["PYLON_TERMINAL_KEY"] = sessionKey.Trim();
        }

        foreach (var kv in overrides)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key))
            {
                merged[kv.Key] = kv.Value ?? string.Empty;
            }
        }

        var sb = new StringBuilder();
        foreach (var kv in merged)
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }

        sb.Append('\0');
        var bytes = Encoding.Unicode.GetBytes(sb.ToString());
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    private static int ClampCols(int cols) => Math.Clamp(cols, 20, 500);

    private static int ClampRows(int rows) => Math.Clamp(rows, 5, 200);

    private static string ResolveShellExecutable()
    {
        var pathEnv = EnvironmentPath.Refresh();
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var pwshCandidate = Path.Combine(dir.Trim(), "pwsh.exe");
            if (File.Exists(pwshCandidate))
            {
                return pwshCandidate;
            }
        }

        var defaultPwsh = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "PowerShell",
            "7",
            "pwsh.exe");
        if (File.Exists(defaultPwsh))
        {
            return defaultPwsh;
        }

        return "powershell.exe";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreatePipe(
            out SafeFileHandle hReadPipe,
            out SafeFileHandle hWritePipe,
            IntPtr lpPipeAttributes,
            int nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool InitializeProcThreadAttributeList(
            IntPtr lpAttributeList,
            int dwAttributeCount,
            int dwFlags,
            ref IntPtr lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UpdateProcThreadAttribute(
            IntPtr lpAttributeList,
            uint dwFlags,
            IntPtr attribute,
            IntPtr lpValue,
            IntPtr cbSize,
            IntPtr lpPreviousValue,
            IntPtr lpReturnSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref StartupInfoExW lpStartupInfo,
            out ProcessInformation lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        private const uint Th32csSnapProcess = 0x00000002;
        private static readonly IntPtr InvalidHandleValue = new(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

        public static bool HasActiveChildProcess(int parentPid)
        {
            var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
            {
                return false;
            }

            try
            {
                var entry = new ProcessEntry32W
                {
                    dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>()
                };

                if (!Process32FirstW(snapshot, ref entry))
                {
                    return false;
                }

                var targetParent = (uint)parentPid;
                do
                {
                    if (entry.th32ParentProcessID == targetParent &&
                        entry.th32ProcessID != targetParent &&
                        !IsConsoleHostHelper(entry.szExeFile))
                    {
                        return true;
                    }
                }
                while (Process32NextW(snapshot, ref entry));

                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        private static bool IsConsoleHostHelper(string? exeName) =>
            string.Equals(exeName, "conhost.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "OpenConsole.exe", StringComparison.OrdinalIgnoreCase);
    }
}

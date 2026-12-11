using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Grove.Core.Core.Plugins;

public sealed record PluginLaunchSpec(
    string FileName,
    IReadOnlyList<string> Args,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment);

public interface IPluginProcess : IDisposable
{
    bool HasExited { get; }
    void Kill();
}

public interface IPluginProcessLauncher
{
    /// <summary>Starts the process; <paramref name="onOutput"/> gets every stdout/stderr line, <paramref name="onExited"/> the exit code.</summary>
    IPluginProcess Start(PluginLaunchSpec spec, Action<string> onOutput, Action<int> onExited);
}

/// <summary>
/// Starts plugin processes inside a kill-on-close Windows Job Object so that stopping a plugin
/// (or Grove dying unexpectedly) never leaves orphaned node.exe processes behind.
/// </summary>
public sealed class JobObjectPluginProcessLauncher : IPluginProcessLauncher
{
    private static readonly Lazy<nint> Job = new(CreateKillOnCloseJob);

    public IPluginProcess Start(PluginLaunchSpec spec, Action<string> onOutput, Action<int> onExited)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = spec.FileName,
            WorkingDirectory = spec.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };

        foreach (var arg in spec.Args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in spec.Environment)
        {
            startInfo.Environment[key] = value;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutput(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutput(e.Data); };
        process.Exited += (_, _) =>
        {
            var code = -1;
            try { code = process.ExitCode; } catch { /* already disposed */ }
            onExited(code);
        };

        process.Start();
        if (OperatingSystem.IsWindows() && Job.Value != 0)
        {
            AssignProcessToJobObject(Job.Value, process.Handle);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        // stdin stays open but unused; closing it lets plugins detect "Grove went away" via end of input.
        return new JobPluginProcess(process);
    }

    /// <summary>다른 자식 프로세스(대화 세션 등)도 같은 kill-on-close Job에 넣어, Grove가 죽어도 고아로 남지 않게 한다.</summary>
    public static bool TryAssignToKillOnCloseJob(Process process)
    {
        if (!OperatingSystem.IsWindows() || Job.Value == 0)
        {
            return false;
        }

        try
        {
            return AssignProcessToJobObject(Job.Value, process.Handle);
        }
        catch
        {
            return false;
        }
    }

    private sealed class JobPluginProcess(Process process) : IPluginProcess
    {
        private int _disposed;

        public bool HasExited
        {
            get
            {
                try { return process.HasExited; }
                catch { return true; }
            }
        }

        public void Kill()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Already exited.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            Kill();
            process.Dispose();
        }
    }

    private static nint CreateKillOnCloseJob()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        try
        {
            var job = CreateJobObject(0, null);
            if (job == 0)
            {
                return 0;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
                {
                    return 0;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return job;
        }
        catch
        {
            return 0;
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, nint info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);
}

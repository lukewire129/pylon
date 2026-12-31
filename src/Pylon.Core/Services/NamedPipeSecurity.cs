using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pylon.Core.Services;

/// <summary>
/// Creates Windows Named Pipe servers restricted via SDDL to the current Windows user and SYSTEM,
/// verifies peer pipe server process identity on Windows, and writes secret runtime files with
/// user-only ACL + Medium Mandatory Integrity Level (No-Read-Up / No-Write-Up) so Low IL sandboxes
/// cannot read daemon/hook tokens.
/// </summary>
public static class NamedPipeSecurity
{
    private const uint SddlRevision1 = 1;
    private const int SeFileObject = 1;
    private const uint LabelSecurityInformation = 0x00000010;
    private const string MediumNoReadWriteUpSddl = "S:(ML;;NRNW;;;ME)";
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static NamedPipeServerStream CreateUserOnlyServer(
        string pipeName,
        PipeDirection direction = PipeDirection.InOut,
        int maxNumberOfServerInstances = NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode transmissionMode = PipeTransmissionMode.Byte,
        PipeOptions options = PipeOptions.Asynchronous)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = CreateCurrentUserAndSystemSecurity();
            return NamedPipeServerStreamAcl.Create(
                pipeName,
                direction,
                maxNumberOfServerInstances,
                transmissionMode,
                options,
                inBufferSize: 4096,
                outBufferSize: 4096,
                pipeSecurity: security);
        }

        return new NamedPipeServerStream(
            pipeName,
            direction,
            maxNumberOfServerInstances,
            transmissionMode,
            options);
    }

    [SupportedOSPlatform("windows")]
    public static PipeSecurity CreateCurrentUserAndSystemSecurity()
    {
        var currentUserSid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Current Windows user SID could not be resolved.");
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        var security = new PipeSecurity();
        // Protected DACL only (AccessControlSections.Access avoids touching SACL / SeSecurityPrivilege).
        security.SetSecurityDescriptorSddlForm(
            $"D:P(A;;GA;;;{systemSid.Value})(A;;GA;;;{currentUserSid.Value})",
            AccessControlSections.Access);
        return security;
    }

    /// <summary>
    /// On Windows, verifies that the connected named pipe server belongs to <paramref name="expectedPid"/>
    /// via <c>GetNamedPipeServerProcessId</c> before any credential is transmitted.
    /// </summary>
    public static bool TryVerifyServerProcessId(NamedPipeClientStream pipe, int expectedPid)
    {
        if (expectedPid <= 0 || !OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid)
                   && serverPid == (uint)expectedPid;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Writes a secret discovery file (such as <c>daemon-runtime.json</c> or <c>runtime.json</c>)
    /// with strict permissions applied before secret bytes are written:
    /// on Windows, Protected DACL (CurrentUser + SYSTEM) and Medium Integrity Mandatory Label with
    /// NO_READ_UP + NO_WRITE_UP (<c>S:(ML;;NRNW;;;ME)</c>); on Unix, mode 0600.
    /// </summary>
    public static void WriteProtectedSecretFile(string filePath, string content)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var bytes = Utf8NoBom.GetBytes(content);
        try
        {
            // Create empty temp file first, close it, apply ACL/integrity label (avoids sharing violation
            // on Windows), then open and write secret bytes so the secret is never transiently readable
            // by Low IL or other users.
            using (new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            ApplySecretFileSecurity(tempPath);

            using (var fs = new FileStream(tempPath, FileMode.Truncate, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, filePath, overwrite: true);
            ApplySecretFileSecurity(filePath);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }

            // Fallback: write via AtomicFileWriter and lock down security.
            AtomicFileWriter.WriteAllText(filePath, content);
            ApplySecretFileSecurity(filePath);
        }
    }

    internal static void ApplySecretFileSecurity(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            ApplyWindowsUserOnlyMediumIntegrity(path);
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Best-effort on filesystems without POSIX permissions.
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyWindowsUserOnlyMediumIntegrity(string path)
    {
        try
        {
            var currentUserSid = WindowsIdentity.GetCurrent().User;
            if (currentUserSid is not null)
            {
                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                // Set ONLY the Protected DACL (never SACL/Audit) so non-elevated Medium IL processes
                // succeed without SeSecurityPrivilege.
                var fileSecurity = new FileSecurity();
                fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                fileSecurity.AddAccessRule(new FileSystemAccessRule(
                    systemSid,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
                fileSecurity.AddAccessRule(new FileSystemAccessRule(
                    currentUserSid,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
                new FileInfo(path).SetAccessControl(fileSecurity);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"NamedPipeSecurity: failed to apply protected DACL to '{path}': {ex.GetType().Name}: {ex.Message}");
        }

        // Apply Medium Integrity Mandatory Label with NO_READ_UP + NO_WRITE_UP so Low IL processes
        // running under the same user account cannot read the token file.
        IntPtr sd = IntPtr.Zero;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    MediumNoReadWriteUpSddl,
                    SddlRevision1,
                    out sd,
                    out _))
            {
                return;
            }

            if (!GetSecurityDescriptorSacl(sd, out var saclPresent, out var pSacl, out _) || !saclPresent)
            {
                return;
            }

            var status = SetNamedSecurityInfoW(
                path,
                SeFileObject,
                LabelSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                pSacl);
            if (status != 0)
            {
                System.Diagnostics.Trace.TraceWarning($"NamedPipeSecurity: SetNamedSecurityInfoW(LABEL) failed on '{path}' with Win32 error {status}.");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"NamedPipeSecurity: failed to apply Medium IL NRNW label to '{path}': {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    public static bool TryGetMandatoryLabelSddl(string path, out string? sddl)
    {
        sddl = null;
        IntPtr sd = IntPtr.Zero;
        IntPtr strPtr = IntPtr.Zero;
        try
        {
            var status = GetNamedSecurityInfoW(
                path,
                SeFileObject,
                LabelSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                out _,
                out sd);
            if (status != 0 || sd == IntPtr.Zero)
            {
                return false;
            }

            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(
                    sd,
                    SddlRevision1,
                    LabelSecurityInformation,
                    out strPtr,
                    out _) || strPtr == IntPtr.Zero)
            {
                return false;
            }

            sddl = Marshal.PtrToStringUni(strPtr);
            return !string.IsNullOrWhiteSpace(sddl);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (strPtr != IntPtr.Zero)
            {
                LocalFree(strPtr);
            }

            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSdRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
        IntPtr securityDescriptor,
        uint requestedStringSdRevision,
        uint securityInformation,
        out IntPtr stringSecurityDescriptor,
        out uint stringSecurityDescriptorLen);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorSacl(
        IntPtr pSecurityDescriptor,
        out bool lpbSaclPresent,
        out IntPtr pSacl,
        out bool lpbSaclDefaulted);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        IntPtr ppsidOwner,
        IntPtr ppsidGroup,
        IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

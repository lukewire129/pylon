using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Pylon.Core.Services;

/// <summary>
/// Creates Windows Named Pipe servers restricted via SDDL to the current Windows user and SYSTEM.
/// Defense-in-depth against cross-account local access; same-user processes still share the user's SID.
/// </summary>
public static class NamedPipeSecurity
{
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
        // Protected DACL: grant GenericAll only to SYSTEM and the current user account.
        security.SetSecurityDescriptorSddlForm($"D:P(A;;GA;;;{systemSid.Value})(A;;GA;;;{currentUserSid.Value})");
        return security;
    }
}

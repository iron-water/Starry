using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Client;

// The logon SID scopes the DACL to one logon. Check the *effective* client after the
// complete request, as a process can issue pipe writes under an impersonation token.
[SupportedOSPlatform("windows")]
internal sealed record PipeIdentity(SecurityIdentifier User, SecurityIdentifier Logon, SecurityIdentifier Integrity,
    int Session, int ElevationType, int Elevated, int Filtered)
{
    // Generic write includes FILE_CREATE_PIPE_INSTANCE. Only request individual data rights.
    internal const PipeAccessRights Access = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;

    internal static PipeIdentity Current()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return Read(identity.AccessToken);
    }

    internal void VerifyServer(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint id)) throw Denied();
        VerifyProcess(id);
    }

    internal uint VerifyClient(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint id)) throw Denied();
        VerifyProcess(id);
        PipeIdentity? effective = null;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
            if (identity != null) effective = Read(identity.AccessToken);
        });
        if (effective != this) throw Denied();
        return id;
    }

    internal static SafeProcessHandle Watch(uint pid)
    {
        var handle = OpenProcess(0x100000 /* SYNCHRONIZE */, false, pid);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw Denied();
    }

    internal static bool HasExited(SafeProcessHandle process) => WaitForSingleObject(process, 0) == 0;

    private void VerifyProcess(uint id)
    {
        using var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, id);
        if (process.IsInvalid || !OpenProcessToken(process, 8 /* TOKEN_QUERY */, out var token)) throw Denied();
        using (token) if (Read(token) != this) throw Denied();
    }

    private static UnauthorizedAccessException Denied() => new("Pipe peer identity could not be verified.");

    private static unsafe PipeIdentity Read(SafeAccessTokenHandle token)
    {
        const int user = 1, session = 12, elevationType = 18, elevation = 20, filtered = 21,
            integrity = 25, logonSid = 28, appContainer = 29, restricted = 40;
        int Value(int kind)
        {
            int value = 0;
            // TokenHasRestrictions may return a one-byte BOOLEAN. Other inputs are DWORDs.
            if (!GetTokenInformation(token, kind, &value, sizeof(int), out var length) ||
                length != sizeof(int) && !(kind == filtered && length == 1)) throw new UnauthorizedAccessException($"Token query failed, class {kind}, length {length}, error {Marshal.GetLastPInvokeError()}");
            return value;
        }
        SecurityIdentifier Sid(int kind)
        {
            // TOKEN_USER and TOKEN_MANDATORY_LABEL start with SID_AND_ATTRIBUTES.
            // TokenLogonSid returns a TOKEN_GROUPS with exactly one aligned entry.
            byte* buffer = stackalloc byte[256];
            if (!GetTokenInformation(token, kind, buffer, 256, out _) || kind == logonSid && *(uint*)buffer != 1) throw new UnauthorizedAccessException($"SID query failed, class {kind}, error {Marshal.GetLastPInvokeError()}");
            return new SecurityIdentifier(((nint*)buffer)[kind == logonSid ? 1 : 0]);
        }
        if (Value(appContainer) != 0 || Value(restricted) != 0) throw new UnauthorizedAccessException("App containers and restricted tokens are not supported.");
        return new(Sid(user), Sid(logonSid), Sid(integrity), Value(session), Value(elevationType), Value(elevation), Value(filtered));
    }

    [DllImport("advapi32", ExactSpelling = true, SetLastError = true)]
    private static extern unsafe bool GetTokenInformation(SafeAccessTokenHandle token, int kind, void* buffer, int size, out int length);
    [DllImport("advapi32", ExactSpelling = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}

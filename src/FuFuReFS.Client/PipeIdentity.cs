using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Client;

// The logon SID scopes the DACL to one logon. Check the *effective* client after each
// complete request, as a process can issue pipe writes under an impersonation token.
[SupportedOSPlatform("windows")]
internal sealed class PipeIdentity : IEquatable<PipeIdentity>
{
    // Individual data rights only (ReadData|WriteData|ReadEA|WriteEA|ReadAttr|WriteAttr|ReadControl|Synchronize).
    // Excludes FILE_CREATE_PIPE_INSTANCE (0x4) and GENERIC_WRITE.
    internal const uint AccessMask = 0x0012019B;
    internal const uint CreateInstanceMask = 0x00000004;

    private readonly byte[] user, logon, integrity;
    private string? userSid, logonSid;

    internal int Session { get; }
    internal int ElevationType { get; }
    internal int Elevated { get; }
    internal int Filtered { get; }
    internal string UserSid => userSid ??= SidToString(user);
    internal string LogonSid => logonSid ??= SidToString(logon);

    private PipeIdentity(byte[] user, byte[] logon, byte[] integrity, int session, int elevationType, int elevated, int filtered) =>
        (this.user, this.logon, this.integrity, Session, ElevationType, Elevated, Filtered) =
        (user, logon, integrity, session, elevationType, elevated, filtered);

    public bool Equals(PipeIdentity? other) => other is not null &&
        Session == other.Session && ElevationType == other.ElevationType &&
        Elevated == other.Elevated && Filtered == other.Filtered &&
        user.AsSpan().SequenceEqual(other.user) &&
        logon.AsSpan().SequenceEqual(other.logon) &&
        integrity.AsSpan().SequenceEqual(other.integrity);

    public override bool Equals(object? obj) => obj is PipeIdentity other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Session, ElevationType, Elevated, Filtered, user.Length, logon.Length);

    internal static PipeIdentity Current() => Read((nint)(-4) /* GetCurrentProcessToken */);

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
            // OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, openAsSelf=true) returns only an impersonation token.
            if (OpenThreadToken((nint)(-2), 8, true, out nint imp))
            {
                try { effective = Read(imp); }
                finally { CloseHandle(imp); }
            }
        });
        if (!Equals(effective)) throw Denied();
        return id;
    }

    internal static NamedPipeClientStream ConnectPipe(string pipeName, int timeoutMs)
    {
        string full = @"\\.\pipe\" + pipeName;
        const uint openExisting = 3, flags = 0x40000000u /* OVERLAPPED */ | 0x00100000u /* SQOS_PRESENT */ | 0x00010000u /* IDENTIFICATION */;
        long deadline = Stopwatch.GetTimestamp() + (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));
        while (true)
        {
            var handle = CreateFileW(full, AccessMask, 0, 0, openExisting, flags, 0);
            if (!handle.IsInvalid)
            {
                try { return new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, handle); }
                catch { handle.Dispose(); throw; }
            }
            int err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (err == 5 /* ERROR_ACCESS_DENIED */) throw new UnauthorizedAccessException("Access to the daemon pipe is denied.");
            if (err is not (2 /* ERROR_FILE_NOT_FOUND */ or 231 /* ERROR_PIPE_BUSY */))
                throw new IOException($"Failed to connect to daemon pipe (Win32 error {err}).", new Win32Exception(err));
            long remainingTicks = deadline - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0) throw new TimeoutException("Timed out connecting to daemon pipe.");
            int remainingMs = Math.Max(1, (int)(remainingTicks * 1000 / Stopwatch.Frequency));
            if (err == 231) _ = WaitNamedPipeW(full, (uint)remainingMs);
            else Thread.Sleep(Math.Min(15, remainingMs));
        }
    }

    internal static unsafe byte[] SecurityDescriptorFromSddl(string sddl)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1 /* SDDL_REVISION_1 */, out nint sd, out uint length) ||
            sd == 0 || length == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            byte[] bytes = new byte[length];
            Marshal.Copy(sd, bytes, 0, (int)length);
            return bytes;
        }
        finally { LocalFree(sd); }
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
        if (process.IsInvalid || !OpenProcessToken(process, 8 /* TOKEN_QUERY */, out nint token)) throw Denied();
        try { if (!Equals(Read(token))) throw Denied(); }
        finally { CloseHandle(token); }
    }

    private static UnauthorizedAccessException Denied() => new("Pipe peer identity could not be verified.");

    private static unsafe PipeIdentity Read(nint token)
    {
        const int userClass = 1, sessionClass = 12, elevationTypeClass = 18, elevationClass = 20, filteredClass = 21,
            integrityClass = 25, logonSidClass = 28, appContainerClass = 29, restrictedClass = 40;
        int Value(int kind)
        {
            int value = 0;
            // TokenHasRestrictions may return a one-byte BOOLEAN. Other inputs are DWORDs.
            if (!GetTokenInformation(token, kind, &value, sizeof(int), out var length) ||
                length != sizeof(int) && !(kind == filteredClass && length == 1))
                throw new UnauthorizedAccessException($"Token query failed, class {kind}, length {length}, error {Marshal.GetLastPInvokeError()}");
            return value;
        }
        byte[] Sid(int kind)
        {
            // TOKEN_USER and TOKEN_MANDATORY_LABEL start with SID_AND_ATTRIBUTES.
            // TokenLogonSid returns a TOKEN_GROUPS with exactly one aligned entry.
            byte* buffer = stackalloc byte[256];
            if (!GetTokenInformation(token, kind, buffer, 256, out _) || kind == logonSidClass && *(uint*)buffer != 1)
                throw new UnauthorizedAccessException($"SID query failed, class {kind}, error {Marshal.GetLastPInvokeError()}");
            nint sidPtr = ((nint*)buffer)[kind == logonSidClass ? 1 : 0];
            if (sidPtr == 0 || !IsValidSid(sidPtr)) throw Denied();
            int len = GetLengthSid(sidPtr);
            if (len is < 8 or > 68) throw Denied();
            byte[] copy = new byte[len];
            Marshal.Copy(sidPtr, copy, 0, len);
            return copy;
        }
        if (Value(appContainerClass) != 0 || Value(restrictedClass) != 0)
            throw new UnauthorizedAccessException("App containers and restricted tokens are not supported.");
        return new(Sid(userClass), Sid(logonSidClass), Sid(integrityClass),
            Value(sessionClass), Value(elevationTypeClass), Value(elevationClass), Value(filteredClass));
    }

    private static unsafe string SidToString(byte[] sid)
    {
        fixed (byte* ptr = sid)
        {
            if (!ConvertSidToStringSidW(ptr, out nint str) || str == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            try { return Marshal.PtrToStringUni(str) ?? throw new InvalidDataException("Invalid SID string."); }
            finally { LocalFree(str); }
        }
    }

    [DllImport("advapi32", ExactSpelling = true, SetLastError = true)]
    private static extern unsafe bool GetTokenInformation(nint token, int kind, void* buffer, int size, out int length);
    [DllImport("advapi32", ExactSpelling = true, SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out nint token);
    [DllImport("advapi32", ExactSpelling = true, SetLastError = true)]
    private static extern bool OpenThreadToken(nint thread, uint access, bool openAsSelf, out nint token);
    [DllImport("advapi32", ExactSpelling = true)]
    private static extern bool IsValidSid(nint sid);
    [DllImport("advapi32", ExactSpelling = true)]
    private static extern int GetLengthSid(nint sid);
    [DllImport("advapi32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern unsafe bool ConvertSidToStringSidW(byte* sid, out nint str);
    [DllImport("advapi32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out nint sd, out uint size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WaitNamedPipeW(string name, uint timeout);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}

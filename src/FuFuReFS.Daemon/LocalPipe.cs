using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using FuFuReFS.Client;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Daemon;

internal static unsafe class LocalPipe
{
    // NamedPipeServerStream's managed constructors do not expose PIPE_REJECT_REMOTE_CLIENTS.
    // Hold this single first instance for the whole process, including between clients.
    internal static NamedPipeServerStream Create(string name, PipeIdentity owner)
    {
        var permissions = new RawSecurityDescriptor($"D:P(A;;0x{(int)PipeIdentity.Access:X};;;{owner.Logon.Value})");
        var bytes = new byte[permissions.BinaryLength];
        permissions.GetBinaryForm(bytes, 0);
        const uint duplex = 3, first = 0x80000, overlapped = 0x40000000, rejectRemote = 8;
        fixed (byte* descriptor = bytes)
        {
            var security = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = descriptor };
            var pipe = CreateNamedPipeW(@"\\.\pipe\" + Protocol.PipeName(name), duplex | first | overlapped,
                rejectRemote, 1, 65536, 16384, 0, &security);
            if (pipe.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, pipe); }
            catch { pipe.Dispose(); throw; }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { internal int Length; internal void* Descriptor; internal int Inherit; }
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint mode, uint pipeMode, uint instances,
        uint output, uint input, uint timeout, SecurityAttributes* security);
}

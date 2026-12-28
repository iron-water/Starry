using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using FuFuReFS.Client;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Daemon;

internal static unsafe class LocalPipe
{
    internal const int MaxInstances = 16;

    // NamedPipeServerStream's managed constructors do not expose PIPE_REJECT_REMOTE_CLIENTS.
    // Pre-allocate all MaxInstances handles before printing READY and hold them until shutdown:
    // instance 0 enforces FILE_FLAG_FIRST_PIPE_INSTANCE (no pre-existing squatter), and holding
    // all MaxInstances/MaxInstances open makes NPFS reject any external CreateNamedPipeW with ERROR_PIPE_BUSY.
    internal static NamedPipeServerStream[] CreateAll(string name, PipeIdentity owner, int count = MaxInstances)
    {
        if (count is < 1 or > 254) throw new ArgumentOutOfRangeException(nameof(count));
        string full = @"\\.\pipe\" + Protocol.PipeName(name);
        uint mask = count == 1 ? PipeIdentity.AccessMask : PipeIdentity.AccessMask | PipeIdentity.CreateInstanceMask;
        byte[] bytes = PipeIdentity.SecurityDescriptorFromSddl($"D:P(A;;0x{mask:X};;;{owner.LogonSid})");
        const uint duplex = 3, first = 0x80000, overlapped = 0x40000000, rejectRemote = 8;
        var pipes = new NamedPipeServerStream[count];
        int created = 0;
        try
        {
            fixed (byte* descriptor = bytes)
            {
                var security = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = descriptor };
                for (int i = 0; i < count; i++)
                {
                    uint mode = duplex | overlapped | (i == 0 ? first : 0u);
                    var handle = CreateNamedPipeW(full, mode, rejectRemote, (uint)count, 65536, 16384, 0, &security);
                    if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
                    try
                    {
                        pipes[i] = new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
                        created++;
                    }
                    catch { handle.Dispose(); throw; }
                }
            }
            return pipes;
        }
        catch
        {
            for (int i = 0; i < created; i++) pipes[i].Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { internal int Length; internal void* Descriptor; internal int Inherit; }
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint mode, uint pipeMode, uint instances,
        uint output, uint input, uint timeout, SecurityAttributes* security);
}

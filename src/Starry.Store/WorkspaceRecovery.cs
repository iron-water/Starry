namespace Starry.Store;

public sealed class IncompleteForkException(string root) : IOException(
    $"The fork at {root} did not finish. DetachIncompleteFork preserves local files. DiscardIncompleteFork deletes them.");

public sealed partial class SnapshotStore
{
    internal static void RemoveEmptyPrivateDirectory(string path, ulong volume, Guid expected)
    {
        using (var handle = Native.OpenStoreDirectory(path))
            if (Native.TryFileIdentity(handle, out ulong serial) != expected || volume != serial)
                throw new IOException("Private directory was replaced.");
        Native.DeleteVerified(path, expected, directory: true);
    }

    /// <summary>Release an abandoned binding without deleting the directory. Local edits and partial files remain for inspection.</summary>
    public bool DetachIncompleteFork(string directory, CancellationToken ct = default) => ReleaseIncomplete(directory, false, ct);

    /// <summary>Explicit recovery after cancellation or a crash. This deletes the incomplete fork including user edits.
    /// Completed workspaces, attached directories and live leases are never accepted.</summary>
    public bool DiscardIncompleteFork(string directory, CancellationToken ct = default) => ReleaseIncomplete(directory, true, ct);

    private bool ReleaseIncomplete(string directory, bool delete, CancellationToken ct)
    {
        using var guard = Enter(ct);
        var root = CheckRoot(directory);
        using var lease = AtomicFiles.Lock(WorkspaceFile(root, ".lease"), ct);
        string state = WorkspaceFile(root, ".json");
        if (!File.Exists(state)) return false;
        var binding = Read<Binding>(state);
        if (!binding.Owned || !binding.Incomplete || !Trees.PathComparer.Equals(binding.Root, root)) return false;
        if (delete && Directory.Exists(root))
        {
            Trees.NoLinks(root);
            if (Identity(root) != binding.Identity) throw new IOException("Incomplete workspace directory replaced.");
            Trees.DeleteDirectory(root, cancellationToken: ct);
        }
        File.Delete(state);
        return true;
    }
}

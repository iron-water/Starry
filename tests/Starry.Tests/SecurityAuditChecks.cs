using System.Diagnostics;
using System.Runtime.InteropServices;
using Starry;
using Microsoft.Win32.SafeHandles;

// Explicit offline ACL/ADS audit checks. Windows-only behavior is exercised on Windows; other platforms
// only verify explicit argument/cancellation validation and the PlatformNotSupportedException contract.
internal static class SecurityAuditChecks
{
    internal static void Run(DirectoryInfo fixture)
    {
        Reject<ArgumentException>(() => Trees.AuditSecurity(""));
        Reject<OperationCanceledException>(() => Trees.AuditSecurity(fixture.FullName, cancellationToken: new CancellationToken(true)));
        if (!OperatingSystem.IsWindows())
        {
            Reject<PlatformNotSupportedException>(() => Trees.AuditSecurity(fixture.FullName));
            Console.WriteLine("PASS offline ACL/ADS audit requires Windows and rejects other platforms explicitly");
            return;
        }

        Reject<ArgumentOutOfRangeException>(() => Trees.AuditSecurity(fixture.FullName, new SecurityAuditOptions { MaxEntries = 0 }));
        Reject<ArgumentOutOfRangeException>(() => Trees.AuditSecurity(fixture.FullName, new SecurityAuditOptions { MaxDepth = -1 }));
        Reject<ArgumentOutOfRangeException>(() => Trees.AuditSecurity(fixture.FullName, new SecurityAuditOptions { MaxSecurityDescriptorBytes = 0 }));
        Reject<ArgumentOutOfRangeException>(() => Trees.AuditSecurity(fixture.FullName, new SecurityAuditOptions { MaxStreamBufferBytes = 0 }));
        Console.WriteLine("PASS offline ACL/ADS audit validates its options");

        var clean = fixture.CreateSubdirectory("clean");
        var sub = clean.CreateSubdirectory("sub");
        File.WriteAllText(Path.Combine(clean.FullName, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(sub.FullName, "b.txt"), "beta");
        var cleanReport = Trees.AuditSecurity(clean.FullName);
        Check(cleanReport.Root == Path.TrimEndingDirectorySeparator(Path.GetFullPath(clean.FullName)),
            "audit root is the normalized full path");
        Check(cleanReport.Entries.Count == 4 && cleanReport.Directories == 2 && cleanReport.Files == 2 && cleanReport.Links == 0,
            "clean tree reports the root, one subdirectory and two files");
        var rootEntry = cleanReport.Entries[0];
        Check(rootEntry.RelativePath == "" && rootEntry.IsDirectory && rootEntry.Complete &&
              rootEntry.Owner is not null && rootEntry.Owner.StartsWith("S-1-", StringComparison.Ordinal) &&
              rootEntry.Group is not null && rootEntry.Group.StartsWith("S-1-", StringComparison.Ordinal) &&
              rootEntry.DaclPresent == true && rootEntry.DaclProtected is not null && (rootEntry.DaclAceCount ?? 0) > 0 &&
              rootEntry.DaclSha256 is { Length: 64 } && !rootEntry.HasNamedStreams,
            "root directory exposes owner, group, DACL fields and no named streams");
        Check(cleanReport.Complete && cleanReport.Clean && !cleanReport.Truncated && cleanReport.IncompleteReason is null &&
              cleanReport.AclFailures == 0 && cleanReport.StreamFailures == 0 && cleanReport.EnumerationFailures == 0 &&
              cleanReport.EntriesWithNamedStreams == 0 && cleanReport.NamedStreams == 0 &&
              cleanReport.NullDaclEntries == 0 && cleanReport.EmptyDaclEntries == 0,
            "a plain tree without ADS is complete and clean");
        string nested = "sub" + Path.DirectorySeparatorChar + "b.txt";
        var nestedEntry = cleanReport.Entries.Single(e => e.RelativePath == nested);
        Check(!nestedEntry.IsDirectory && nestedEntry.Complete && nestedEntry.Owner is not null && nestedEntry.DaclSha256 is { Length: 64 },
            "a nested file has a platform-relative path and complete metadata");
        Check(Trees.AuditSecurity(clean.FullName + Path.DirectorySeparatorChar).Root == cleanReport.Root,
            "a trailing directory separator is normalized");

        var singleReport = Trees.AuditSecurity(Path.Combine(clean.FullName, "a.txt"));
        Check(singleReport.Entries.Count == 1 && singleReport.Entries[0].RelativePath == "" &&
              !singleReport.Entries[0].IsDirectory && singleReport.Complete && singleReport.Clean,
            "a file root produces one complete entry");

        var adsDir = fixture.CreateSubdirectory("ads");
        string adsFile = Path.Combine(adsDir.FullName, "data.bin");
        File.WriteAllBytes(adsFile, [1, 2, 3, 4]);
        WriteAds(adsFile, "alpha", [1, 2, 3, 4, 5]);
        WriteAds(adsFile, "beta", [9, 8]);
        var adsReport = Trees.AuditSecurity(adsFile);
        var adsEntry = adsReport.Entries[0];
        Check(adsReport.Complete && !adsReport.Clean && adsReport.EntriesWithNamedStreams == 1 && adsReport.NamedStreams == 2 &&
              adsEntry.NamedStreams.Count == 2 && adsEntry.HasNamedStreams && adsEntry.Owner is not null,
            "named data streams are reported and make the report not clean");
        var alpha = adsEntry.NamedStreams.Single(s => s.Name == "alpha");
        var beta = adsEntry.NamedStreams.Single(s => s.Name == "beta");
        Check(alpha.Size == 5 && beta.Size == 2 && adsEntry.NamedStreams.All(s => s.Name.Length != 0 && !s.Name.Contains(':')),
            "named stream names and sizes are exact and exclude the unnamed default stream");
        var adsTreeReport = Trees.AuditSecurity(adsDir.FullName);
        Check(adsTreeReport.Complete && !adsTreeReport.Clean && adsTreeReport.Entries.Count == 2 &&
              adsTreeReport.EntriesWithNamedStreams == 1 && adsTreeReport.NamedStreams == 2,
            "a tree audit aggregates named stream findings across entries");

        var limits = fixture.CreateSubdirectory("limits");
        for (int i = 0; i < 3; i++) File.WriteAllText(Path.Combine(limits.FullName, $"f{i}.txt"), i.ToString());
        var maxEntries = Trees.AuditSecurity(limits.FullName, new SecurityAuditOptions { MaxEntries = 2 });
        Check(maxEntries.Truncated && !maxEntries.Complete && !maxEntries.Clean && maxEntries.IncompleteReason is not null &&
              maxEntries.Entries.Count == 2 && maxEntries.Entries[0].RelativePath == "",
            "MaxEntries stops the scan and marks the report truncated and incomplete");

        var maxDepth = Trees.AuditSecurity(limits.FullName, new SecurityAuditOptions { MaxDepth = 0 });
        Check(maxDepth.Truncated && !maxDepth.Complete && !maxDepth.Clean && maxDepth.IncompleteReason is not null &&
              maxDepth.Entries.Count == 1 && maxDepth.Entries[0].IsDirectory,
            "MaxDepth zero audits only the root and reports skipped children as truncated");

        var empty = fixture.CreateSubdirectory("empty");
        var emptyReport = Trees.AuditSecurity(empty.FullName, new SecurityAuditOptions { MaxDepth = 0 });
        Check(emptyReport.Complete && emptyReport.Clean && !emptyReport.Truncated && emptyReport.Entries.Count == 1,
            "an empty directory at MaxDepth zero is complete because nothing was skipped");

        var descriptorLimit = Trees.AuditSecurity(adsFile, new SecurityAuditOptions { MaxSecurityDescriptorBytes = 1 });
        Check(!descriptorLimit.Complete && !descriptorLimit.Clean && descriptorLimit.AclFailures == 1 &&
              descriptorLimit.StreamFailures == 0 && descriptorLimit.Entries[0].AclStatus == SecurityAuditStatus.TooLarge &&
              descriptorLimit.Entries[0].AclFailure?.Status == SecurityAuditStatus.TooLarge &&
              descriptorLimit.Entries[0].StreamsStatus == SecurityAuditStatus.Ok,
            "a security descriptor above the configured limit is TooLarge and never clean");

        var streamLimit = Trees.AuditSecurity(adsFile, new SecurityAuditOptions { MaxStreamBufferBytes = 23 });
        Check(!streamLimit.Complete && !streamLimit.Clean && streamLimit.StreamFailures == 1 && streamLimit.AclFailures == 0 &&
              streamLimit.Entries[0].StreamsStatus == SecurityAuditStatus.TooLarge &&
              streamLimit.Entries[0].StreamsFailure?.Status == SecurityAuditStatus.TooLarge &&
              streamLimit.Entries[0].AclStatus == SecurityAuditStatus.Ok,
            "a stream buffer below one entry header is TooLarge and never clean");

        string missing = Path.Combine(fixture.FullName, "missing-" + Guid.NewGuid().ToString("N"));
        var missingReport = Trees.AuditSecurity(missing);
        Check(!missingReport.Complete && !missingReport.Clean && !missingReport.Truncated &&
              missingReport.Entries.Count == 1 && missingReport.Entries[0].AclStatus == SecurityAuditStatus.NotFound &&
              missingReport.Entries[0].StreamsStatus == SecurityAuditStatus.NotFound &&
              missingReport.Entries[0].AclFailure?.Status == SecurityAuditStatus.NotFound &&
              missingReport.AclFailures == 1 && missingReport.StreamFailures == 1,
            "a missing root is an explicit NotFound failure and not presumed clean");

        string lockedFile = Path.Combine(fixture.FullName, "locked-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(lockedFile, "locked");
        SecurityAuditReport lockedReport;
        using (File.Open(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            lockedReport = Trees.AuditSecurity(lockedFile);
        // Windows sharing restrictions apply to data access. A metadata-only open can succeed
        // even when an exclusive writer is present. Compare with the unlocked descriptor.
        var unlocked = Trees.AuditSecurity(lockedFile);
        var locked = lockedReport.Entries.Single();
        Check(unlocked.Complete && (lockedReport.Complete
                ? locked.DaclSha256 == unlocked.Entries.Single().DaclSha256 && locked.Owner == unlocked.Entries[0].Owner &&
                  locked.AclStatus == SecurityAuditStatus.Ok && locked.StreamsStatus == SecurityAuditStatus.Ok
                : !lockedReport.Clean && (locked.AclFailure is not null || locked.StreamsFailure is not null)),
            "a data lock allows only the same verified metadata or an explicit failure");

        var linkTarget = fixture.CreateSubdirectory("link-target");
        File.WriteAllText(Path.Combine(linkTarget.FullName, "hidden.txt"), "target");
        string rootJunction = Path.Combine(fixture.FullName, "junction-" + Guid.NewGuid().ToString("N"));
        MakeJunction(rootJunction, linkTarget.FullName);
        var linkRootReport = Trees.AuditSecurity(rootJunction);
        Check(!linkRootReport.Complete && !linkRootReport.Clean && linkRootReport.Entries.Count == 1 &&
              linkRootReport.Entries[0].IsLink && linkRootReport.Entries[0].AclStatus == SecurityAuditStatus.ReparsePoint &&
              linkRootReport.Entries[0].StreamsStatus == SecurityAuditStatus.ReparsePoint && linkRootReport.Links == 1,
            "a junction root is refused as ReparsePoint without traversing its target");

        var throughReport = Trees.AuditSecurity(Path.Combine(rootJunction, "hidden.txt"));
        Check(!throughReport.Complete && !throughReport.Clean && throughReport.Entries.Count == 1 &&
              throughReport.Entries[0].AclStatus == SecurityAuditStatus.ReparsePoint && throughReport.Links == 1,
            "an intermediate junction in the root path is refused without following it");

        var tree = fixture.CreateSubdirectory("link-tree");
        File.WriteAllText(Path.Combine(tree.FullName, "plain.txt"), "plain");
        MakeJunction(Path.Combine(tree.FullName, "escape"), linkTarget.FullName);
        var treeReport = Trees.AuditSecurity(tree.FullName);
        Check(!treeReport.Complete && !treeReport.Clean && treeReport.Links == 1 && treeReport.Entries.Count == 3 &&
              treeReport.AclFailures == 1 && treeReport.StreamFailures == 1 &&
              treeReport.Entries.Any(e => e.RelativePath == "escape" && e.IsLink && !e.Complete &&
                  e.AclStatus == SecurityAuditStatus.ReparsePoint) &&
              treeReport.Entries.All(e => !e.RelativePath.Contains("hidden", StringComparison.OrdinalIgnoreCase)),
            "a link inside the tree is recorded as ReparsePoint and never descended");
    }

    private static void Check(bool result, string label)
    {
        if (!result) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static void WriteAds(string path, string streamName, byte[] content)
    {
        using var handle = CreateFileW(path + ":" + streamName, 0x40000000, 0, 0, 2, 0x80, 0);
        if (handle.IsInvalid) throw new IOException("Could not create ADS " + streamName + ": " + Marshal.GetLastPInvokeError());
        using var writer = new FileStream(handle, FileAccess.Write);
        writer.Write(content, 0, content.Length);
    }

    private static void MakeJunction(string link, string target)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = "/d /v:off /c mklink /J \"%TEST_LINK%\" \"%TEST_TARGET%\""
        };
        psi.Environment["TEST_LINK"] = link;
        psi.Environment["TEST_TARGET"] = target;
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Could not create junction fixture");
    }

    [DllImport("kernel32", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
}

using System.Diagnostics;
using System.Security.Cryptography;
using Starry;
using Starry.Store;

internal static class StateChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    internal static void Run(string root)
    {
        string P(string name) => Path.Combine(root, name);
        var options = new StoreOptions
        {
            Policy = path => path is "bin" or "obj" ? EntryPolicy.Derived : EntryPolicy.Track,
            SharedSmallFileEntries = 32,
            SharedSmallFileReadBytes = 65536
        };
        var store = SnapshotStore.Open(P("db"), options);
        var stamp = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        GenerationId Import(string name, string value, DateTime modified)
        {
            string dir = Directory.CreateDirectory(P(name)).FullName;
            string file = Path.Combine(dir, "Program.cs");
            File.WriteAllText(file, $"System.Console.WriteLine(\"{value}\");");
            File.WriteAllText(Path.Combine(dir, "Probe.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <UseAppHost>false</UseAppHost>
                    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                    <DebugType>none</DebugType>
                    <Deterministic>true</Deterministic>
                    <PathMap>$(MSBuildProjectDirectory)=/probe</PathMap>
                  </PropertyGroup>
                  <ItemGroup><Compile Include="Program.cs" /></ItemGroup>
                </Project>
                """);
            Directory.CreateDirectory(Path.Combine(dir, "bin", "cache"));
            File.WriteAllText(Path.Combine(dir, "bin", "cache", "ignored"), name);
            Directory.CreateDirectory(Path.Combine(dir, "docs"));
            File.WriteAllText(Path.Combine(dir, "docs", "stable"), "constant");
            File.Copy(file, Path.Combine(dir, "duplicate"));
            foreach (string path in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(path, modified);
            if (OperatingSystem.IsWindows() && name == "same") File.SetAttributes(file, FileAttributes.Hidden);
            return store.Initialize(name, dir);
        }

        var a = Import("a", "A", stamp);
        var same = Import("same", "A", stamp.AddDays(1));
        var b = Import("b", "B", stamp.AddDays(-1));
        var state = store.GetStateId(a);
        Check(a != same && state == store.GetStateId(same) && state != store.GetStateId(b) &&
            state.Value == store.Manifest(a).RootHash && store.DiffLogical(a, same).Count == 0 &&
            store.Manifest(a).GetEntry("bin") == null,
            "equal content shares StateId across mtimes, file IDs, Windows flags and generated outputs");
        Trees.CloneDirectory(P("a"), P("clone"), new CloneOptions { Policy = options.Policy });
        Check(!Directory.Exists(P("clone/bin")) && File.Exists(P("clone/Program.cs")),
            "directory cloning prunes generated output before descending");
        var sample = store.Manifest(a).GetEntry("Program.cs")!;
        static string Hash(TreeEntry item) => new TreeManifest([item], true).RootHash;
        var link = new TreeEntry("link", EntryKind.FileLink, LinkTarget: "file");
        Check(Hash(sample) == Hash(sample with { Mode = UnixFileMode.UserWrite, SnapshotOnly = true }) &&
            Hash(sample) != Hash(sample with { Mode = UnixFileMode.UserExecute }) &&
            Hash(sample) != Hash(sample with { RelativePath = "renamed" }) &&
            Hash(link) != Hash(link with { LinkTarget = "other" }) && Hash(link) != Hash(link with { InternalAbsolute = true }) &&
            Hash(link) != Hash(link with { Kind = EntryKind.DirectoryLink }), "identity includes paths, kinds, execute bits and link semantics");

        using var hot = store.Fork(a, P("hot"));
        string file = P("hot/Program.cs");
        File.SetLastWriteTimeUtc(file, stamp.AddMonths(1));
        var touched = hot.Checkpoint();
        Check(touched.Id == a && touched.ChangedPaths == 0 && hot.InspectChanges().Changes.Count == 0 &&
            Directory.GetDirectories(P("db/generations")).Length == 3, "mtime alone creates no generation");
        using (var editor = store.Fork(a, P("editor")))
        {
            File.SetLastWriteTimeUtc(P("editor/Program.cs"), stamp.AddMonths(1));
            Check(editor.Checkpoint().Id == a, "touch keeps the old generation before a real change");
            File.WriteAllText(P("editor/docs/stable"), "changed");
            var changed = editor.Checkpoint();
            var reopened = SnapshotStore.Open(store.Root, options);
            Check(changed.ChangedPaths == 1 && changed.Id != a &&
                reopened.GetStateId(changed.Id).Value == reopened.Manifest(changed.Id).RootHash &&
                reopened.DiffLogicalDelta(a, changed.Id).Changes.Single().RelativePath == Path.Combine("docs", "stable"),
                "a later nested delta agrees with full replay and excludes the touch");
            string input = P("editor/Program.cs");
            File.SetLastWriteTimeUtc(input, DateTime.UtcNow.AddMinutes(1));
            var future = File.GetLastWriteTimeUtc(input);
            editor.Restore(b);
            Check(File.GetLastWriteTimeUtc(input) > future, "a clock regression cannot move a changed file backwards");
        }

        var name = new RefName("scope/sub/head");
        Check(!store.TryGetRef(name, out _) && store.TryUpdateRef(name, null, a) && !store.TryUpdateRef(name, null, b),
            "nested ref creation requires absence");
        try
        {
            store.TryUpdateRef(name, a, new GenerationId(Guid.NewGuid().ToString("N")));
            throw new InvalidOperationException("Published an unknown target");
        }
        catch (IOException) { Check(store.GetRef(name) == a, "an absent target leaves the ref intact"); }
        var second = SnapshotStore.Open(store.Root, options);
        bool left = false, right = false;
        Parallel.Invoke(() => left = store.TryUpdateRef(name, a, b), () => right = second.TryUpdateRef(name, a, same));
        var winner = left ? b : same;
        Check(left != right && second.GetRef(name) == winner && !store.TryUpdateRef(name, a, null) &&
            store.TryUpdateRef(name, winner, null) && !second.TryGetRef(name, out _),
            "two writers have one CAS winner and stale deletion fails");

        var stable = P("hot/docs/stable");
        var untouched = File.GetLastWriteTimeUtc(stable);
        using var guard = File.Open(stable, FileMode.Open, FileAccess.Read, FileShare.Read);
        var first = Build(hot.Root, "A");
        string marker = P("hot/obj/cache-data");
        File.WriteAllText(marker, "keep");
        var oldTime = File.GetLastWriteTimeUtc(file);
        hot.Restore(b);
        var newTime = File.GetLastWriteTimeUtc(file);
        Check(newTime > oldTime && hot.Checkpoint().Id == b && Build(hot.Root, "B") != first,
            "switching A to older B recompiles changed inputs");
        hot.Restore(a);
        var last = Build(hot.Root, "A");
        using var clean = store.Fork(a, P("clean"));
        Check(File.GetLastWriteTimeUtc(file) > newTime && File.GetLastWriteTimeUtc(stable) == untouched &&
            File.ReadAllText(marker) == "keep" && hot.Checkpoint().Id == a && last == first && last == Build(clean.Root, "A"),
            "A to B to A incremental outputs match a clean build byte for byte, leaving unchanged files and derived data intact");
    }

    private static string Build(string directory, string expected)
    {
        string Dotnet(params string[] args)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("Unable to start dotnet");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException(stdout.Result + stderr.Result);
            return stdout.Result.Trim();
        }
        const string artifacts = "obj/artifacts-p1-starry";
        Dotnet("build", "Probe.csproj", "--nologo", "-warnaserror", "--artifacts-path", artifacts, "-p:NuGetAudit=false");
        string dll = Directory.GetFiles(Path.Combine(directory, artifacts, "bin"), "Probe.dll", SearchOption.AllDirectories).Single();
        string actual = Dotnet(dll);
        if (actual != expected) throw new InvalidOperationException($"Expected {expected}, executed {actual} in {directory}");
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll)));
    }
}

using System.Diagnostics;
using System.Text.RegularExpressions;
using Starry;

internal static class CreationTimeChecks
{
    internal static void Run(DirectoryInfo fixture, CloneMode mode)
    {
        if (!OperatingSystem.IsWindows()) return;
        var options = new CloneOptions { Mode = mode, MaxParallelism = 4 };
        var src = fixture.CreateSubdirectory("source");
        var stamp = new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234);
        var files = Enumerable.Range(0, 150).Select(i => Path.Combine(src.FullName, $"f{i:D3}")).ToArray();
        foreach (var (file, i) in files.Select((file, i) => (file, i)))
        {
            File.WriteAllBytes(file, new byte[i == 2 ? 8192 + 13 : i]);
            File.SetCreationTimeUtc(file, stamp.AddSeconds(i));
            File.SetLastWriteTimeUtc(file, stamp.AddDays(1).AddSeconds(i));
        }
        File.SetAttributes(files[1], FileAttributes.ReadOnly);
        try
        {
            void Verify(string from, string to)
            {
                if (File.GetCreationTimeUtc(from) != File.GetCreationTimeUtc(to) ||
                    File.GetLastWriteTimeUtc(from) != File.GetLastWriteTimeUtc(to) ||
                    !File.ReadAllBytes(from).SequenceEqual(File.ReadAllBytes(to)))
                    throw new IOException($"Timestamps or content differ for {to}");
            }
            foreach (var file in files.Take(4))
            {
                var to = Path.Combine(fixture.FullName, Path.GetFileName(file));
                Trees.CloneFile(file, to, options);
                Verify(file, to);
            }
            foreach (var kind in new[] { "batch", "identity", "sync" })
            {
                var dst = Path.Combine(fixture.FullName, kind);
                if (kind == "sync") Trees.SyncDirectory(src.FullName, dst, options);
                else Trees.CloneDirectory(src.FullName, dst, kind == "identity" ? options with { ManifestSink = new ManifestSink() } : options);
                foreach (var file in files) Verify(file, Path.Combine(dst, Path.GetFileName(file)));
                if (kind != "sync") continue;
                File.SetCreationTimeUtc(files[2], stamp.AddYears(1));
                if (Trees.SyncDirectory(src.FullName, dst, options).Files != 0)
                    throw new IOException("Creation time alone must not trigger a sync.");
                File.AppendAllText(files[2], "changed");
                Trees.SyncDirectory(src.FullName, dst, options);
                Verify(files[2], Path.Combine(dst, Path.GetFileName(files[2])));
            }
            var fresh = Path.Combine(fixture.FullName, "fresh");
            Trees.CloneFile(files[0], fresh, options with { PreserveTimestamps = false });
            if (File.GetCreationTimeUtc(fresh) == stamp) throw new IOException("Creation time opt-out ignored");
            Console.WriteLine($"PASS {mode} creation times including batch, manifest, sync and opt-out");
        }
        finally { File.SetAttributes(files[1], FileAttributes.Normal); }

        // Use real Windows Git index statistics. Avoid global config, templates and user hooks in the fixture.
        var repo = fixture.CreateSubdirectory("repo").FullName;
        var empty = fixture.CreateSubdirectory("empty").FullName;
        var trace = Path.Combine(fixture.FullName, "git.perf");
        string Git(string cwd, params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
            if (args[0] == "status") start.Environment["GIT_TRACE2_PERF"] = trace.Replace('\\', '/');
            foreach (var a in new[] { "-c", "core.hooksPath=" + empty, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid" }.Concat(args))
                start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new IOException(stderr);
            return stdout.GetAwaiter().GetResult();
        }
        Git(repo, "init", "-q", "--template=" + empty);
        for (int i = 0; i < 512; i++)
        {
            var path = Path.Combine(repo, $"f{i}");
            File.WriteAllText(path, "text");
            File.SetCreationTimeUtc(path, stamp);
            File.SetLastWriteTimeUtc(path, stamp.AddDays(1));
        }
        Git(repo, "add", "-A");
        Git(repo, "commit", "-qm", "fixture");
        var view = Path.Combine(fixture.FullName, "view");
        Trees.CloneDirectory(repo, view, options);
        if (Git(view, "status", "--porcelain").Length != 0) throw new IOException("Dirty cloned tree");
        var scans = Regex.Matches(File.ReadAllText(trace), @"refresh/sum_scan:(\d+)");
        if (scans.Count == 0 || scans.Any(m => int.Parse(m.Groups[1].Value) > 1))
            throw new IOException("Unexpected Git refresh scan count: " + string.Join(",", scans.Select(m => m.Value)));
        Console.WriteLine($"PASS {mode} Windows Git {scans[0].Value} / 512");
    }
}

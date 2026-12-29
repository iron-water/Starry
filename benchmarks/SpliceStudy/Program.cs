using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SpliceStudy;

if (args is not ["--smoke" or "--full"])
{
    Console.Error.WriteLine("From repository root: dotnet run -c Release --project benchmarks/SpliceStudy -- --smoke | --full");
    return 2;
}

bool smoke = args[0] == "--smoke";
int[] sizes = smoke ? [4, 8] : [100, 512];
int rounds = smoke ? 1 : 4;
var watch = Stopwatch.StartNew();
string root = Environment.CurrentDirectory;
if (!File.Exists(Path.Combine(root, "benchmarks", "SpliceStudy", "SpliceStudy.csproj")))
    throw new InvalidOperationException("Run from repository root.");
foreach (var part in new[] { "artifacts", "starry-030", "splice", Guid.NewGuid().ToString("N") })
{
    root = Path.Combine(root, part);
    if ((Directory.CreateDirectory(root).Attributes & FileAttributes.ReparsePoint) != 0)
        throw new IOException("Refusing linked output directory.");
}
string path = Path.Combine(root, "samples.jsonl");
using var log = new StreamWriter(File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
Console.WriteLine(path);
log.WriteLine(JsonSerializer.Serialize(new
{
    Event = "start", Utc = DateTimeOffset.UtcNow, Smoke = smoke, SizesMiB = sizes, Rounds = rounds,
    Runtime = RuntimeInformation.FrameworkDescription, OS = RuntimeInformation.OSDescription,
    Architecture = RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessorCount,
    PageBytes = Pages.Size, HashWork.LeafBytes
}));
try
{
    int rejected = Checks.Run();
    Console.WriteLine($"{rejected} invalid cases rejected; empty and one-byte round trips passed.");
    Console.WriteLine(" r MiB edit           shr.pgs       Flat  FixedFull FixedDelta     Splice   (payload bytes hashed)");
    var study = new Study(root, log);
    for (int round = 1; round <= rounds; round++)
        foreach (int size in sizes) study.Run(size, round);
    log.WriteLine(JsonSerializer.Serialize(new { Event = "pass", Rejected = rejected, ElapsedMs = watch.Elapsed.TotalMilliseconds }));
    Console.WriteLine($"PASS in {watch.Elapsed.TotalSeconds:F3}s including validation and recovery");
    return 0;
}
catch (Exception error)
{
    log.WriteLine(JsonSerializer.Serialize(new { Event = "fail", Error = error.Message, ElapsedMs = watch.Elapsed.TotalMilliseconds }));
    throw;
}
finally
{
    File.Delete(Path.Combine(root, "index.bin"));
    File.Delete(Path.Combine(root, "payload.bin"));
}

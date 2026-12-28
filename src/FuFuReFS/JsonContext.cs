using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace FuFuReFS;

[JsonSerializable(typeof(TreeEntry))]
[JsonSerializable(typeof(TreeManifest.Document))]
[JsonSerializable(typeof(ReFS.SealState))]
[JsonSerializable(typeof(RotatingCloneSource.State))]
[JsonSerializable(typeof(ConcurrentDictionary<string, int>))]
internal partial class FuFuReFSJsonContext : JsonSerializerContext;

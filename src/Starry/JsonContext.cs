using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace Starry;

[JsonSerializable(typeof(TreeEntry))]
[JsonSerializable(typeof(TreeManifest.Document))]
[JsonSerializable(typeof(Trees.SealState))]
[JsonSerializable(typeof(RotatingCloneSource.State))]
[JsonSerializable(typeof(ConcurrentDictionary<string, int>))]
internal partial class StarryJsonContext : JsonSerializerContext;

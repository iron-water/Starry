using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace FuFuReFS.Store;

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(GenerationId))]
[JsonSerializable(typeof(Pointer))]
[JsonSerializable(typeof(Binding))]
[JsonSerializable(typeof(Item))]
[JsonSerializable(typeof(SnapshotStore.Intent))]
[JsonSerializable(typeof(ExtentBinding))]
[JsonSerializable(typeof(CompactWorkspace.Draft))]
[JsonSerializable(typeof(LocalBackupSnapshot))]
[JsonSerializable(typeof(PoolRestartKey))]
[JsonSerializable(typeof(WarmPool.RestartDocument))]
[JsonSerializable(typeof(RotationState))]
internal partial class StoreJsonContext : JsonSerializerContext
{
    internal static JsonTypeInfo<T> TypeInfo<T>() =>
        (JsonTypeInfo<T>)(Default.GetTypeInfo(typeof(T)) ?? throw new NotSupportedException($"Unregistered JSON type: {typeof(T)}"));
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(MergeSessionState))]
internal partial class MergeSessionJsonContext : JsonSerializerContext;

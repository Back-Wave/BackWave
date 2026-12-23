using System.Text.Json.Serialization;

namespace BackWave.Storage;

[JsonSerializable(typeof(Guid[]))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class StoreJson : JsonSerializerContext;

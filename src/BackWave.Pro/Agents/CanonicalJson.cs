using System.Text.Json;

namespace BackWave.Pro.Agents;

/// <summary>The JSON Canonicalization Scheme of RFC 8785.</summary>
internal static class CanonicalJson
{
    public static byte[] Serialize(JsonElement element) => throw new NotSupportedException();

    public static bool IsLossless(JsonElement element) => throw new NotSupportedException();
}

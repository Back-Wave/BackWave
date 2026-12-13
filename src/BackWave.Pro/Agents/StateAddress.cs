using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>Where a state blob lives: HMAC-SHA256 of the state bytes under the run key.</summary>
[JsonConverter(typeof(StateAddressJsonConverter))]
internal readonly record struct StateAddress
{
    private readonly byte[] _bytes;

    private StateAddress(byte[] bytes) => _bytes = bytes;

    public ReadOnlyMemory<byte> Bytes => _bytes;

    public static StateAddress Of(ReadOnlySpan<byte> runKey, ReadOnlySpan<byte> state)
        => new(HMACSHA256.HashData(runKey, state));

    public static StateAddress Parse(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        StateBlobAddress.Validate(bytes);
        return new StateAddress(bytes);
    }

    /// <summary>True when <paramref name="state"/> is the content this address was computed from.</summary>
    public bool Matches(ReadOnlySpan<byte> runKey, ReadOnlySpan<byte> state)
        => CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(runKey, state), _bytes);

    public bool Equals(StateAddress other) => _bytes.AsSpan().SequenceEqual(other._bytes);

    public override int GetHashCode() => _bytes is null ? 0 : BitConverter.ToInt32(_bytes, 0);

    public override string ToString() => Convert.ToHexString(_bytes);
}

internal sealed class StateAddressJsonConverter : JsonConverter<StateAddress>
{
    public override StateAddress Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => StateAddress.Parse(reader.GetString() ?? throw new JsonException("A state address is null."));

    public override void Write(Utf8JsonWriter writer, StateAddress value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());
}

using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace BackWave.Pro.Agents;

/// <summary>Derives a slot's job id from its parent slot's job id and a label, so every retry derives the same id.</summary>
internal static class LineageIds
{
    /// <summary>The label of the one successor a continuing slot appends.</summary>
    public const string Next = "next";

    /// <summary>The label of the join a fan-out pass-through slot appends.</summary>
    public const string Join = "join";

    /// <summary>The id of the slot that reruns execution <paramref name="of"/>.</summary>
    public static Guid Rerun(Guid of) => Derive(of, "rerun");

    /// <summary>The id of fan-out branch <paramref name="name"/> under pass-through slot <paramref name="fork"/>.</summary>
    public static Guid Branch(Guid fork, string name) => Derive(fork, "branch:" + name);

    /// <summary>A version 8 UUID from SHA-256 over the parent id and the label.</summary>
    public static Guid Derive(Guid parent, string label)
    {
        const int MaxStackBytes = 256;
        var size = 16 + Encoding.UTF8.GetMaxByteCount(label.Length);
        var rented = size > MaxStackBytes ? ArrayPool<byte>.Shared.Rent(size) : null;
        try
        {
            var input = rented is null ? stackalloc byte[MaxStackBytes] : rented;
            parent.TryWriteBytes(input, bigEndian: true, out _);
            var length = 16 + Encoding.UTF8.GetBytes(label, input[16..]);

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(input[..length], hash);
            hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
            return new Guid(hash[..16], bigEndian: true);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}

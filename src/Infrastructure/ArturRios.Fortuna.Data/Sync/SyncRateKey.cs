using System.Buffers.Binary;

namespace ArturRios.Fortuna.Data.Sync;

/// <summary>
///     The journal id of an exchange rate, which has no public id of its own: the rate's id big-endian in the last
///     eight bytes, the rest zero (rate 255 is <c>00000000-0000-0000-0000-0000000000ff</c>).
/// </summary>
public static class SyncRateKey
{
    public static Guid ToPublicId(long rateId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rateId);
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        BinaryPrimitives.WriteInt64BigEndian(bytes[8..], rateId);

        return new Guid(bytes, bigEndian: true);
    }

    public static bool TryFromPublicId(Guid publicId, out long rateId)
    {
        Span<byte> bytes = stackalloc byte[16];
        publicId.TryWriteBytes(bytes, bigEndian: true, out _);
        rateId = BinaryPrimitives.ReadInt64BigEndian(bytes[8..]);
        if (bytes[..8].IndexOfAnyExcept((byte)0) < 0 && rateId > 0)
        {
            return true;
        }

        rateId = 0;

        return false;
    }
}

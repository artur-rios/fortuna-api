using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     Where a device stands in its account's feed: the account's journal sequence and the exchange rates' sequence it
///     has read through. On the wire an opaque string, the base64url of <c>1:{account:N}:{account sequence}:{rate
///     sequence}</c>, that the device only stores and sends back.
/// </summary>
public sealed record SyncCursor(Guid AccountId, long AccountSequence, long RateSequence)
{
    /// <summary>The start of <paramref name="accountId" />'s feed: nothing read yet.</summary>
    public static SyncCursor Start(Guid accountId) => new(accountId, 0, 0);

    private const string Version = "1";

    public string Encode() => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Join(':',
        Version,
        AccountId.ToString("N"),
        AccountSequence.ToString(CultureInfo.InvariantCulture),
        RateSequence.ToString(CultureInfo.InvariantCulture))));

    /// <summary>Reads a cursor <see cref="Encode" /> made; false for anything else.</summary>
    public static bool TryDecode(string? text, out SyncCursor cursor)
    {
        cursor = null!;
        if (string.IsNullOrEmpty(text) || !Base64Url.IsValid(text))
        {
            return false;
        }

        var parts = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(text)).Split(':');
        if (parts.Length != 4 ||
            parts[0] != Version ||
            !Guid.TryParseExact(parts[1], "N", out var account) ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var accountSequence) ||
            !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var rateSequence))
        {
            return false;
        }

        cursor = new SyncCursor(account, accountSequence, rateSequence);

        return true;
    }
}

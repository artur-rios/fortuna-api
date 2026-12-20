using System.Buffers.Text;
using System.Text;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Shared.Tests.Sync;

public sealed class SyncCursorTests
{
    private static readonly Guid Account = Guid.Parse("0B7C5A2E-6F1D-4C3A-9E8B-1D2C3B4A5F60");

    [UnitFact]
    public void GivenCursor_WhenEncoded_ThenBase64UrlOfVersionAccountAndSequences()
    {
        var text = new SyncCursor(Account, 42, 7).Encode();

        Assert.DoesNotContain('=', text);
        Assert.DoesNotContain('+', text);
        Assert.DoesNotContain('/', text);
        Assert.Equal("1:0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60:42:7", Encoding.UTF8.GetString(Base64Url.DecodeFromChars(text)));
    }

    [UnitTheory]
    [InlineData(0L, 0L)]
    [InlineData(42L, 7L)]
    [InlineData(long.MaxValue, long.MaxValue)]
    public void GivenEncodedCursor_WhenDecoded_ThenTheSameCursor(long accountSequence, long rateSequence)
    {
        var cursor = new SyncCursor(Account, accountSequence, rateSequence);

        Assert.True(SyncCursor.TryDecode(cursor.Encode(), out var decoded));

        Assert.Equal(cursor, decoded);
    }

    [UnitFact]
    public void GivenAccount_WhenStarted_ThenNothingReadYet()
    {
        Assert.Equal(new SyncCursor(Account, 0, 0), SyncCursor.Start(Account));
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64url!")]
    [InlineData("2:0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60:1:2")]
    [InlineData("1:0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60:1:2")]
    [InlineData("1:nope:1:2")]
    [InlineData("1:0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60:-1:2")]
    [InlineData("1:0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60:+1:2")]
    [InlineData("1:0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60:1:x")]
    [InlineData("1:0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60:1")]
    [InlineData("1:0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60:1:2:3")]
    [InlineData("1:0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60:99999999999999999999:2")]
    public void GivenMalformedText_WhenDecoded_ThenRefused(string? plain)
    {
        // Each case is the cursor's plain text, encoded as a cursor would be, except the two that are no base64url.
        var text = plain is null or "" or "not base64url!" ? plain : Base64Url.EncodeToString(Encoding.UTF8.GetBytes(plain));

        Assert.False(SyncCursor.TryDecode(text, out _));
    }
}

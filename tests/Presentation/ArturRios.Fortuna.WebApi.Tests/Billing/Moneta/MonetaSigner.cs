using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ArturRios.Fortuna.WebApi.Tests.Billing.Moneta;

/// <summary>
///     Signs a webhook body the way Moneta does (Standard Webhooks): the three <c>webhook-*</c> headers, the signature
///     an HMAC-SHA256 of <c>{id}.{timestamp}.{body}</c> under the secret's base64 key. Ported from heimdall-api's
///     tests/Presentation/ArturRios.Heimdall.WebApi.Tests/Support/Moneta/MonetaSigner.cs.
/// </summary>
public static class MonetaSigner
{
    private const string SecretPrefix = "whsec_";

    public static IReadOnlyDictionary<string, string> Sign(string body, string secret, DateTimeOffset at, string id)
    {
        var key = Convert.FromBase64String(secret[SecretPrefix.Length..]);
        var timestamp = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = Convert.ToBase64String(
            HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));

        return new Dictionary<string, string>
        {
            ["webhook-id"] = id,
            ["webhook-timestamp"] = timestamp,
            ["webhook-signature"] = $"v1,{signature}"
        };
    }
}

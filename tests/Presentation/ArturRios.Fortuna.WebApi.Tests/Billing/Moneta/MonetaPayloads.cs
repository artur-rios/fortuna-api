using System.Text.Json;
using ArturRios.Billing;

namespace ArturRios.Fortuna.WebApi.Tests.Billing.Moneta;

/// <summary>
///     Moneta's settings and webhook bodies for Fortuna's tests: a <c>subscription.*</c> event whose subscription's
///     metadata carries the profile's reference and its proof, as the package puts them on the checkout. The bodies
///     are ported from heimdall-api's
///     tests/Presentation/ArturRios.Heimdall.WebApi.Tests/Support/Moneta/MonetaPayloads.cs.
/// </summary>
public static class MonetaPayloads
{
    /// <summary>A webhook secret for tests: <c>whsec_</c> and base64.</summary>
    public const string Secret = "whsec_dGVzdC1zZWNyZXQtZm9yLWZvcnR1bmE=";

    /// <summary>The price ids the tests register: both plans, in both periods.</summary>
    public const string PriceIds =
        "sync:price_sync_m:price_sync_y,sync-open-finance:price_of_m:price_of_y";

    /// <summary>
    ///     A <c>subscription.*</c> event. <paramref name="reference" /> is signed with <paramref name="proofSecret" />
    ///     (the test secret by default); a null reference sends no metadata.
    /// </summary>
    public static string Subscription(
        string type,
        string state,
        string id,
        string priceId,
        string? reference,
        DateTimeOffset createdAt,
        string eventId,
        DateTimeOffset? periodEnd = null,
        string customerId = "cus_fortuna",
        string? proofSecret = null,
        bool cancelAtPeriodEnd = false) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = eventId,
            ["type"] = type,
            ["createdAt"] = createdAt.ToString("O"),
            ["data"] = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["customerId"] = customerId,
                ["priceId"] = priceId,
                ["quantity"] = 1,
                ["couponCode"] = null,
                ["currency"] = "BRL",
                ["state"] = state,
                ["givesAccess"] = state is "Active" or "Trialing" or "PastDue",
                ["currentPeriodStart"] = createdAt.ToString("O"),
                ["currentPeriodEnd"] = (periodEnd ?? createdAt.AddMonths(1)).ToString("O"),
                ["trialEnd"] = null,
                ["cancelAtPeriodEnd"] = cancelAtPeriodEnd,
                ["canceledAt"] = null,
                ["suspendedAt"] = null,
                ["scheduledPriceId"] = null,
                ["scheduledQuantity"] = null,
                ["metadata"] = reference is null
                    ? new Dictionary<string, string>()
                    : ReferenceProof.Fields(reference, proofSecret ?? Secret)
            }
        });
}

namespace ArturRios.Fortuna.WebApi.Tests.Billing.Moneta;

/// <summary>Moneta's settings and webhook bodies for Fortuna's tests.</summary>
public static class MonetaPayloads
{
    /// <summary>A webhook secret for tests: <c>whsec_</c> and base64.</summary>
    public const string Secret = "whsec_dGVzdC1zZWNyZXQtZm9yLWZvcnR1bmE=";

    /// <summary>The price ids the tests register: both plans, in both periods.</summary>
    public const string PriceIds =
        "sync:price_sync_m:price_sync_y,sync-open-finance:price_of_m:price_of_y";
}

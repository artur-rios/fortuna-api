using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Shared.Sync;

namespace ArturRios.Fortuna.Query.Output;

/// <summary>An exchange rate the change feed carries: an upsert keyed by its first four fields.</summary>
public sealed class SyncRateOutput
{
    /// <summary>The ISO 4217 code of the currency the rate converts from.</summary>
    public string BaseCurrency { get; set; } = string.Empty;

    /// <summary>The ISO 4217 code of the currency the rate converts to.</summary>
    public string QuoteCurrency { get; set; } = string.Empty;

    public DateOnly RateDate { get; set; }

    /// <summary><c>published</c> or <c>manual</c>.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>The exact rate.</summary>
    public decimal Rate { get; set; }

    internal static SyncRateOutput From(SyncRateChange rate) => new()
    {
        BaseCurrency = rate.BaseCurrency,
        QuoteCurrency = rate.QuoteCurrency,
        RateDate = rate.RateDate,
        Source = rate.Source == ExchangeRateSource.Manual ? "manual" : "published",
        Rate = rate.Rate
    };
}

using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Output;

/// <summary>Whether the server takes payments and, when it does, the plans it sells (UC-83).</summary>
public sealed class ServerQueryOutput : QueryOutput
{
    public bool PaymentsEnabled { get; set; }

    /// <summary>Whether the server keeps the change journal the apps' local copies synchronize through.</summary>
    public bool LocalCopies { get; set; }

    public IReadOnlyList<PlanOffer> Plans { get; set; } = [];
}

public sealed class PlanOffer
{
    public Plan Plan { get; set; }

    public long AttachmentBytes { get; set; }

    public int Connections { get; set; }

    /// <summary>One entry per period Moneta's catalogue prices; empty until Moneta has answered.</summary>
    public IReadOnlyList<PlanPrice> Prices { get; set; } = [];
}

public sealed class PlanPrice
{
    public BillingPeriod Period { get; set; }

    public IReadOnlyList<PriceAmount> Amounts { get; set; } = [];
}

/// <summary>A price in the minor units of its currency, for example cents.</summary>
public sealed class PriceAmount
{
    /// <summary>The ISO 4217 code, for example <c>BRL</c>.</summary>
    public string CurrencyCode { get; set; } = string.Empty;

    public long Amount { get; set; }
}

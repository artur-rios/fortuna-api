using ArturRios.Mediator.Command;

namespace ArturRios.Fortuna.Command.Output;

public sealed class StartCheckoutCommandOutput : CommandOutput
{
    /// <summary>Moneta's hosted checkout page; the client opens it.</summary>
    public Uri CheckoutUrl { get; init; } = null!;
}

public sealed class ChangePlanCommandOutput : CommandOutput
{
    public const string Now = "now";
    public const string PeriodEnd = "periodEnd";

    /// <summary><c>now</c> or <c>periodEnd</c>: when Moneta applies the change.</summary>
    public string Applies { get; init; } = string.Empty;

    /// <summary>The end of the period already paid, when the change applies then.</summary>
    public DateTimeOffset? At { get; init; }
}

public sealed class CancelSubscriptionCommandOutput : CommandOutput
{
    /// <summary>The date the plan ends: the end of the period already paid.</summary>
    public DateTimeOffset EndsAt { get; init; }
}

public sealed class OpenCustomerAreaCommandOutput : CommandOutput
{
    /// <summary>A session link to Moneta's customer area; a credential, so never logged.</summary>
    public Uri Url { get; init; } = null!;
}

public sealed class GrantPlanCommandOutput : CommandOutput
{
    public ArturRios.Fortuna.Domain.Billing.Plan Plan { get; init; }

    public DateTimeOffset? Until { get; init; }
}

public sealed class RemoveGrantCommandOutput : CommandOutput
{
    /// <summary>When the user's server data is deleted if no plan is held again.</summary>
    public DateTimeOffset? DataDeletesAt { get; init; }
}

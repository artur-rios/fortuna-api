using System.Text.Json.Serialization;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Mediator.Command;

namespace ArturRios.Fortuna.Command.Input;

/// <summary>Starts a Moneta hosted checkout for a plan and a period (UC-84).</summary>
public sealed class StartCheckoutCommand : BaseCommand
{
    public Plan Plan { get; set; }

    public BillingPeriod Period { get; set; }

    /// <summary>
    ///     The request's own bearer token, set by the controller and never read from the body: a profile with no
    ///     email asks Heimdall for it with the person's own token (FR-BL-21).
    /// </summary>
    [JsonIgnore]
    public string? BearerToken { get; set; }
}

/// <summary>Moves the paid subscription to another plan or period, on Moneta's timing (UC-86).</summary>
public sealed class ChangePlanCommand : BaseCommand
{
    public Plan Plan { get; set; }

    public BillingPeriod Period { get; set; }
}

/// <summary>Cancels the paid subscription at the end of the period already paid (UC-87).</summary>
public sealed class CancelSubscriptionCommand : BaseCommand;

/// <summary>Opens a session in Moneta's customer area (UC-88).</summary>
public sealed class OpenCustomerAreaCommand : BaseCommand;

/// <summary>Grants a plan to a user, with no end or until a date (UC-90, FR-BL-19).</summary>
public sealed class GrantPlanCommand : BaseCommand
{
    [JsonIgnore]
    public Guid UserId { get; set; }

    public Plan Plan { get; set; }

    /// <summary>When the grant ends; none for a grant with no end. Must be in the future.</summary>
    public DateTimeOffset? Until { get; set; }
}

/// <summary>Removes a user's grant, which ends it (UC-90 AF).</summary>
public sealed class RemoveGrantCommand : BaseCommand
{
    [JsonIgnore]
    public Guid UserId { get; set; }
}

using System.Diagnostics.CodeAnalysis;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     Whether the subscription lets a Pluggy synchronization run (FR-BL-12, FR-BL-13). <see cref="Refusal" /> is the one
///     decision: the API's billing filter takes it for <c>/sync</c> and the connection routes, and this gate for what a
///     filter cannot see, a retried synchronization job and a job queued before a suspension. With payments off it
///     refuses nothing.
/// </summary>
public sealed class SynchronizationGate(
    BillingOptions billing,
    IBillingProfiles profiles,
    ISubscriptionStore subscriptions)
{
    /// <summary>Whether the requests of this actor are gated: a Heimdall user's, never the local account's or an administrator's.</summary>
    public static bool IsGated([NotNullWhen(true)] RequestActor? actor) =>
        actor is { IsLocal: false } && actor.RoleId == (int)HeimdallRoles.User;

    /// <summary>
    ///     The refusal's message (<see cref="BillingRefusal.ForMessage" /> gives its code), or null when the subscription
    ///     admits the server and, as asked, includes Open Finance and does not pause synchronization.
    /// </summary>
    public static string? Refusal(Subscription? subscription, bool openFinance, bool synchronization)
    {
        if (subscription is not { AdmitsServer: true })
        {
            return BillingMessages.SubscriptionRequired;
        }

        if (openFinance && !subscription.IncludesOpenFinance)
        {
            return BillingMessages.OpenFinanceRequired;
        }

        return synchronization && subscription.PausesSynchronization ? BillingMessages.PaymentOverdue : null;
    }

    /// <summary>The refusal of a Pluggy synchronization the actor asks for, with payments on, or null.</summary>
    public async Task<string?> RefuseCallerAsync(RequestActor? actor, CancellationToken cancellationToken)
    {
        if (!billing.PaymentsEnabled || !IsGated(actor))
        {
            return null;
        }

        var profile = await profiles.FindByExternalSubjectAsync(actor.SubjectId, cancellationToken);
        var subscription = profile is null
            ? null
            : await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);

        return Refusal(subscription, openFinance: true, synchronization: true);
    }

    /// <summary>
    ///     The refusal of a queued synchronization of this profile's, with payments on, or null. A job carries no role,
    ///     so only a live subscription that pauses synchronization or lacks Open Finance refuses it: an owner holding
    ///     none (the local account, an administrator) was never gated, and an ended one's connections are revoked.
    /// </summary>
    public async Task<string?> RefuseOwnerAsync(long userId, CancellationToken cancellationToken)
    {
        if (!billing.PaymentsEnabled)
        {
            return null;
        }

        var subscription = await subscriptions.FindByUserAsync(userId, cancellationToken);

        return subscription is { IsLive: true }
            ? Refusal(subscription, openFinance: true, synchronization: true)
            : null;
    }
}

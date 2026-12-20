using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     Who a subscription route acts for: a Heimdall user's own profile. The local account and the administrators
///     never subscribe (UC-84 AF-06), so they are refused even if a route's role check let them through.
/// </summary>
public static class BillingCaller
{
    /// <summary>The caller's billing profile, or the refusal message.</summary>
    public static async Task<(BillingProfile? Profile, string? Refusal)> ResolveAsync(
        IRequestActorAccessor actors,
        IBillingProfiles profiles,
        CancellationToken cancellationToken)
    {
        var actor = actors.Actor;
        if (actor is null || actor.IsLocal || actor.RoleId != (int)HeimdallRoles.User)
        {
            return (null, BillingMessages.HeimdallUserRequired);
        }

        var profile = await profiles.FindByExternalSubjectAsync(actor.SubjectId, cancellationToken);

        return profile is null ? (null, UserProfileMessages.ProfileNotFound) : (profile, null);
    }
}

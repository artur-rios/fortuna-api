using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;

namespace ArturRios.Fortuna.WebApi.Security;

/// <summary>
///     With payments on, a Heimdall user without a subscription that admits the server (FR-BL-11) is refused with
///     402 on every route of the API but those they need to subscribe, to leave with their data and to sign in. The
///     local account and the administrators are never gated. Runs after <see cref="UserProfileProvisioningMiddleware" />,
///     so the profile exists.
/// </summary>
public sealed class SubscriptionGateMiddleware(RequestDelegate next)
{
    /// <summary>Routes a person without a subscription can still call; each is open with its sub-paths.</summary>
    public static readonly IReadOnlyList<PathString> OpenPaths =
    [
        new("/api/me/consents"),
        new("/api/me/data-export"),
        new("/api/me/erasure"),
        new("/api/server"),
        // Administrator routes with no financial data: every action needs SystemAdmin, who is never gated.
        new("/api/users"),
        new("/api/subscription"),
        new("/api/billing"),
        new("/api/auth"),
        new("/api/currencies"),
        new("/healthcheck")
    ];

    private static readonly PathString Api = new("/api");
    private static readonly PathString Me = new("/api/me");

    public async Task InvokeAsync(
        HttpContext context,
        IRequestActorAccessor actorAccessor,
        BillingOptions billing,
        IBillingProfiles profiles,
        ISubscriptionStore subscriptions)
    {
        var actor = actorAccessor.Actor;
        if (billing.PaymentsEnabled &&
            actor is { IsLocal: false } &&
            actor.RoleId == (int)HeimdallRoles.User &&
            IsGated(context.Request.Path) &&
            !await AdmitsAsync(actor, profiles, subscriptions, context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status402PaymentRequired;
            await context.Response.WriteAsJsonAsync(
                BillingGateResponses.Body(BillingRefusal.SubscriptionRequired, BillingMessages.SubscriptionRequired),
                context.RequestAborted);

            return;
        }

        await next(context);
    }

    /// <summary>Whether <paramref name="path" /> is under the API and not one of the open routes (case and a trailing slash are ignored).</summary>
    public static bool IsGated(PathString path)
    {
        if (!path.StartsWithSegments(Api, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // /api/me itself is open; its other sub-paths are open only when listed.
        if (path.StartsWithSegments(Me, StringComparison.OrdinalIgnoreCase, out var remaining) &&
            (!remaining.HasValue || remaining.Value == "/"))
        {
            return false;
        }

        return !OpenPaths.Any(open => path.StartsWithSegments(open, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<bool> AdmitsAsync(
        RequestActor actor,
        IBillingProfiles profiles,
        ISubscriptionStore subscriptions,
        CancellationToken cancellationToken)
    {
        var profile = await profiles.FindByExternalSubjectAsync(actor.SubjectId, cancellationToken);
        if (profile is null)
        {
            return false;
        }

        var subscription = await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);

        return subscription is { AdmitsServer: true };
    }
}

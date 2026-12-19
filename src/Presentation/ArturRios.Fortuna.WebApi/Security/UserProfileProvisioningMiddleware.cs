using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;

namespace ArturRios.Fortuna.WebApi.Security;

/// <summary>
///     Ensures every authenticated Heimdall subject has one local Fortuna profile. A subject known
///     to be provisioned is not looked up again until its cache entry expires or it is erased.
/// </summary>
public sealed class UserProfileProvisioningMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        IRequestActorAccessor actorAccessor,
        IUserProfileProvisioner profiles,
        IProvisionedProfileCache provisioned,
        BillingOptions billing,
        IHeimdallPersonGateway heimdallPersons)
    {
        var actor = actorAccessor.Actor;
        // Erasure must only operate on an existing Fortuna account. Provisioning here would
        // recreate an erased profile on a repeated request before the handler can return 404.
        // Routing ignores case and a trailing slash, so the check must too.
        var isErasureRequest = IsErasurePath(context.Request.Path);
        if (actor is not null && !actor.IsLocal && !isErasureRequest)
        {
            if (string.IsNullOrWhiteSpace(actor.DisplayName))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;

                return;
            }

            if (!provisioned.IsProvisioned(actor.SubjectId))
            {
                await profiles.GetOrCreateAsync(
                    actor.SubjectId,
                    actor.DisplayName,
                    context.RequestAborted);
                provisioned.MarkProvisioned(actor.SubjectId);
            }

            if (billing.PaymentsEnabled && actor.RoleId == (int)HeimdallRoles.User)
            {
                await KeepEmailAsync(context, actor, profiles, provisioned, heimdallPersons);
            }
        }

        await next(context);
    }

    // Billing emails go to the address Heimdall holds, read with the person's own token (FR-BL-21). Asked once per
    // process; a failure is remembered for five minutes and never fails the request.
    private static async Task KeepEmailAsync(
        HttpContext context,
        RequestActor actor,
        IUserProfileProvisioner profiles,
        IProvisionedProfileCache provisioned,
        IHeimdallPersonGateway heimdallPersons)
    {
        if (provisioned.IsEmailSettled(actor.SubjectId))
        {
            return;
        }

        try
        {
            var cancellationToken = context.RequestAborted;
            if (await profiles.HasEmailAsync(actor.SubjectId, cancellationToken))
            {
                provisioned.MarkEmailKnown(actor.SubjectId);

                return;
            }

            var token = BearerToken(context.Request);
            var email = token is null
                ? null
                : await heimdallPersons.GetEmailAsync(token, actor.SubjectId, cancellationToken);
            if (string.IsNullOrWhiteSpace(email))
            {
                provisioned.MarkEmailFailed(actor.SubjectId);

                return;
            }

            await profiles.RecordEmailAsync(actor.SubjectId, email, cancellationToken);
            provisioned.MarkEmailKnown(actor.SubjectId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            provisioned.MarkEmailFailed(actor.SubjectId);
        }
    }

    private static string? BearerToken(HttpRequest request)
    {
        const string scheme = "Bearer ";
        var header = request.Headers.Authorization.ToString();

        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) && header.Length > scheme.Length
            ? header[scheme.Length..].Trim()
            : null;
    }

    public static bool IsErasurePath(PathString path) =>
        path.StartsWithSegments(ErasurePath, StringComparison.OrdinalIgnoreCase, out var remaining) &&
        (!remaining.HasValue || remaining.Value == "/");

    private static readonly PathString ErasurePath = new("/api/me/erasure");
}

using ArturRios.Fortuna.Domain.Billing;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     The one rule for whether an archive import is held to a plan's attachment allowance (FR-BL-14, UC-92 AF-03),
///     taken at the request and again by the job. It applies only with payments on, to an import a billed user asked
///     for (the user the billing gates apply to: a Heimdall user, never the local account or an administrator, as for
///     an attachment upload), and only while the subscription admits the server, since a plan is what sets an
///     allowance. The job cannot see the request's actor, so the import records whether its requester was billed.
/// </summary>
public static class ArchiveImportQuota
{
    /// <summary>The bytes of attachments the plan allows, or null when no allowance applies.</summary>
    public static long? Allowance(BillingOptions billing, bool billed, Subscription? subscription) =>
        billing.PaymentsEnabled && billed && subscription is { AdmitsServer: true }
            ? PlanCatalog.AttachmentBytes(subscription.Plan)
            : null;
}

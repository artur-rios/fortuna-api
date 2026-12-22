using ArturRios.Billing;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Billing;

/// <summary>
///     <see cref="IBillingEventLedger" /> on PostgreSQL and SQLite: the event is inserted first, so the unique index on
///     <c>(provider, provider_event_id)</c> makes a redelivery a duplicate (on PostgreSQL, a concurrent one waits for
///     the first to commit); the subscription is then read, applied and saved with its <c>UpdatedAt</c> concurrency
///     token, all in one transaction.
/// </summary>
/// <remarks>
///     Moneta promises neither order nor a single delivery. Two events for one profile may read the same subscription;
///     the second to save finds its token changed (or, for a profile's first subscription, the unique user index
///     taken), its transaction is rolled back, event included, and the whole unit runs once more from a cleared change
///     tracker, so it reads what the first wrote and the subscription's <c>LastEventAt</c> keeps an older event from
///     moving it back. The webhook's scope tracks nothing else, so clearing the tracker loses nothing.
/// </remarks>
public sealed class EfBillingEventLedger(AppDbContext context, TimeProvider timeProvider) : IBillingEventLedger
{
    /// <summary>The unique index that records a provider's event once.</summary>
    public const string EventIndex = "ix_billing_event_provider_provider_event_id";

    /// <summary>The unique index that keeps one subscription per profile.</summary>
    public const string SubscriptionUserIndex = "ix_subscription_user_id";

    public async Task<LedgerOutcome> RecordAsync(
        string provider,
        BillingProviderEvent providerEvent,
        Func<Subscription, Task<SubscriptionChange>> apply,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(providerEvent);
        ArgumentNullException.ThrowIfNull(apply);

        try
        {
            return await AttemptAsync(provider, providerEvent, apply, cancellationToken);
        }
        catch (DbUpdateException exception) when (IsConflict(exception))
        {
            context.ChangeTracker.Clear();

            return await AttemptAsync(provider, providerEvent, apply, cancellationToken);
        }
    }

    private async Task<LedgerOutcome> AttemptAsync(
        string provider,
        BillingProviderEvent providerEvent,
        Func<Subscription, Task<SubscriptionChange>> apply,
        CancellationToken cancellationToken)
    {
        if (await FindProfileAsync(providerEvent.Subscription, cancellationToken) is not { } userId)
        {
            return LedgerOutcome.UnknownProfile;
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var recorded = new BillingEvent(
            provider,
            providerEvent.EventId,
            providerEvent.EventType,
            providerEvent.OccurredAt,
            timeProvider.GetUtcNow());
        recorded.RecordedFor(userId);
        context.BillingEvents.Add(recorded);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (DatabaseException.IsUniqueViolation(exception, EventIndex))
        {
            await transaction.RollbackAsync(cancellationToken);
            context.Entry(recorded).State = EntityState.Detached;

            return LedgerOutcome.Duplicate;
        }

        // A profile with no subscription gets a new one, attached only once something was applied to it.
        var subscription = await context.Subscriptions.SingleOrDefaultAsync(
                               item => item.UserId == userId,
                               cancellationToken)
                           ?? Subscription.ForUser(userId);
        var change = await apply(subscription);
        if (change.Changed)
        {
            recorded.AppliedTo(userId);
        }

        if (subscription.Source is not null && context.Entry(subscription).State == EntityState.Detached)
        {
            context.Subscriptions.Add(subscription);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return change.Changed ? LedgerOutcome.Applied : LedgerOutcome.NotApplied;
    }

    /// <summary>
    ///     The profile whose public id is the event's verified reference, else the one holding its subscription id.
    ///     Null for an event about no subscription, or about one no Fortuna profile holds (another app's).
    /// </summary>
    private async Task<long?> FindProfileAsync(ProviderSubscription? subscription, CancellationToken cancellationToken)
    {
        if (subscription is null)
        {
            return null;
        }

        if (Guid.TryParse(subscription.Reference, out var publicId))
        {
            var byReference = await context.UserProfiles
                .Where(item => item.PublicId == publicId)
                .Select(item => (long?)item.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (byReference is not null)
            {
                return byReference;
            }
        }

        return await context.Subscriptions
            .Where(item => item.ProviderSubscriptionId == subscription.Id)
            .Select(item => (long?)item.UserId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static bool IsConflict(DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException ||
        DatabaseException.IsUniqueViolation(exception, SubscriptionUserIndex);
}

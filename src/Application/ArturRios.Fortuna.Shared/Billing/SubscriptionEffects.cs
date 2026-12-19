using ArturRios.Fortuna.Domain.Billing;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     What follows a committed subscription change (FR-BL-15, FR-BL-17): a plan that stops including Open Finance
///     revokes the user's connections and deletes their items at Pluggy, and an end emails the user through Hermes.
///     Each is tried once here; what fails is left for the daily run (<see cref="BillingRun" />), which finds it again
///     from the stored state: a pending <see cref="PluggyItemDeletion" />, a live connection beyond the plan, an ended
///     subscription whose email was not sent. Ending twice is harmless: an email goes only while it is not marked
///     sent.
/// </summary>
public sealed class SubscriptionEffects(
    BillingOptions options,
    ISubscriptionStore subscriptions,
    IBillingConnectionStore connections,
    IBillingProfiles profiles,
    IPluggyItemGateway pluggy,
    IBillingEmailSender email,
    TimeProvider clock,
    ILogger<SubscriptionEffects> logger) : ISubscriptionEffects
{
    public async Task AfterChangeAsync(long userId, SubscriptionChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var now = clock.GetUtcNow();
        if (change.LostOpenFinance || change.Ended)
        {
            var queued = await RemoveConnectionsAsync(userId, now, cancellationToken);
            await DeleteItemsAsync(queued, now, cancellationToken);
        }

        if (change.Ended)
        {
            await SendEndEmailAsync(userId, now, cancellationToken);
        }
    }

    public async Task DeleteQueuedItemsAsync(
        IReadOnlyCollection<string> externalReferences,
        CancellationToken cancellationToken)
    {
        if (externalReferences.Count == 0)
        {
            return;
        }

        var pending = await connections.PendingDeletionsAsync(cancellationToken);
        await DeleteItemsAsync(
            [.. pending.Where(item => externalReferences.Contains(item.ExternalReference))],
            clock.GetUtcNow(),
            cancellationToken);
    }

    /// <summary>Revokes the user's live connections and queues their Pluggy items' deletion; tries none of them.</summary>
    public Task<IReadOnlyList<PluggyItemDeletion>> RemoveConnectionsAsync(
        long userId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        connections.RevokeAllAsync(userId, now, cancellationToken);

    /// <summary>
    ///     Asks Pluggy once for each deletion, marking it completed or counting the attempt, and saves. Returns how many
    ///     completed.
    /// </summary>
    public async Task<int> DeleteItemsAsync(
        IReadOnlyList<PluggyItemDeletion> deletions,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (deletions.Count == 0)
        {
            return 0;
        }

        var completed = 0;
        foreach (var deletion in deletions)
        {
            if (await pluggy.DeleteAsync(deletion.ExternalReference, cancellationToken))
            {
                deletion.Completed(now);
                completed++;
            }
            else
            {
                deletion.Failed();
            }
        }

        await connections.SaveAsync(cancellationToken);
        if (completed < deletions.Count)
        {
            logger.LogWarning(
                "Pluggy did not delete {Failed} of {Count} items; they are tried again on the next daily run",
                deletions.Count - completed,
                deletions.Count);
        }

        return completed;
    }

    /// <summary>
    ///     Sends the end's email, unless it was sent, the subscription is live again, or its data is already due for
    ///     deletion (the email would announce a deletion under way). True when Hermes accepted it.
    /// </summary>
    public Task<bool> SendEndEmailAsync(long userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        SendAsync(
            userId,
            subscription => subscription.EndEmailSentAt is null,
            email.SendEndedAsync,
            subscription => subscription.MarkEndEmailSent(now),
            now,
            cancellationToken);

    /// <summary>
    ///     Sends the warning once the deletion is the configured days away, unless it was sent, the subscription is live
    ///     again, or its data is already due for deletion. True when Hermes accepted it.
    /// </summary>
    public Task<bool> SendWarningAsync(long userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        SendAsync(
            userId,
            subscription => subscription.WarningEmailSentAt is null &&
                            IsWarningDue(subscription, now, options.WarningDays),
            email.SendWarningAsync,
            subscription => subscription.MarkWarningEmailSent(now),
            now,
            cancellationToken);

    /// <summary>Whether an ended subscription's warning is due: its deletion is at most the configured days away.</summary>
    public static bool IsWarningDue(Subscription subscription, DateTimeOffset now, int warningDays) =>
        subscription.DataDeletesAt is { } deletesAt && deletesAt.AddDays(-warningDays) <= now;

    private async Task<bool> SendAsync(
        long userId,
        Func<Subscription, bool> due,
        Func<string, string, DateTimeOffset, CancellationToken, Task<bool>> send,
        Action<Subscription> mark,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var subscription = await subscriptions.FindByUserAsync(userId, cancellationToken);
        if (subscription is not
            {
                Source: not null, State: SubscriptionState.Ended, DataDeletedAt: null, DataDeletesAt: { } deletesAt
            } || deletesAt <= now || !due(subscription))
        {
            return false;
        }

        var recipient = await profiles.FindRecipientAsync(userId, cancellationToken);
        if (string.IsNullOrWhiteSpace(recipient?.Email))
        {
            // No address is logged, ever: the profile has none to send to.
            logger.LogWarning("An ended subscription's profile has no email address, so its billing email is skipped");

            return false;
        }

        if (!await send(recipient.Email, recipient.DisplayName, deletesAt, cancellationToken))
        {
            return false;
        }

        mark(subscription);
        await subscriptions.SaveAsync(cancellationToken);

        return true;
    }
}

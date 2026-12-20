using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     The daily run of UC-91 (FR-BL-15 … FR-BL-18). Each step selects only what is due, from the stored state, so a
///     missed day is caught up by the next run and a run repeated the same day changes nothing; one subscription's
///     failure is logged and left for the next run, and the others go on. With payments off it does nothing.
/// </summary>
/// <remarks>
///     The candidates are read once per step and their dates compared here (they are text on SQLite); each is then
///     read afresh and checked again before it is changed, so a webhook that changed it meanwhile wins. Nothing of a
///     subscription or a person is logged: the steps log counts.
/// </remarks>
public sealed class BillingRun(
    BillingOptions options,
    ISubscriptionStore subscriptions,
    IBillingConnectionStore connections,
    SubscriptionEffects effects,
    IUserDataPurge purge,
    IBillingProvider provider,
    ILogger<BillingRun> logger)
{
    /// <summary>How long after its period's end a lapsing paid subscription waits for Moneta's event.</summary>
    public static readonly TimeSpan EventGrace = TimeSpan.FromDays(1);

    public async Task ExecuteAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!options.PaymentsEnabled)
        {
            return;
        }

        // 1. Grants past their end.
        var candidates = await subscriptions.ListRunCandidatesAsync(cancellationToken);
        await EachAsync(
            "end grants past their end",
            candidates.Where(item => IsGrantPastEnd(item, now)).Select(item => item.UserId),
            async (userId, ct) =>
            {
                var subscription = await subscriptions.FindByUserAsync(userId, ct);

                return subscription is not null && IsGrantPastEnd(subscription, now)
                    ? await EndAsync(subscription, now, ct)
                    : Outcome.Skipped;
            },
            cancellationToken);

        // 2. Paid subscriptions a day past their period (cancelling, past due, suspended, or an Active one whose
        //    renewal never moved the period end, as when Moneta's end event was lost): ended on Moneta's word.
        await EachAsync(
            "end lapsed paid subscriptions Moneta ended",
            candidates.Where(item => IsLapsedPaid(item, now)).Select(item => item.UserId),
            async (userId, ct) =>
            {
                var subscription = await subscriptions.FindByUserAsync(userId, ct);
                if (subscription is null || !IsLapsedPaid(subscription, now))
                {
                    return Outcome.Skipped;
                }

                // Moneta not answering leaves it for the next run (UC-91 AF-01); one it has not ended stays as it is.
                var state = await provider.GetSubscriptionStateAsync(subscription.ProviderSubscriptionId!, ct);

                return state.Outcome switch
                {
                    BillingOutcomes.Ok when state.Value == SubscriptionCancellationStates.Canceled =>
                        await EndAsync(subscription, now, ct, providerConfirmed: true),
                    BillingOutcomes.Ok => Outcome.Skipped,
                    _ => Outcome.Deferred
                };
            },
            cancellationToken);

        // 3. Connections a plan without Open Finance still holds (an effect that failed after a webhook).
        var beyondPlan = await connections.UsersBeyondPlanAsync(cancellationToken);
        await EachAsync(
            "remove connections beyond the plan",
            beyondPlan,
            async (userId, ct) =>
            {
                await effects.RemoveConnectionsAsync(userId, now, ct);

                return Outcome.Done;
            },
            cancellationToken);

        // 4–6. The emails and the deletions, from what the steps above left.
        candidates = await subscriptions.ListRunCandidatesAsync(cancellationToken);
        var ended = candidates.Where(item => IsEndedWithData(item)).ToArray();
        await EachAsync(
            "send end emails",
            ended.Where(item => item.EndEmailSentAt is null && item.DataDeletesAt > now).Select(item => item.UserId),
            async (userId, ct) => Done(await effects.SendEndEmailAsync(userId, now, ct)),
            cancellationToken);
        await EachAsync(
            "send deletion warnings",
            ended.Where(item => item.WarningEmailSentAt is null && item.DataDeletesAt > now &&
                                SubscriptionEffects.IsWarningDue(item, now, options.WarningDays))
                .Select(item => item.UserId),
            async (userId, ct) => Done(await effects.SendWarningAsync(userId, now, ct)),
            cancellationToken);
        await EachAsync(
            "delete the data of ended subscriptions",
            ended.Where(item => item.DataDeletesAt <= now).Select(item => item.UserId),
            async (userId, ct) => Done(await purge.PurgeEndedAsync(userId, now, ct)),
            cancellationToken);

        // 7. Pluggy deletions still owed, the ones queued above included.
        try
        {
            var pending = await connections.PendingDeletionsAsync(cancellationToken);
            var completed = await effects.DeleteItemsAsync(pending, now, cancellationToken);
            logger.LogInformation(
                "Billing run: deleted {Completed} of {Pending} pending Pluggy items",
                completed,
                pending.Count);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            subscriptions.DiscardChanges();
            logger.LogWarning("Billing run: retrying Pluggy deletions failed ({Failure})", exception.GetType().Name);
        }
    }

    private static bool IsGrantPastEnd(Subscription subscription, DateTimeOffset now) =>
        subscription is { Source: SubscriptionSource.Grant, CurrentPeriodEndsAt: { } endsAt } &&
        subscription.State != SubscriptionState.Ended &&
        endsAt <= now;

    /// <summary>
    ///     A live paid subscription a day past its period's end: a renewal always moves the end forward, so one that
    ///     did not may have ended at Moneta. One without a period end is asked only while cancelling, past due or
    ///     suspended.
    /// </summary>
    private static bool IsLapsedPaid(Subscription subscription, DateTimeOffset now) =>
        subscription is { Source: SubscriptionSource.Paid, ProviderSubscriptionId: not null } &&
        subscription.State != SubscriptionState.Ended &&
        (subscription.CurrentPeriodEndsAt is { } endsAt
            ? endsAt + EventGrace < now
            : subscription.CancelsAtPeriodEnd ||
              subscription.State is SubscriptionState.PastDue or SubscriptionState.Suspended);

    private static bool IsEndedWithData(Subscription subscription) =>
        subscription is { Source: not null, State: SubscriptionState.Ended, DataDeletedAt: null, DataDeletesAt: not null };

    /// <summary>Ends a subscription and revokes its connections; the email and Pluggy come in the later steps.</summary>
    private async Task<Outcome> EndAsync(
        Subscription subscription,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool providerConfirmed = false)
    {
        if (!subscription.End(now, options.RetentionDays, providerConfirmed).Ended)
        {
            return Outcome.Skipped;
        }

        await subscriptions.SaveAsync(cancellationToken);
        await effects.RemoveConnectionsAsync(subscription.UserId, now, cancellationToken);

        return Outcome.Done;
    }

    private static Outcome Done(bool done) => done ? Outcome.Done : Outcome.Skipped;

    /// <summary>
    ///     Runs <paramref name="act" /> for each user, counting what it did; a failure is logged by its type alone (a
    ///     message may quote data), its unsaved changes are discarded, and the next user goes on.
    /// </summary>
    private async Task EachAsync(
        string step,
        IEnumerable<long> userIds,
        Func<long, CancellationToken, Task<Outcome>> act,
        CancellationToken cancellationToken)
    {
        int done = 0, skipped = 0, failed = 0;
        foreach (var userId in userIds.Distinct().ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                switch (await act(userId, cancellationToken))
                {
                    case Outcome.Done:
                        done++;

                        break;
                    case Outcome.Deferred:
                        failed++;

                        break;
                    default:
                        skipped++;

                        break;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                                              !cancellationToken.IsCancellationRequested)
            {
                failed++;
                subscriptions.DiscardChanges();
                logger.LogWarning("Billing run could not {Step} for one profile ({Failure})", step,
                    exception.GetType().Name);
            }
        }

        if (done + skipped + failed > 0)
        {
            logger.Log(
                failed > 0 ? LogLevel.Warning : LogLevel.Information,
                "Billing run, {Step}: {Done} done, {Skipped} skipped, {Failed} left for the next run",
                step,
                done,
                skipped,
                failed);
        }
    }

    private enum Outcome
    {
        /// <summary>The step did its work for this profile.</summary>
        Done,

        /// <summary>Nothing was due after all, or it was refused for good (no address, not ended at Moneta).</summary>
        Skipped,

        /// <summary>Left for the next run: a service could not be reached.</summary>
        Deferred
    }
}

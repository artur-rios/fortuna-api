using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Query.Handlers;

/// <summary>Answers UC-85: the subscription's plan, state and dates, and the usage against its allowances.</summary>
public sealed class GetSubscriptionQueryHandler(
    BillingOptions billing,
    IRequestActorAccessor actors,
    IBillingProfiles profiles,
    ISubscriptionStore subscriptions) : IQueryHandlerAsync<GetSubscriptionQuery, SubscriptionQueryOutput>
{
    public async Task<DataOutput<SubscriptionQueryOutput?>> HandleAsync(
        GetSubscriptionQuery query,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<SubscriptionQueryOutput?>.New;
        if (!billing.PaymentsEnabled)
        {
            return output.WithError(BillingMessages.PaymentsDisabled);
        }

        var (profile, refusal) = await BillingCaller.ResolveAsync(actors, profiles, cancellationToken);
        if (profile is null)
        {
            return output.WithError(refusal!);
        }

        var subscription = await subscriptions.FindByUserAsync(profile.UserId, cancellationToken);
        var usage = await subscriptions.UsageAsync(profile.UserId, cancellationToken);
        var answer = new SubscriptionQueryOutput
        {
            AttachmentBytes = usage.AttachmentBytes,
            Connections = usage.Connections,
            HoldsData = usage.HoldsData
        };

        if (subscription?.Source is { } source)
        {
            answer.Source = source;
            answer.Plan = subscription.Plan;
            answer.Period = subscription.Period;
            answer.State = subscription.State;
            answer.AdmitsServer = subscription.AdmitsServer;
            answer.CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt;
            answer.CancelsAtPeriodEnd = subscription.CancelsAtPeriodEnd;
            answer.DataDeletesAt = subscription.DataDeletesAt;
            answer.AttachmentBytesAllowed = PlanCatalog.AttachmentBytes(subscription.Plan);
            answer.ConnectionsAllowed = PlanCatalog.Connections(subscription.Plan);
            if (subscription.ScheduledPlan is not null || subscription.ScheduledPeriod is not null)
            {
                answer.ScheduledChange = new ScheduledSubscriptionChange
                {
                    Plan = subscription.ScheduledPlan,
                    Period = subscription.ScheduledPeriod,
                    At = subscription.ScheduledAt
                };
            }
        }

        return output.WithData(answer).WithMessage(BillingMessages.SubscriptionRetrieved);
    }
}

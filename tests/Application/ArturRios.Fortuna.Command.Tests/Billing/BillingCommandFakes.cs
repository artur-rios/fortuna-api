using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Tests.Billing;

/// <summary>A provider that reads one event and answers Moneta's word on a subscription as the test sets it.</summary>
internal sealed class StubBillingProvider : IBillingProvider
{
    public WebhookReading Reading { get; set; } = WebhookReading.Invalid.Instance;

    /// <summary>What Moneta answers per subscription id; Unavailable for one not listed.</summary>
    public Dictionary<string, BillingResult<SubscriptionCancellationStates>> States { get; } = [];

    public List<string> StateReads { get; } = [];

    public string Name => "moneta";

    public WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now) =>
        Reading;

    public Task<BillingResult<SubscriptionCancellationStates>> GetSubscriptionStateAsync(
        string subscriptionId, CancellationToken ct)
    {
        StateReads.Add(subscriptionId);

        return Task.FromResult(States.TryGetValue(subscriptionId, out var state)
            ? state
            : BillingResult<SubscriptionCancellationStates>.Unavailable());
    }

    public Task<BillingResult<IReadOnlyList<Price>>> GetPricesAsync(CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<BillingResult<CheckoutSession>> CreateCheckoutAsync(
        CheckoutRequest request, string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();

    public Task<BillingResult<CheckoutStatus>> GetCheckoutStateAsync(string checkoutId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<BillingResult<CheckoutCancellation>> CancelCheckoutAsync(
        string checkoutId, string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();

    public Task<BillingResult<bool>> ChangePlanAsync(
        string subscriptionId, string planCode, BillingCycles cycle, string idempotencyKey, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<BillingResult<bool>> ChangeQuantityAsync(
        string subscriptionId, int quantity, string idempotencyKey, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<BillingResult<bool>> CancelSubscriptionAsync(
        string subscriptionId, SubscriptionCancellationTimings timing, string idempotencyKey, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<BillingResult<Uri>> CreatePortalSessionAsync(
        string customerId, string? subscriptionId, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>A ledger over one profile's subscription: every event is new and is handed to it.</summary>
internal sealed class StubLedger(Subscription subscription) : IBillingEventLedger
{
    public async Task<LedgerOutcome> RecordAsync(
        string provider,
        BillingProviderEvent providerEvent,
        Func<Subscription, Task<SubscriptionChange>> apply,
        CancellationToken cancellationToken)
    {
        var change = await apply(subscription);

        return change.Changed ? LedgerOutcome.Applied : LedgerOutcome.NotApplied;
    }
}

internal sealed class RecordingEffects : ISubscriptionEffects
{
    public List<(long UserId, SubscriptionChange Change)> Changes { get; } = [];

    public Task AfterChangeAsync(long userId, SubscriptionChange change, CancellationToken cancellationToken)
    {
        Changes.Add((userId, change));

        return Task.CompletedTask;
    }

    public Task DeleteQueuedItemsAsync(
        IReadOnlyCollection<string> externalReferences,
        CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>Keeps what was logged, by level, as the formatted line.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Text)> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Lines.Add((logLevel, formatter(state, exception)));
}

/// <summary>Each user's subscription, as the test wrote it.</summary>
internal sealed class StubSubscriptionStore : ISubscriptionStore
{
    public Dictionary<long, Subscription> Items { get; } = [];

    public Task<Subscription?> FindByUserAsync(long userId, CancellationToken cancellationToken) =>
        Task.FromResult(Items.GetValueOrDefault(userId));

    public Task<Subscription> GetOrCreateAsync(long userId, CancellationToken cancellationToken) =>
        Task.FromResult(Items.TryGetValue(userId, out var found) ? found : Subscription.ForUser(userId));

    public Task<BillingUsage> UsageAsync(long userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<Subscription>> ListRunCandidatesAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task SaveAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void DiscardChanges()
    {
    }

    /// <summary>A paid subscription in <paramref name="state" /> on <paramref name="plan" />.</summary>
    public Subscription Paid(long userId, Plan plan, SubscriptionState state)
    {
        var subscription = Subscription.ForUser(userId);
        var at = DateTimeOffset.Parse("2026-09-01T00:00:00Z");
        subscription.Apply(
            new SubscriptionSnapshot($"sub_{userId}", $"cus_{userId}", state, plan, BillingPeriod.Monthly,
                at.AddDays(30), false, null, null, null),
            at,
            at,
            30);
        Items[userId] = subscription;

        return subscription;
    }
}

/// <summary>Billing profiles by Heimdall subject.</summary>
internal sealed class StubBillingProfiles : IBillingProfiles
{
    public Dictionary<Guid, BillingProfile> BySubject { get; } = [];

    public Task<BillingRecipient?> FindRecipientAsync(long userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<BillingProfile?> FindByExternalSubjectAsync(Guid externalSubject, CancellationToken cancellationToken) =>
        Task.FromResult(BySubject.GetValueOrDefault(externalSubject));
}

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

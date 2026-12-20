using System.Collections.Concurrent;
using ArturRios.Billing;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>
///     An <see cref="IBillingProvider" /> for tests that never reaches a provider: it records what it was asked and
///     answers what the test set, <c>Ok</c> by default.
/// </summary>
public sealed class FakeBillingProvider : IBillingProvider
{
    private readonly List<CheckoutRequest> _checkouts = [];
    private readonly List<(string SubscriptionId, string PlanCode, BillingCycles Cycle)> _planChanges = [];
    private readonly List<(string CustomerId, string? SubscriptionId)> _portalSessions = [];
    private readonly ConcurrentQueue<string> _idempotencyKeys = new();
    private readonly ConcurrentQueue<string> _canceledSubscriptions = new();
    private readonly ConcurrentQueue<string> _subscriptionStateReads = new();
    private readonly List<(IReadOnlyDictionary<string, string> Headers, string Body)> _webhooks = [];

    public string Name { get; set; } = "fake";

    public BillingResult<CheckoutSession> CheckoutResult { get; set; } =
        BillingResult<CheckoutSession>.Ok(
            CheckoutSession.Hosted("txn_test", new Uri("https://checkout.test/checkout?_ptxn=txn_test")));

    /// <summary>What <see cref="GetCheckoutStateAsync" /> answers; <c>Expired</c> by default.</summary>
    public BillingResult<CheckoutStatus> CheckoutStateResult { get; set; } = CheckoutState(CheckoutStates.Expired);

    /// <summary>What <see cref="CancelCheckoutAsync" /> answers; <c>Canceled</c> by default.</summary>
    public BillingResult<CheckoutCancellation> CancelCheckoutResult { get; set; } =
        CheckoutCancelled(CheckoutCancellationStates.Canceled);

    /// <summary>Every idempotency key the provider was given, in order.</summary>
    public IReadOnlyCollection<string> IdempotencyKeys => _idempotencyKeys;

    /// <summary>A successful read of a checkout in <paramref name="state" />.</summary>
    public static BillingResult<CheckoutStatus> CheckoutState(CheckoutStates state) =>
        BillingResult<CheckoutStatus>.Ok(new CheckoutStatus(state, state.ToString().ToLowerInvariant()));

    /// <summary>A successful answer to a checkout's cancel, in <paramref name="state" />.</summary>
    public static BillingResult<CheckoutCancellation> CheckoutCancelled(CheckoutCancellationStates state) =>
        BillingResult<CheckoutCancellation>.Ok(state == CheckoutCancellationStates.NotCancelable
            ? new CheckoutCancellation(state, DateTimeOffset.UtcNow.AddHours(1))
            : new CheckoutCancellation(state));

    public List<string> CheckoutStateReads { get; } = [];

    public List<string> CanceledCheckouts { get; } = [];

    /// <summary>Runs while a checkout is being created, before it is answered.</summary>
    public Func<Task>? WhileCreatingCheckout { get; set; }

    /// <summary>Runs while a checkout's state is being read.</summary>
    public Func<Task>? WhileReadingCheckoutState { get; set; }

    public BillingResult<bool> ChangePlanResult { get; set; } = BillingResult<bool>.Ok(true);

    public BillingResult<bool> CancelSubscriptionResult { get; set; } = BillingResult<bool>.Ok(true);

    /// <summary>Every subscription asked to be canceled, in order.</summary>
    public IReadOnlyCollection<string> CanceledSubscriptions => _canceledSubscriptions;

    /// <summary>What <see cref="GetSubscriptionStateAsync" /> answers; <c>NotCanceled</c> by default.</summary>
    public BillingResult<SubscriptionCancellationStates> SubscriptionStateResult { get; set; } =
        BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.NotCanceled);

    public IReadOnlyCollection<string> SubscriptionStateReads => _subscriptionStateReads;

    /// <summary>Runs while a subscription is being canceled, before it is answered.</summary>
    public Func<Task>? WhileCancellingSubscription { get; set; }

    public BillingResult<Uri> PortalResult { get; set; } = BillingResult<Uri>.Ok(new Uri("https://portal.test/session"));

    public BillingResult<IReadOnlyList<Price>> PricesResult { get; set; } =
        BillingResult<IReadOnlyList<Price>>.Ok([]);

    /// <summary>What <see cref="ReadWebhook" /> answers; <c>Invalid</c> until the test sets it.</summary>
    public WebhookReading WebhookResult { get; set; } = WebhookReading.Invalid.Instance;

    public int PriceReads { get; private set; }

    public IReadOnlyList<CheckoutRequest> Checkouts => _checkouts;

    public IReadOnlyList<(string SubscriptionId, string PlanCode, BillingCycles Cycle)> PlanChanges => _planChanges;

    public IReadOnlyList<(string CustomerId, string? SubscriptionId)> PortalSessions => _portalSessions;

    public IReadOnlyList<(IReadOnlyDictionary<string, string> Headers, string Body)> Webhooks => _webhooks;

    public async Task<BillingResult<CheckoutSession>> CreateCheckoutAsync(
        CheckoutRequest request, string idempotencyKey, CancellationToken ct)
    {
        _idempotencyKeys.Enqueue(idempotencyKey);
        _checkouts.Add(request);

        if (WhileCreatingCheckout is not null)
        {
            await WhileCreatingCheckout();
        }

        return CheckoutResult;
    }

    public async Task<BillingResult<CheckoutStatus>> GetCheckoutStateAsync(string checkoutId, CancellationToken ct)
    {
        CheckoutStateReads.Add(checkoutId);

        if (WhileReadingCheckoutState is not null)
        {
            await WhileReadingCheckoutState();
        }

        return CheckoutStateResult;
    }

    public Task<BillingResult<CheckoutCancellation>> CancelCheckoutAsync(
        string checkoutId, string idempotencyKey, CancellationToken ct)
    {
        _idempotencyKeys.Enqueue(idempotencyKey);
        CanceledCheckouts.Add(checkoutId);

        return Task.FromResult(CancelCheckoutResult);
    }

    public Task<BillingResult<bool>> ChangePlanAsync(
        string subscriptionId, string planCode, BillingCycles cycle, string idempotencyKey, CancellationToken ct)
    {
        _idempotencyKeys.Enqueue(idempotencyKey);
        _planChanges.Add((subscriptionId, planCode, cycle));

        return Task.FromResult(ChangePlanResult);
    }

    public Task<BillingResult<bool>> ChangeQuantityAsync(
        string subscriptionId, int quantity, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult(BillingResult<bool>.Rejected(BillingErrorCodes.QuantityNotSupported));

    public async Task<BillingResult<bool>> CancelSubscriptionAsync(
        string subscriptionId, SubscriptionCancellationTimings timing, string idempotencyKey, CancellationToken ct)
    {
        _idempotencyKeys.Enqueue(idempotencyKey);
        _canceledSubscriptions.Enqueue(subscriptionId);

        if (WhileCancellingSubscription is not null)
        {
            await WhileCancellingSubscription();
        }

        return CancelSubscriptionResult;
    }

    public Task<BillingResult<SubscriptionCancellationStates>> GetSubscriptionStateAsync(
        string subscriptionId, CancellationToken ct)
    {
        _subscriptionStateReads.Enqueue(subscriptionId);

        return Task.FromResult(SubscriptionStateResult);
    }

    public Task<BillingResult<Uri>> CreatePortalSessionAsync(
        string customerId, string? subscriptionId, CancellationToken ct)
    {
        _portalSessions.Add((customerId, subscriptionId));

        return Task.FromResult(PortalResult);
    }

    public Task<BillingResult<IReadOnlyList<Price>>> GetPricesAsync(CancellationToken ct)
    {
        PriceReads++;

        return Task.FromResult(PricesResult);
    }

    public WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now)
    {
        _webhooks.Add((headers, body));

        return WebhookResult;
    }
}

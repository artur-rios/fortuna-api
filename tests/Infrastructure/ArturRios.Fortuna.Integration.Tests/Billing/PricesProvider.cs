using ArturRios.Billing;

namespace ArturRios.Fortuna.Integration.Tests.Billing;

/// <summary>An <see cref="IBillingProvider" /> that answers only the price read, and counts it.</summary>
internal sealed class PricesProvider : IBillingProvider
{
    public string Name => "prices";

    public int Reads { get; private set; }

    public BillingResult<IReadOnlyList<Price>> Result { get; set; } = BillingResult<IReadOnlyList<Price>>.Ok(
        [new Price("sync", BillingCycles.Monthly, [new PriceAmount(1990, "BRL")])]);

    public Task<BillingResult<IReadOnlyList<Price>>> GetPricesAsync(CancellationToken ct)
    {
        Reads++;

        return Task.FromResult(Result);
    }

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

    public Task<BillingResult<SubscriptionCancellationStates>> GetSubscriptionStateAsync(
        string subscriptionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<BillingResult<Uri>> CreatePortalSessionAsync(
        string customerId, string? subscriptionId, CancellationToken ct) => throw new NotSupportedException();

    public WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now) =>
        throw new NotSupportedException();
}

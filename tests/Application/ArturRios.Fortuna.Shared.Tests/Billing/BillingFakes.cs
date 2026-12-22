using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Shared.Tests.Billing;

/// <summary>In-memory stand-ins for what the daily run and the effects of a change use.</summary>
internal sealed class BillingWorld
{
    public static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T03:00:00Z");

    public BillingWorld(bool paymentsEnabled = true)
    {
        Options = new BillingOptions(paymentsEnabled, 30, 7, new Uri("https://hermes.test/"), "key");
        Subscriptions = new FakeSubscriptionStore();
        Connections = new FakeConnectionStore(Subscriptions);
        Purge = new FakeUserDataPurge(Subscriptions);
    }

    public BillingOptions Options { get; }
    public FakeSubscriptionStore Subscriptions { get; }
    public FakeConnectionStore Connections { get; }
    public FakeUserDataPurge Purge { get; }
    public FakeProfiles Profiles { get; } = new();
    public FakePluggy Pluggy { get; } = new();
    public FakeEmailSender Email { get; } = new();
    public FakeProvider Provider { get; } = new();
    public FakeClock Clock { get; } = new(Now);
    public RecordingLogger Logger { get; } = new();

    public SubscriptionEffects Effects() => new(
        Options, Subscriptions, Connections, Profiles, Pluggy, Email, Clock, Logger.For<SubscriptionEffects>());

    public BillingRun Run() => new(
        Options, Subscriptions, Connections, Effects(), Purge, Provider, Logger.For<BillingRun>());

    /// <summary>A profile with an email address, and its subscription granted on <paramref name="plan" />.</summary>
    public Subscription Grant(long userId, Plan plan, DateTimeOffset? until = null)
    {
        Profiles.Add(userId);
        var subscription = Subscription.ForUser(userId);
        subscription.Grant(plan, until, Now.AddDays(-60));
        Subscriptions.Items[userId] = subscription;

        return subscription;
    }

    /// <summary>A profile with an email address, and a paid subscription as Moneta last reported it.</summary>
    public Subscription Paid(
        long userId,
        Plan plan,
        SubscriptionState state,
        DateTimeOffset? periodEndsAt,
        bool cancels = false)
    {
        Profiles.Add(userId);
        var subscription = Subscription.ForUser(userId);
        subscription.Apply(
            new SubscriptionSnapshot($"sub_{userId}", $"cus_{userId}", state, plan, BillingPeriod.Monthly,
                periodEndsAt, cancels, null, null, null),
            Now.AddDays(-40),
            Now.AddDays(-40),
            Options.RetentionDays);
        Subscriptions.Items[userId] = subscription;

        return subscription;
    }

    /// <summary>A granted subscription ended at <paramref name="endedAt" />.</summary>
    public Subscription Ended(long userId, DateTimeOffset endedAt, Plan plan = Plan.Sync)
    {
        var subscription = Grant(userId, plan);
        subscription.End(endedAt, Options.RetentionDays);

        return subscription;
    }
}

internal sealed class FakeSubscriptionStore : ISubscriptionStore
{
    public Dictionary<long, Subscription> Items { get; } = [];
    public int Saves { get; private set; }
    public int Discards { get; private set; }

    public Task<Subscription?> FindByUserAsync(long userId, CancellationToken cancellationToken) =>
        Task.FromResult(Items.GetValueOrDefault(userId));

    public Task<Subscription> GetOrCreateAsync(long userId, CancellationToken cancellationToken) =>
        Task.FromResult(Items.TryGetValue(userId, out var found) ? found : Subscription.ForUser(userId));

    public Task<BillingUsage> UsageAsync(long userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<Subscription>> ListRunCandidatesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Subscription>>([.. Items.Values]);

    public Task SaveAsync(CancellationToken cancellationToken)
    {
        Saves++;

        return Task.CompletedTask;
    }

    public void DiscardChanges() => Discards++;
}

internal sealed class FakeConnectionStore(FakeSubscriptionStore subscriptions) : IBillingConnectionStore
{
    /// <summary>Each user's live connections, by Pluggy item.</summary>
    public Dictionary<long, List<string>> Live { get; } = [];

    public List<string> Revoked { get; } = [];
    public List<PluggyItemDeletion> Deletions { get; } = [];

    public void Connect(long userId, params string[] items)
    {
        if (!Live.TryGetValue(userId, out var list))
        {
            Live[userId] = list = [];
        }

        list.AddRange(items);
    }

    public Task<IReadOnlyList<PluggyItemDeletion>> RevokeAllAsync(
        long userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var items = Live.Remove(userId, out var list) ? list : [];
        Revoked.AddRange(items);
        List<PluggyItemDeletion> queued = [.. items.Select(item => new PluggyItemDeletion(item, now))];
        Deletions.AddRange(queued);

        return Task.FromResult<IReadOnlyList<PluggyItemDeletion>>(queued);
    }

    public Task<IReadOnlyList<long>> UsersBeyondPlanAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<long>>([
            .. Live.Where(pair => pair.Value.Count > 0 &&
                                  subscriptions.Items.TryGetValue(pair.Key, out var subscription) &&
                                  subscription.Source is not null &&
                                  (subscription.State == SubscriptionState.Ended || subscription.Plan == Plan.Sync))
                .Select(pair => pair.Key)
        ]);

    public Task<IReadOnlyList<PluggyItemDeletion>> PendingDeletionsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PluggyItemDeletion>>([.. Deletions.Where(item => item.CompletedAt is null)]);

    public Task SaveAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class FakeUserDataPurge(FakeSubscriptionStore subscriptions) : IUserDataPurge
{
    public List<long> Purged { get; } = [];
    public HashSet<long> Failing { get; } = [];

    public Task PurgeAsync(long userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Purged.Add(userId);

        return Task.CompletedTask;
    }

    public Task<bool> PurgeEndedAsync(long userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (Failing.Contains(userId))
        {
            throw new InvalidOperationException("The database failed.");
        }

        if (!subscriptions.Items.TryGetValue(userId, out var subscription) ||
            subscription is not { State: SubscriptionState.Ended, DataDeletedAt: null, DataDeletesAt: { } at } ||
            at > now)
        {
            return Task.FromResult(false);
        }

        subscription.MarkDataDeleted(now);
        Purged.Add(userId);

        return Task.FromResult(true);
    }
}

internal sealed class FakeProfiles : IBillingProfiles
{
    public Dictionary<long, BillingRecipient> Recipients { get; } = [];

    public void Add(long userId) =>
        Recipients[userId] = new BillingRecipient($"user{userId}@example.test", $"User {userId}");

    public void WithoutEmail(long userId) => Recipients[userId] = new BillingRecipient(null, $"User {userId}");

    public Task<BillingRecipient?> FindRecipientAsync(long userId, CancellationToken cancellationToken) =>
        Task.FromResult(Recipients.GetValueOrDefault(userId));

    public Task<BillingProfile?> FindByExternalSubjectAsync(Guid externalSubject, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

internal sealed class FakePluggy : IPluggyItemGateway
{
    public bool Available { get; set; } = true;
    public List<string> Calls { get; } = [];

    public Task<bool> DeleteAsync(string itemId, CancellationToken cancellationToken)
    {
        Calls.Add(itemId);

        return Task.FromResult(Available);
    }
}

internal sealed class FakeEmailSender : IBillingEmailSender
{
    public bool Available { get; set; } = true;
    public List<(string Kind, string To, DateTimeOffset DeletesAt)> Sent { get; } = [];
    public int Attempts { get; private set; }

    public Task<bool> SendEndedAsync(string to, string displayName, DateTimeOffset deletesAt, CancellationToken ct) =>
        Send("ended", to, deletesAt);

    public Task<bool> SendWarningAsync(string to, string displayName, DateTimeOffset deletesAt, CancellationToken ct) =>
        Send("warning", to, deletesAt);

    private Task<bool> Send(string kind, string to, DateTimeOffset deletesAt)
    {
        Attempts++;
        if (Available)
        {
            Sent.Add((kind, to, deletesAt));
        }

        return Task.FromResult(Available);
    }
}

internal sealed class FakeProvider : IBillingProvider
{
    /// <summary>What Moneta answers per subscription id; Unavailable for one not listed.</summary>
    public Dictionary<string, BillingResult<SubscriptionCancellationStates>> States { get; } = [];

    public List<string> Reads { get; } = [];

    public string Name => "fake";

    public Task<BillingResult<SubscriptionCancellationStates>> GetSubscriptionStateAsync(
        string subscriptionId, CancellationToken ct)
    {
        Reads.Add(subscriptionId);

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

    public WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now) =>
        throw new NotSupportedException();
}

internal sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class RecordingLogger
{
    public List<(LogLevel Level, string Text)> Lines { get; } = [];

    public ILogger<T> For<T>() => new Logger<T>(this);

    private sealed class Logger<T>(RecordingLogger owner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            owner.Lines.Add((logLevel, formatter(state, exception) + exception));
    }
}

using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Shared.Tests.Billing;

public sealed class SubscriptionEffectsTests
{
    private static readonly DateTimeOffset Now = BillingWorld.Now;

    [UnitFact]
    public async Task GivenLostOpenFinance_WhenEffectsRun_ThenConnectionsRevokedAndItemsDeletedAtOnceWithoutEmail()
    {
        var world = new BillingWorld();
        var subscription = world.Grant(1, Plan.SyncOpenFinance);
        world.Connections.Connect(1, "item-a", "item-b");
        var change = subscription.Grant(Plan.Sync, null, Now);

        await world.Effects().AfterChangeAsync(1, change, CancellationToken.None);

        Assert.True(change.LostOpenFinance);
        Assert.Equal(["item-a", "item-b"], world.Connections.Revoked);
        Assert.Equal(["item-a", "item-b"], world.Pluggy.Calls);
        Assert.All(world.Connections.Deletions, deletion => Assert.Equal(Now, deletion.CompletedAt));
        Assert.Empty(world.Email.Sent);
    }

    [UnitFact]
    public async Task GivenEnded_WhenEffectsRun_ThenConnectionsRemovedAndEndEmailSentWithDeletionDate()
    {
        var world = new BillingWorld();
        var subscription = world.Grant(1, Plan.SyncOpenFinance);
        world.Connections.Connect(1, "item-a");
        var change = subscription.End(Now, world.Options.RetentionDays);

        await world.Effects().AfterChangeAsync(1, change, CancellationToken.None);

        Assert.Equal(["item-a"], world.Connections.Revoked);
        Assert.Equal(("ended", "user1@example.test", Now.AddDays(30)), Assert.Single(world.Email.Sent));
        Assert.Equal(Now, subscription.EndEmailSentAt);
        Assert.True(world.Subscriptions.Saves > 0);
    }

    [UnitFact]
    public async Task GivenEndedTwice_WhenEffectsRun_ThenOneEmailOneDeletionDate()
    {
        var world = new BillingWorld();
        var subscription = world.Grant(1, Plan.Sync);
        var effects = world.Effects();

        var first = subscription.End(Now, world.Options.RetentionDays);
        await effects.AfterChangeAsync(1, first, CancellationToken.None);
        world.Clock.Now = Now.AddDays(1);
        var second = subscription.End(Now.AddDays(1), world.Options.RetentionDays);
        await effects.AfterChangeAsync(1, second, CancellationToken.None);
        // A redelivered effect of the first end, should it ever run again.
        await effects.AfterChangeAsync(1, first, CancellationToken.None);

        Assert.Equal(SubscriptionChange.None, second);
        Assert.Equal(Now.AddDays(30), subscription.DataDeletesAt);
        Assert.Single(world.Email.Sent);
    }

    [UnitFact]
    public async Task GivenResumedAndEndedAgain_WhenEffectsRun_ThenMailedAgainWithTheNewDate()
    {
        var world = new BillingWorld();
        var subscription = world.Grant(1, Plan.Sync);
        var effects = world.Effects();
        await effects.AfterChangeAsync(1, subscription.End(Now, 30), CancellationToken.None);

        subscription.Grant(Plan.Sync, null, Now.AddDays(2));
        world.Clock.Now = Now.AddDays(5);
        await effects.AfterChangeAsync(1, subscription.End(Now.AddDays(5), 30), CancellationToken.None);

        Assert.Equal([Now.AddDays(30), Now.AddDays(35)], world.Email.Sent.Select(sent => sent.DeletesAt));
    }

    [UnitFact]
    public async Task GivenPluggyRefuses_WhenEffectsRun_ThenConnectionRevokedAndDeletionLeftPending()
    {
        var world = new BillingWorld();
        var subscription = world.Grant(1, Plan.SyncOpenFinance);
        world.Connections.Connect(1, "item-a");
        world.Pluggy.Available = false;

        await world.Effects().AfterChangeAsync(1, subscription.End(Now, 30), CancellationToken.None);

        Assert.Equal(["item-a"], world.Connections.Revoked);
        var deletion = Assert.Single(world.Connections.Deletions);
        Assert.Null(deletion.CompletedAt);
        Assert.Equal(1, deletion.Attempts);
        Assert.Single(world.Email.Sent);
    }

    [UnitFact]
    public async Task GivenHermesDown_WhenEffectsRun_ThenEmailNotMarkedSent()
    {
        var world = new BillingWorld();
        var subscription = world.Grant(1, Plan.Sync);
        world.Email.Available = false;

        await world.Effects().AfterChangeAsync(1, subscription.End(Now, 30), CancellationToken.None);

        Assert.Equal(1, world.Email.Attempts);
        Assert.Null(subscription.EndEmailSentAt);
    }

    [UnitFact]
    public async Task GivenProfileWithoutEmail_WhenEnded_ThenEmailSkippedAndWarnedWithoutAddress()
    {
        var world = new BillingWorld();
        var subscription = world.Grant(1, Plan.Sync);
        world.Profiles.WithoutEmail(1);

        await world.Effects().AfterChangeAsync(1, subscription.End(Now, 30), CancellationToken.None);

        Assert.Equal(0, world.Email.Attempts);
        Assert.Null(subscription.EndEmailSentAt);
        Assert.Contains(world.Logger.Lines, line => line.Level == LogLevel.Warning);
        Assert.DoesNotContain(world.Logger.Lines, line => line.Text.Contains('@'));
    }

    [UnitFact]
    public async Task GivenChangeKeepingOpenFinance_WhenEffectsRun_ThenNothingRemovedOrSent()
    {
        var world = new BillingWorld();
        var subscription = world.Grant(1, Plan.Sync);
        world.Connections.Connect(1, "item-a");
        var change = subscription.Grant(Plan.SyncOpenFinance, null, Now);

        await world.Effects().AfterChangeAsync(1, change, CancellationToken.None);

        Assert.Empty(world.Connections.Revoked);
        Assert.Empty(world.Pluggy.Calls);
        Assert.Empty(world.Email.Sent);
    }
}

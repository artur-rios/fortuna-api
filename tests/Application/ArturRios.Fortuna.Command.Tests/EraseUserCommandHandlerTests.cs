using ArturRios.Fortuna.Command.Handlers;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Input.Validation;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Command.Tests.Billing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Pagination;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Tests;

public sealed class EraseUserCommandHandlerTests
{
    private static readonly Guid UserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid ExternalSubject = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-09T22:00:00Z");

    [UnitFact]
    public async Task GivenConfirmedOwner_WhenErasingSelf_ThenEveryCategoryCountIsReturned()
    {
        var store = new StubErasureStore(new UserErasureResult(
            Guid.NewGuid(),
            new Dictionary<string, int> { ["financialRecords"] = 7, ["profiles"] = 1 },
            2));
        var handler = Handler(
            new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
            Profile(),
            store);

        var result = await handler.HandleAsync(new EraseUserCommand
        {
            Confirmation = "ERASE",
            IsSelfService = true
        });

        Assert.True(result.Success);
        Assert.Equal(7, result.Data!.Erased["financialRecords"]);
        Assert.Equal(1, result.Data.Erased["profiles"]);
        Assert.Equal(2, result.Data.RevokedConnections);
        Assert.True(result.Data.Irreversible);
        Assert.Equal(UserId, store.ErasedUserId);
        Assert.Contains(UserErasureMessages.ErasedSuccessfully, result.Messages);
    }

    [UnitFact]
    public async Task GivenErasedHeimdallUser_WhenErased_ThenProvisionedProfileIsForgotten()
    {
        var provisioned = new StubProvisionedProfiles();
        var handler = Handler(
            new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
            Profile(),
            new StubErasureStore(Result()),
            provisioned);

        var result = await handler.HandleAsync(ConfirmedSelf());

        Assert.True(result.Success);
        Assert.Equal([ExternalSubject], provisioned.Forgotten);
    }

    [UnitFact]
    public async Task GivenErasureFindsNothing_WhenErased_ThenNothingIsForgotten()
    {
        var provisioned = new StubProvisionedProfiles();
        var handler = Handler(
            new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
            Profile(),
            new StubErasureStore(null),
            provisioned);

        var result = await handler.HandleAsync(ConfirmedSelf());

        Assert.False(result.Success);
        Assert.Empty(provisioned.Forgotten);
    }

    [UnitFact]
    public async Task GivenLocalOwner_WhenErasingSelf_ThenPublicProfileIdentityIsUsed()
    {
        var profiles = new StubProfiles(Profile());
        var handler = Handler(
            new RequestActor(UserId, (int)HeimdallRoles.User, null, []) { IsLocal = true },
            profiles,
            new StubErasureStore(Result()));

        var result = await handler.HandleAsync(ConfirmedSelf());

        Assert.True(result.Success);
        Assert.True(profiles.PublicIdLookupUsed);
    }

    [UnitFact]
    public async Task GivenInstanceAdministrator_WhenErasingTarget_ThenOnlyTargetPublicIdIsResolved()
    {
        var profiles = new StubProfiles(Profile());
        var handler = Handler(
            new RequestActor(Guid.NewGuid(), (int)HeimdallRoles.SystemAdmin, null, []),
            profiles,
            new StubErasureStore(Result()));

        var result = await handler.HandleAsync(new EraseUserCommand
        {
            Confirmation = "ERASE",
            UserId = UserId
        });

        Assert.True(result.Success);
        Assert.True(profiles.PublicIdLookupUsed);
        Assert.False(profiles.ExternalSubjectLookupUsed);
    }

    [UnitFact]
    public async Task GivenMissingOrMismatchedConfirmation_WhenErasing_ThenNothingIsErased()
    {
        var store = new StubErasureStore(Result());
        var handler = Handler(
            new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
            Profile(),
            store);

        var missing = await handler.HandleAsync(new EraseUserCommand { IsSelfService = true });
        var mismatched = await handler.HandleAsync(new EraseUserCommand
        {
            Confirmation = "erase",
            IsSelfService = true
        });

        Assert.All(new[] { missing, mismatched }, result =>
        {
            Assert.False(result.Success);
            Assert.Contains(UserErasureMessages.ConfirmationInvalid, result.Errors);
        });
        Assert.Null(store.ErasedUserId);
    }

    [UnitFact]
    public async Task GivenNonAdministratorTargetingAnotherUser_WhenErasing_ThenNotFoundStoresNothing()
    {
        var store = new StubErasureStore(Result());
        var handler = Handler(
            new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
            Profile(),
            store);

        var result = await handler.HandleAsync(new EraseUserCommand
        {
            Confirmation = "ERASE",
            UserId = UserId
        });

        Assert.False(result.Success);
        Assert.Contains(UserErasureMessages.UserNotFound, result.Errors);
        Assert.Null(store.ErasedUserId);
    }

    [UnitFact]
    public async Task GivenMissingOrAlreadyErasedUser_WhenErasing_ThenNotFoundIsReturned()
    {
        var missingProfile = await Handler(
            new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
            (UserProfileSnapshot?)null,
            new StubErasureStore(Result())).HandleAsync(ConfirmedSelf());
        var disappeared = await Handler(
            new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
            Profile(),
            new StubErasureStore(null)).HandleAsync(ConfirmedSelf());

        Assert.All(new[] { missingProfile, disappeared }, result =>
        {
            Assert.False(result.Success);
            Assert.Contains(UserErasureMessages.UserNotFound, result.Errors);
        });
    }

    [UnitFact]
    public async Task GivenPaymentsOffAndLivePaidSubscription_WhenErased_ThenWarningNamesItForTheOwner()
    {
        var users = new StubBillingUsers();
        users.Profiles[UserId] = new BillingProfile(9, UserId, null);
        var subscriptions = new StubSubscriptionStore();
        subscriptions.Paid(9, Plan.Sync, SubscriptionState.Active);
        var logger = new RecordingLogger<EraseUserCommandHandler>();

        var result = await Handler(
                new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
                new StubProfiles(Profile()),
                new StubErasureStore(Result()),
                billingUsers: users,
                subscriptions: subscriptions,
                logger: logger)
            .HandleAsync(ConfirmedSelf());

        Assert.True(result.Success);
        var warning = Assert.Single(logger.Lines, line => line.Level == LogLevel.Warning);
        Assert.Contains("sub_9", warning.Text);
    }

    [UnitFact]
    public async Task GivenPaymentsOffAndGrantOrEnded_WhenErased_ThenNoWarning()
    {
        var users = new StubBillingUsers();
        users.Profiles[UserId] = new BillingProfile(9, UserId, null);
        var subscriptions = new StubSubscriptionStore();
        subscriptions.Paid(9, Plan.Sync, SubscriptionState.Active).End(Now, 30);
        var logger = new RecordingLogger<EraseUserCommandHandler>();

        var result = await Handler(
                new RequestActor(ExternalSubject, (int)HeimdallRoles.User, null, []),
                new StubProfiles(Profile()),
                new StubErasureStore(Result()),
                billingUsers: users,
                subscriptions: subscriptions,
                logger: logger)
            .HandleAsync(ConfirmedSelf());

        Assert.True(result.Success);
        Assert.DoesNotContain(logger.Lines, line => line.Level >= LogLevel.Warning);
    }

    private static EraseUserCommand ConfirmedSelf() => new()
    {
        Confirmation = "ERASE",
        IsSelfService = true
    };

    private static UserErasureResult Result() => new(
        Guid.NewGuid(),
        new Dictionary<string, int> { ["profiles"] = 1 },
        0);

    private static UserProfileSnapshot Profile() => new(
        UserId,
        ExternalSubject,
        "Erasure User",
        "BRL",
        false,
        Now,
        Now);

    private static ICommandHandlerAsync<EraseUserCommand, EraseUserCommandOutput> Handler(
        RequestActor actor,
        UserProfileSnapshot? profile,
        StubErasureStore store,
        StubProvisionedProfiles? provisioned = null) =>
        Handler(actor, new StubProfiles(profile), store, provisioned);

    private static ICommandHandlerAsync<EraseUserCommand, EraseUserCommandOutput> Handler(
        RequestActor actor,
        StubProfiles profiles,
        StubErasureStore store,
        StubProvisionedProfiles? provisioned = null,
        StubBillingUsers? billingUsers = null,
        StubSubscriptionStore? subscriptions = null,
        ILogger<EraseUserCommandHandler>? logger = null) => new EraseUserCommandHandler(
        new StubActor(actor),
        profiles,
        new CurrentProfileResolver(new StubActor(actor), profiles),
        store,
        provisioned ?? new StubProvisionedProfiles(),
        // Payments off: Moneta and the effects are never touched (the functional ErasureBillingTests cover them on);
        // the subscription is only read, to warn of a live paid one left billing.
        BillingOptions.Disabled,
        billingUsers ?? new StubBillingUsers(),
        subscriptions ?? new StubSubscriptionStore(),
        null!,
        new RecordingEffects(),
        new FixedTimeProvider(Now),
        logger ?? new RecordingLogger<EraseUserCommandHandler>()).Validated(new EraseUserCommandValidator());

    private sealed class StubBillingUsers : IBillingUsers
    {
        public Dictionary<Guid, BillingProfile> Profiles { get; } = [];

        public Task<BillingProfile?> FindByPublicIdAsync(Guid publicId, CancellationToken cancellationToken) =>
            Task.FromResult(Profiles.GetValueOrDefault(publicId));

        public Task<ReadPage<UserListing>> ListAsync(PageRequest page, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubActor(RequestActor actor) : IRequestActorAccessor
    {
        public RequestActor Actor => actor;
    }

    private sealed class StubProfiles(UserProfileSnapshot? profile) : IUserProfileReader
    {
        public bool PublicIdLookupUsed { get; private set; }
        public bool ExternalSubjectLookupUsed { get; private set; }

        public Task<UserProfileSnapshot?> FindByExternalSubjectAsync(
            Guid externalSubject,
            CancellationToken cancellationToken)
        {
            ExternalSubjectLookupUsed = true;

            return Task.FromResult(profile);
        }

        public Task<UserProfileSnapshot?> FindByPublicIdAsync(
            Guid publicId,
            CancellationToken cancellationToken)
        {
            PublicIdLookupUsed = true;

            return Task.FromResult(profile);
        }
    }

    private sealed class StubErasureStore(UserErasureResult? result) : IUserErasureStore
    {
        public Guid? ErasedUserId { get; private set; }

        public Task<UserErasureResult?> EraseAsync(
            Guid userId,
            DateTimeOffset erasedAt,
            CancellationToken cancellationToken,
            bool queuePluggyDeletions = false)
        {
            ErasedUserId = userId;

            return Task.FromResult(result);
        }
    }

    private sealed class StubProvisionedProfiles : IProvisionedProfileCache
    {
        public List<Guid> Forgotten { get; } = [];

        public bool IsProvisioned(Guid externalSubject) => false;

        public void MarkProvisioned(Guid externalSubject)
        {
        }

        public void Forget(Guid externalSubject) => Forgotten.Add(externalSubject);

        public bool IsEmailSettled(Guid externalSubject) => false;

        public void MarkEmailKnown(Guid externalSubject)
        {
        }

        public void MarkEmailFailed(Guid externalSubject)
        {
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

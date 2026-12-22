using System.Net;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Fortuna.WebApi.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

[Collection("Billing")]
public sealed class ProfileEmailTests : IAsyncLifetime
{
    private readonly FreshDatabase database = new();

    public async ValueTask InitializeAsync() => await database.StartAsync(seeded: false);

    public async ValueTask DisposeAsync()
    {
        BillingTestHost.Restore();
        await database.DisposeAsync();
    }

    [FunctionalFact]
    public async Task GivenPaymentsOnAndNoEmail_WhenFirstRequest_ThenEmailRecorded()
    {
        var gateway = new StubPersonGateway { Email = "person@example.test" };
        var subject = Guid.NewGuid();
        await using var factory = BillingTestHost.Start(database, s => s.AddSingleton<IHeimdallPersonGateway>(gateway));
        using var client = factory.CreateClient();
        BillingTestHost.Authorize(client, subject, HeimdallRoles.User);

        var first = await client.GetAsync("/api/me");
        var second = await client.GetAsync("/api/me");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("person@example.test", await StoredEmailAsync(factory, subject));
        Assert.Equal(1, gateway.Calls);
        Assert.Equal(subject, gateway.Subject);
        Assert.False(string.IsNullOrWhiteSpace(gateway.Token));
    }

    [FunctionalFact]
    public async Task GivenEmailKnown_WhenRequest_ThenHeimdallNotAsked()
    {
        var gateway = new StubPersonGateway { Email = "other@example.test" };
        var subject = Guid.NewGuid();
        await using var factory = BillingTestHost.Start(database, s => s.AddSingleton<IHeimdallPersonGateway>(gateway));
        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await context.Database.EnsureCreatedAsync();
        }

        using var client = factory.CreateClient();
        BillingTestHost.Authorize(client, subject, HeimdallRoles.User);
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        Assert.Equal(1, gateway.Calls);

        // A second process knows the email from the database and never asks.
        var fresh = new StubPersonGateway { Email = "third@example.test" };
        await using var second = BillingTestHost.Start(database, s => s.AddSingleton<IHeimdallPersonGateway>(fresh));
        using var secondClient = second.CreateClient();
        BillingTestHost.Authorize(secondClient, subject, HeimdallRoles.User);

        (await secondClient.GetAsync("/api/me")).EnsureSuccessStatusCode();

        Assert.Equal(0, fresh.Calls);
        Assert.Equal("other@example.test", await StoredEmailAsync(second, subject));
    }

    [FunctionalFact]
    public async Task GivenHeimdallDown_WhenRequest_ThenRequestSucceedsWithoutEmail()
    {
        var gateway = new StubPersonGateway { Email = null };
        var subject = Guid.NewGuid();
        await using var factory = BillingTestHost.Start(database, s => s.AddSingleton<IHeimdallPersonGateway>(gateway));
        using var client = factory.CreateClient();
        BillingTestHost.Authorize(client, subject, HeimdallRoles.User);

        var first = await client.GetAsync("/api/me");
        var second = await client.GetAsync("/api/me");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Null(await StoredEmailAsync(factory, subject));
        Assert.Equal(1, gateway.Calls);
    }

    [FunctionalFact]
    public async Task GivenPaymentsOff_WhenRequest_ThenHeimdallNotAsked()
    {
        var gateway = new StubPersonGateway { Email = "person@example.test" };
        var subject = Guid.NewGuid();
        await using var factory = BillingTestHost.Start(
            database,
            s => s.AddSingleton<IHeimdallPersonGateway>(gateway),
            new Dictionary<string, string?> { ["FORTUNA_PAYMENTS_ENABLED"] = "false" });
        using var client = factory.CreateClient();
        BillingTestHost.Authorize(client, subject, HeimdallRoles.User);

        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();

        Assert.Equal(0, gateway.Calls);
        Assert.Null(await StoredEmailAsync(factory, subject));
    }

    [FunctionalFact]
    public async Task GivenAdministrator_WhenRequest_ThenHeimdallNotAsked()
    {
        var gateway = new StubPersonGateway { Email = "admin@example.test" };
        await using var factory = BillingTestHost.Start(database, s => s.AddSingleton<IHeimdallPersonGateway>(gateway));
        using var client = factory.CreateClient();
        BillingTestHost.Authorize(client, Guid.NewGuid(), HeimdallRoles.SystemAdmin);

        await client.GetAsync("/api/me");

        Assert.Equal(0, gateway.Calls);
    }

    [UnitFact]
    public async Task GivenLocalActor_WhenRequest_ThenHeimdallNotAsked()
    {
        var gateway = new StubPersonGateway { Email = "local@example.test" };
        var actor = new RequestActor(Guid.NewGuid(), (int)HeimdallRoles.User, null, [])
        {
            DisplayName = "Local",
            IsLocal = true
        };
        var middleware = new UserProfileProvisioningMiddleware(_ => Task.CompletedTask);
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/me";
        context.Request.Headers.Authorization = "Bearer local-token";

        await middleware.InvokeAsync(
            context,
            new Accessor(actor),
            new NoopProvisioner(),
            new MemoryProvisionedProfileCache(new MemoryCache(new MemoryCacheOptions())),
            BillingOptions.Disabled with { PaymentsEnabled = true },
            gateway);

        Assert.Equal(0, gateway.Calls);
    }

    private static async Task<string?> StoredEmailAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        Guid subject)
    {
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        return await context.UserProfiles
            .AsNoTracking()
            .Where(x => x.ExternalSubject == subject.ToString("D"))
            .Select(x => x.Email)
            .SingleAsync();
    }

    private sealed class StubPersonGateway : IHeimdallPersonGateway
    {
        public string? Email { get; init; }
        public int Calls { get; private set; }
        public string? Token { get; private set; }
        public Guid Subject { get; private set; }

        public Task<string?> GetEmailAsync(string bearerToken, Guid subjectId, CancellationToken cancellationToken)
        {
            Calls++;
            Token = bearerToken;
            Subject = subjectId;

            return Task.FromResult(Email);
        }
    }

    private sealed class Accessor(RequestActor actor) : IRequestActorAccessor
    {
        public RequestActor? Actor { get; } = actor;
    }

    private sealed class NoopProvisioner : IUserProfileProvisioner
    {
        public Task<UserProfileSnapshot> GetOrCreateAsync(Guid externalSubject, string displayName, CancellationToken cancellationToken) =>
            Task.FromResult(new UserProfileSnapshot(
                Guid.NewGuid(), externalSubject, displayName, "BRL", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

        public Task RecordEmailAsync(Guid subject, string email, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> HasEmailAsync(Guid subject, CancellationToken cancellationToken) => Task.FromResult(false);
    }
}

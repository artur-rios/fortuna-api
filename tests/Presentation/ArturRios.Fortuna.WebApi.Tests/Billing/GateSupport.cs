using System.Net.Http.Headers;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>What the gate tests share: a started API, signed clients, seeded subscriptions and the refusal asserts.</summary>
internal static class GateSupport
{
    public static readonly DateTimeOffset PeriodEnd = DateTimeOffset.UtcNow.AddDays(10);

    public static WebApplicationFactory<Program> Start(
        FreshDatabase database,
        bool paymentsOn = true,
        bool localAuth = false,
        Action<IServiceCollection>? configure = null,
        IDictionary<string, string?>? settings = null)
    {
        var all = new Dictionary<string, string?>
        {
            ["FORTUNA_PAYMENTS_ENABLED"] = paymentsOn ? "true" : "false",
            ["FORTUNA_LOCAL_AUTH_ENABLED"] = localAuth ? "true" : "false"
        };
        foreach (var (name, value) in settings ?? new Dictionary<string, string?>())
        {
            all[name] = value;
        }

        return BillingTestHost.Start(
            database,
            services =>
            {
                services.AddSingleton<IBillingProvider>(new FakeBillingProvider());
                services.AddSingleton<IHeimdallPersonGateway>(new NoEmailGateway());
                configure?.Invoke(services);
            },
            all);
    }

    public static HttpClient Signed(WebApplicationFactory<Program> factory, Guid subject, HeimdallRoles role = HeimdallRoles.User)
    {
        var client = factory.CreateClient();
        BillingTestHost.Authorize(client, subject, role);

        return client;
    }

    /// <summary>The first request provisions the profile (an open route); the subscription is then written for it.</summary>
    public static async Task SeedAsync(
        WebApplicationFactory<Program> factory,
        HttpClient client,
        Guid subject,
        SubscriptionState state,
        Plan plan)
    {
        (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profile = await context.UserProfiles.AsNoTracking()
            .SingleAsync(item => item.ExternalSubject == subject.ToString("D"));
        var subscription = Subscription.ForUser(profile.Id);
        var now = DateTimeOffset.UtcNow;
        if (state == SubscriptionState.Ended)
        {
            subscription.Apply(
                new SubscriptionSnapshot("sub_1", "cus_1", SubscriptionState.Active, plan, BillingPeriod.Monthly, PeriodEnd, false, null, null, null),
                now.AddMinutes(-10), now, 30);
        }

        subscription.Apply(
            new SubscriptionSnapshot("sub_1", "cus_1", state, plan, BillingPeriod.Monthly, PeriodEnd, false, null, null, null),
            now.AddMinutes(-5), now, 30);
        context.Subscriptions.Add(subscription);
        await context.SaveChangesAsync();
    }

    public static async Task AssertRefusalAsync(HttpResponseMessage response, System.Net.HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(code, root.GetProperty("data").GetProperty("code").GetString());
        Assert.NotEmpty(root.GetProperty("errors").EnumerateArray());
    }

    private sealed class NoEmailGateway : IHeimdallPersonGateway
    {
        public Task<string?> GetEmailAsync(string bearerToken, Guid subjectId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);
    }
}

using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Fortuna.WebApi.Tests.Billing;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     The shared role fixture (contract §2, <c>Fixtures/sync-roles.json</c>, copied byte for byte to the core's
///     <c>tests/fixtures</c>): per write route the core captures, the roles both sides create (<c>roles</c>), the ones
///     only the core creates (<c>deviceOnly</c>, which the server drops) and the ones only the server creates
///     (<c>serverOnly</c>, under its own ids). The server produces exactly <c>roles</c> + <c>serverOnly</c> and honours
///     <c>roles</c>. In a fixture string, <c>{name}</c> is the <c>data.id</c> of the <c>given</c> step <c>"as": name</c>
///     and <c>{name.path}</c> the value at that path of its answer (R12); dates are in January 2026, currency BRL.
/// </summary>
[Collection("Billing")]
public sealed partial class SyncRolesFixtureTests(SyncRolesFixtureTests.Host host)
    : IClassFixture<SyncRolesFixtureTests.Host>
{
    private const string FixtureFile = "sync-roles.json";

    public static TheoryData<string> Cases => new(Fixture().Cases.Select(item => item.Name));

    [UnitFact]
    public void GivenFixture_WhenRead_ThenNoRoleOutsideTheVocabularyAndNoMovementOrTransaction()
    {
        var fixture = Fixture();
        Assert.Equal(1, fixture.SchemaVersion);
        Assert.NotEmpty(fixture.Cases);
        Assert.Equal(fixture.Cases.Count, fixture.Cases.Select(item => item.Name).Distinct().Count());
        var sample = Guid.NewGuid().ToString("D");
        foreach (var role in fixture.Cases.SelectMany(item => item.Roles.Concat(item.DeviceOnly).Concat(item.ServerOnly)))
        {
            var concrete = Placeholder().Replace(role, sample);
            Assert.True(SyncRoles.IsKnown(concrete), $"'{role}' is not a role of the contract.");
            Assert.DoesNotMatch("^(movement|transaction)(:|$)", role);
        }
    }

    [UnitFact]
    public void GivenCoreCopy_WhenCompared_ThenIdentical()
    {
        var root = RepositoryRoot();
        var server = File.ReadAllBytes(Path.Combine(root, ServerFixture));
        var core = File.ReadAllBytes(Path.Combine(root, "native", "fortuna-core", "tests", "fixtures", FixtureFile));

        Assert.Equal(server, core);
    }

    [FunctionalTheory]
    [MemberData(nameof(Cases))]
    public async Task GivenEachFixtureCase_WhenSentWithItsRoles_ThenEveryRoleIsCreatedAndNothingElse(string name)
    {
        var fixtureCase = Fixture().Cases.Single(item => item.Name == name);
        var run = await host.GivenAsync(fixtureCase);
        var assigned = run.Assign(fixtureCase.Roles);

        using var response = await run.SendAsync(fixtureCase.Request, assigned);

        await AssertProducedAsync(fixtureCase, run, assigned, response);
    }

    [FunctionalTheory]
    [MemberData(nameof(Cases))]
    public async Task GivenEachFixtureCase_WhenSentWithItsDeviceOnlyRolesToo_ThenThoseAreDropped(string name)
    {
        var fixtureCase = Fixture().Cases.Single(item => item.Name == name);
        var run = await host.GivenAsync(fixtureCase);
        var assigned = run.Assign(fixtureCase.Roles);
        var dropped = run.Assign(fixtureCase.DeviceOnly);

        using var response = await run.SendAsync(
            fixtureCase.Request, assigned.Concat(dropped).ToDictionary(item => item.Key, item => item.Value));

        await AssertProducedAsync(fixtureCase, run, assigned, response);
        var versions = SyncHeadersTests.Versions(response).Versions;
        await using var context = host.CreateContext();
        foreach (var id in dropped.Values)
        {
            Assert.DoesNotContain(id, versions.Keys);
            Assert.False(await context.SyncChanges.AnyAsync(item => item.PublicId == id), $"{id} was created.");
        }
    }

    /// <summary>
    ///     2xx; every assigned id is versioned and is a record of the resource its role names; nothing superseded; and
    ///     the versioned records the request created without an assigned id are exactly one per <c>serverOnly</c> role,
    ///     each of its role's resource.
    /// </summary>
    private async Task AssertProducedAsync(
        FixtureCase fixtureCase,
        CaseRun run,
        IReadOnlyDictionary<string, Guid> assigned,
        HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode,
            $"{fixtureCase.Name}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        Assert.False(response.Headers.Contains(SyncHeaders.Superseded), $"{fixtureCase.Name}: something superseded.");
        foreach (var list in new[] { fixtureCase.Roles, fixtureCase.DeviceOnly, fixtureCase.ServerOnly })
        {
            var concrete = list.Select(run.Substitute).ToArray();
            Assert.Equal(concrete.Order(StringComparer.Ordinal), concrete);
        }

        var versions = SyncHeadersTests.Versions(response).Versions;
        await using var context = host.CreateContext();
        var resources = await context.SyncChanges.AsNoTracking()
            .Where(item => versions.Keys.Contains(item.PublicId))
            .ToDictionaryAsync(item => item.PublicId, item => item.Resource);
        foreach (var (role, id) in assigned)
        {
            Assert.True(versions.ContainsKey(id), $"{fixtureCase.Name}: '{role}' was not honoured.");
            if (ResourceOf(role) is { } resource)
            {
                Assert.Equal(resource, resources[id]);
            }
        }

        var created = versions.Keys
            .Where(id => !assigned.Values.Contains(id) && !run.Before.Contains(id))
            .Select(id => resources[id])
            .Order(StringComparer.Ordinal);
        var expected = fixtureCase.ServerOnly.Select(role => ResourceOf(role)!).Order(StringComparer.Ordinal);
        Assert.Equal(expected, created);
    }

    /// <summary>The resource of the record a derived role names; null for the route's own record (<c>id</c>).</summary>
    private static string? ResourceOf(string role) => role switch
    {
        SyncRoles.Id => null,
        SyncRoles.Outbound or SyncRoles.Inbound => "transactions",
        SyncRoles.Transfer => "transfers",
        _ when role.StartsWith("charge:", StringComparison.Ordinal) => "transactions",
        _ when role.StartsWith("occurrence:", StringComparison.Ordinal) => "transactions",
        _ when role.StartsWith("statement:", StringComparison.Ordinal) => "credit-card-statements",
        _ when role.StartsWith("counterparty:", StringComparison.Ordinal) => "counterparties",
        _ when role.StartsWith("tag:", StringComparison.Ordinal) => "tags",
        _ when role.StartsWith("category:", StringComparison.Ordinal) => "categories",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null)
    };

    private static string ServerFixture => Path.Combine(
        "tests", "Presentation", "ArturRios.Fortuna.WebApi.Tests", "Sync", "Fixtures", FixtureFile);

    private static RolesFixture Fixture()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepositoryRoot(), ServerFixture)));
        var root = document.RootElement;

        return new RolesFixture(
            root.GetProperty("schemaVersion").GetInt32(),
            root.GetProperty("cases").EnumerateArray().Select(item => new FixtureCase(
                item.GetProperty("name").GetString()!,
                item.GetProperty("given").EnumerateArray().Select(Step).ToArray(),
                Step(item.GetProperty("request")),
                Strings(item.GetProperty("roles")),
                Strings(item.GetProperty("deviceOnly")),
                Strings(item.GetProperty("serverOnly")))).ToArray());

        static FixtureStep Step(JsonElement step) => new(
            step.GetProperty("method").GetString()!,
            step.GetProperty("path").GetString()!,
            step.GetProperty("route").GetString()!,
            step.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null ? body.GetRawText() : null,
            step.TryGetProperty("as", out var name) ? name.GetString() : null);

        static string[] Strings(JsonElement list) => list.EnumerateArray().Select(item => item.GetString()!).ToArray();
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "ArturRios.Fortuna.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (src/ArturRios.Fortuna.sln) was not found above the test output.");
    }

    [GeneratedRegex(@"\{[A-Za-z][A-Za-z0-9]*(\.[A-Za-z0-9]+)*\}")]
    private static partial Regex Placeholder();

    internal sealed record RolesFixture(int SchemaVersion, IReadOnlyList<FixtureCase> Cases);

    internal sealed record FixtureCase(
        string Name,
        IReadOnlyList<FixtureStep> Given,
        FixtureStep Request,
        IReadOnlyList<string> Roles,
        IReadOnlyList<string> DeviceOnly,
        IReadOnlyList<string> ServerOnly);

    internal sealed record FixtureStep(string Method, string Path, string Route, string? Body, string? As);

    /// <summary>One case on a fresh subject: the answers of its <c>given</c> steps and the records before its request.</summary>
    internal sealed class CaseRun(HttpClient client)
    {
        private readonly Dictionary<string, JsonElement> answers = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> before = [];

        /// <summary>Every journaled record before the request: what it changed of them never counts as created.</summary>
        public IReadOnlySet<Guid> Before => before;

        /// <summary>A fresh device id per role, each role written with its placeholders filled.</summary>
        public Dictionary<string, Guid> Assign(IEnumerable<string> roles) =>
            roles.ToDictionary(Substitute, _ => Guid.NewGuid(), StringComparer.Ordinal);

        public string Substitute(string text) => Placeholder().Replace(text, match =>
        {
            var parts = match.Value[1..^1].Split('.');
            if (!answers.TryGetValue(parts[0], out var answer))
            {
                return match.Value;
            }

            var value = answer;
            foreach (var part in parts.Length == 1 ? ["data", "id"] : parts[1..])
            {
                value = value.GetProperty(part);
            }

            return value.GetString()!;
        });

        public async Task<HttpResponseMessage> SendAsync(FixtureStep step, IReadOnlyDictionary<string, Guid>? assigned)
        {
            using var request = new HttpRequestMessage(new HttpMethod(step.Method), Substitute(step.Route));
            request.Content = Content(step);
            if (assigned is { Count: > 0 })
            {
                request.Headers.TryAddWithoutValidation(
                    SyncHeaders.AssignedIds,
                    JsonSerializer.Serialize(assigned.ToDictionary(item => item.Key, item => item.Value.ToString("D"))));
            }

            return await client.SendAsync(request);
        }

        public void Answered(string name, JsonElement answer) => answers[name] = answer;

        public void Existing(IEnumerable<Guid> ids) => before.UnionWith(ids);

        private HttpContent? Content(FixtureStep step)
        {
            if (step.Body is null)
            {
                return null;
            }

            var body = Substitute(step.Body);
            if (step.Path != "/api/transactions/{id}/attachments")
            {
                return new StringContent(body, Encoding.UTF8, "application/json");
            }

            // An upload's body is {fileName, contentType, content(base64)}: the API takes it as the form's File.
            var upload = JsonDocument.Parse(body).RootElement;
            var file = new ByteArrayContent(Convert.FromBase64String(upload.GetProperty("content").GetString()!));
            file.Headers.ContentType = new MediaTypeHeaderValue(upload.GetProperty("contentType").GetString()!);
            var form = new MultipartFormDataContent();
            form.Add(file, "File", upload.GetProperty("fileName").GetString()!);

            return form;
        }
    }

    /// <summary>
    ///     The API with sync on, started on first use by a functional case (a unit run never starts it), on its own
    ///     database; each case signs in a fresh subject.
    /// </summary>
    public sealed class Host : IAsyncLifetime
    {
        private readonly FreshDatabase database = new();
        private WebApplicationFactory<Program>? factory;

        public ValueTask InitializeAsync() => ValueTask.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (factory is null)
            {
                return;
            }

            await factory.DisposeAsync();
            BillingTestHost.Restore();
            await database.DisposeAsync();
        }

        internal async Task<CaseRun> GivenAsync(FixtureCase fixtureCase)
        {
            if (factory is null)
            {
                await database.StartAsync();
                var storage = new MemoryStorage();
                factory = SyncTestHost.Start(database, configure: services =>
                {
                    services.RemoveAll<IAttachmentStore>();
                    services.AddSingleton<IAttachmentStore>(storage);
                });
            }

            var client = GateSupport.Signed(factory, Guid.NewGuid());
            (await client.GetAsync("/api/me")).EnsureSuccessStatusCode();
            var run = new CaseRun(client);
            foreach (var step in fixtureCase.Given)
            {
                using var response = await run.SendAsync(step, null);
                var body = await response.Content.ReadAsStringAsync();
                Assert.True(response.IsSuccessStatusCode,
                    $"{fixtureCase.Name}: given {step.Method} {step.Route}: {(int)response.StatusCode} {body}");
                if (step.As is { } name)
                {
                    run.Answered(name, JsonDocument.Parse(body).RootElement.Clone());
                }
            }

            await using var context = CreateContext();
            run.Existing(await context.SyncChanges.Select(item => item.PublicId).ToListAsync());

            return run;
        }

        internal AppDbContext CreateContext() => new(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.GetConnectionString()).Options,
            NullLoggerFactory.Instance,
            DatabaseDiagnosticsOptions.Disabled);
    }

    private sealed class MemoryStorage : IAttachmentStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new(StringComparer.Ordinal);

        public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            values[key] = copy.ToArray();
        }

        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(values.TryGetValue(key, out var content)
                ? AttachmentReadResult.Found(new MemoryStream(content, writable: false))
                : AttachmentReadResult.NotFound);

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            values.TryRemove(key, out _);

            return Task.CompletedTask;
        }

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken)
        {
            foreach (var key in values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
            {
                values.TryRemove(key, out _);
            }

            return Task.CompletedTask;
        }

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }
}

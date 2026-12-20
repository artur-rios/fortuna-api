using System.Reflection;
using System.Text.RegularExpressions;
using ArturRios.Fortuna.WebApi.Sync;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     The write routes the API has and which of them the native core also answers, worked out from the code and from
///     <c>exclusion_reason</c> in native/fortuna-core/build.rs, so no list of routes is kept by hand. Shared by the
///     deadlock-retry and the sync-contract tests.
/// </summary>
public static partial class CoreWriteRoutes
{
    /// <summary>
    ///     The write routes (<c>"POST /api/accounts"</c>) a local copy's outbox can hold, so the ones that carry the sync
    ///     headers (ruling R2): the routes the core answers, but not the ones that only run once for a reason of their own
    ///     (<see cref="DeadlockRetryRouteTests.CoreRoutesRunOnce" />), and not the ones the contract lists as the
    ///     replica's server-only (§4: the core answers them 409 <c>replica-server-only</c>).
    /// </summary>
    public static IReadOnlySet<string> Replayable()
    {
        var excluded = CoreExclusions.Load();

        return All()
            .Where(route => !excluded.Excludes(route.Path) &&
                            !DeadlockRetryRouteTests.CoreRoutesRunOnce.ContainsKey(route.Name) &&
                            !ReplicaServerOnly(route) &&
                            !CoreReadsNeverReplayed.Contains(route.Name))
            .Select(route => route.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Core reads sent as POST, which the core's <c>captured()</c> never puts in the outbox (ruling R34).</summary>
    private static readonly string[] CoreReadsNeverReplayed =
    [
        "POST /api/exchange-rates/convert", "POST /api/exports", "POST /api/reports/table", "POST /api/me/data-export"
    ];

    /// <summary>The contract's §4 list: what a local copy leaves to the server.</summary>
    private static bool ReplicaServerOnly(WriteRoute route) =>
        route.Path.StartsWith("/api/imports", StringComparison.Ordinal) ||
        route.Path.StartsWith("/api/import-jobs", StringComparison.Ordinal) ||
        route.Path.StartsWith("/api/local-accounts", StringComparison.Ordinal) ||
        route.Path.StartsWith("/api/me/erasure", StringComparison.Ordinal) ||
        route.Path.EndsWith("/reconcile", StringComparison.Ordinal) ||
        route.Name is "POST /api/exchange-rates" or "POST /api/me/data-import";

    public static IReadOnlyList<WriteRoute> All()
    {
        var routes = new List<WriteRoute>();
        foreach (var controller in typeof(Program).Assembly.GetTypes()
                     .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract))
        {
            var prefix = controller.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty;
            var controllerRetried = controller.IsDefined(typeof(RetriedOnDeadlockAttribute), inherit: true);
            foreach (var action in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var retried = controllerRetried || action.IsDefined(typeof(RetriedOnDeadlockAttribute), inherit: true);
                foreach (var verb in action.GetCustomAttributes<HttpMethodAttribute>())
                {
                    var template = string.Join('/', new[] { prefix, verb.Template }
                        .Where(part => !string.IsNullOrEmpty(part)));
                    var path = "/" + RouteConstraint().Replace(template, "}");
                    foreach (var method in verb.HttpMethods.Where(method => method is not ("GET" or "HEAD")))
                    {
                        routes.Add(new WriteRoute($"{method} {path}", path, retried));
                    }
                }
            }
        }

        Assert.NotEmpty(routes);

        return routes;
    }

    [GeneratedRegex(@":[^}]+\}")]
    private static partial Regex RouteConstraint();

    public sealed record WriteRoute(string Name, string Path, bool Retried);

    /// <summary>The paths <c>exclusion_reason</c> in the core's build script keeps out of the core.</summary>
    public sealed partial record CoreExclusions(IReadOnlyList<string> Prefixes, IReadOnlyList<string> Exact)
    {
        public static CoreExclusions Load()
        {
            var script = File.ReadAllText(Path.Combine(
                CommittedOpenApiDocument.RepositoryRoot(), "native", "fortuna-core", "build.rs"));
            var start = script.IndexOf("fn exclusion_reason", StringComparison.Ordinal);
            Assert.True(start >= 0, "build.rs has no exclusion_reason");
            var end = script.IndexOf("\n}\n", start, StringComparison.Ordinal);
            var body = script[start..end];
            var prefixes = StartsWith().Matches(body).Select(match => match.Groups[1].Value).ToArray();
            var exact = PathLiteral().Matches(body)
                .Select(match => match.Groups[1].Value)
                .Where(path => !prefixes.Contains(path) ||
                               body.Contains($"path == \"{path}\"", StringComparison.Ordinal))
                .ToArray();

            return new CoreExclusions(prefixes, exact);
        }

        public bool Excludes(string path) =>
            Exact.Contains(path) || Prefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal));

        [GeneratedRegex("""starts_with\("(/[^"]*)"\)""")]
        private static partial Regex StartsWith();

        [GeneratedRegex("\"(/[^\"]*)\"")]
        private static partial Regex PathLiteral();
    }
}

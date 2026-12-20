using System.Reflection;
using System.Text.RegularExpressions;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     A command that deadlocks runs once more only on the write routes the core also answers (ruling R22): they write
///     the database alone. A server-only command can call an outside service first (a Pluggy item, a checkout), which a
///     second run would repeat. The core's exclusions are read from native/fortuna-core/build.rs, so neither list drifts.
/// </summary>
public sealed partial class DeadlockRetryRouteTests
{
    /// <summary>Write routes the core answers whose command must still run once, and why.</summary>
    private static readonly Dictionary<string, string> CoreRoutesRunOnce = new(StringComparer.Ordinal)
    {
        ["POST /api/me/erasure"] = "cancels the paid subscription with the billing provider before it erases",
        ["POST /api/exchange-rates/convert"] = "a query sent as POST: no command to run again"
    };

    [UnitFact]
    public void GivenBuildScript_WhenExclusionsRead_ThenTheServerOnlyAreasAreFound()
    {
        var excluded = CoreExclusions.Load();

        Assert.Contains("/api/billing", excluded.Prefixes);
        Assert.Contains("/api/connections", excluded.Prefixes);
        Assert.Contains("/api/exchange-rates/sync", excluded.Exact);
    }

    [UnitFact]
    public void GivenRetriedWriteRoutes_WhenCompared_ThenNoneIsServerOnly()
    {
        var excluded = CoreExclusions.Load();

        var serverOnly = WriteRoutes()
            .Where(route => route.Retried && excluded.Excludes(route.Path))
            .Select(route => route.Name)
            .ToArray();

        Assert.Empty(serverOnly);
    }

    [UnitFact]
    public void GivenCoreWriteRoutes_WhenCompared_ThenEachIsRetriedOrListedWithItsReason()
    {
        var excluded = CoreExclusions.Load();
        var core = WriteRoutes().Where(route => !excluded.Excludes(route.Path)).ToArray();

        var unlisted = core
            .Where(route => !route.Retried && !CoreRoutesRunOnce.ContainsKey(route.Name))
            .Select(route => route.Name)
            .ToArray();
        var stale = CoreRoutesRunOnce.Keys
            .Where(name => !core.Any(route => route.Name == name && !route.Retried))
            .ToArray();

        Assert.Empty(unlisted);
        Assert.Empty(stale);
    }

    private static IReadOnlyList<WriteRoute> WriteRoutes()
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

    private sealed record WriteRoute(string Name, string Path, bool Retried);

    /// <summary>The paths <c>exclusion_reason</c> in the core's build script keeps out of the core.</summary>
    private sealed partial record CoreExclusions(IReadOnlyList<string> Prefixes, IReadOnlyList<string> Exact)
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

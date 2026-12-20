using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     A command that deadlocks runs once more only on the write routes the core also answers (ruling R22): they write
///     the database alone. A server-only command can call an outside service first (a Pluggy item, a checkout), which a
///     second run would repeat. The core's exclusions are read from native/fortuna-core/build.rs, so neither list drifts.
/// </summary>
public sealed class DeadlockRetryRouteTests
{
    /// <summary>Write routes the core answers whose command must still run once, and why.</summary>
    internal static readonly Dictionary<string, string> CoreRoutesRunOnce = new(StringComparer.Ordinal)
    {
        ["POST /api/me/erasure"] = "cancels the paid subscription with the billing provider before it erases",
        ["POST /api/exchange-rates/convert"] = "a query sent as POST: no command to run again"
    };

    [UnitFact]
    public void GivenBuildScript_WhenExclusionsRead_ThenTheServerOnlyAreasAreFound()
    {
        var excluded = CoreWriteRoutes.CoreExclusions.Load();

        Assert.Contains("/api/billing", excluded.Prefixes);
        Assert.Contains("/api/connections", excluded.Prefixes);
        Assert.Contains("/api/exchange-rates/sync", excluded.Exact);
    }

    [UnitFact]
    public void GivenRetriedWriteRoutes_WhenCompared_ThenNoneIsServerOnly()
    {
        var excluded = CoreWriteRoutes.CoreExclusions.Load();

        var serverOnly = CoreWriteRoutes.All()
            .Where(route => route.Retried && excluded.Excludes(route.Path))
            .Select(route => route.Name)
            .ToArray();

        Assert.Empty(serverOnly);
    }

    [UnitFact]
    public void GivenCoreWriteRoutes_WhenCompared_ThenEachIsRetriedOrListedWithItsReason()
    {
        var excluded = CoreWriteRoutes.CoreExclusions.Load();
        var core = CoreWriteRoutes.All().Where(route => !excluded.Excludes(route.Path)).ToArray();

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
}

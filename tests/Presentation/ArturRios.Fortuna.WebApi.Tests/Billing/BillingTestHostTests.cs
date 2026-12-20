using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

[Collection("Billing")]
public sealed class BillingTestHostTests : IDisposable
{
    private const string Set = "FORTUNA_RESTORE_PROBE_SET";
    private const string Unset = "FORTUNA_RESTORE_PROBE_UNSET";

    public BillingTestHostTests() => Environment.SetEnvironmentVariable(Set, "before");

    public void Dispose()
    {
        BillingTestHost.Restore();
        Environment.SetEnvironmentVariable(Set, null);
    }

    [UnitFact]
    public void GivenVariablesSetByAStart_WhenRestored_ThenPriorValuesReturnAndUnsetOnesAreUnset()
    {
        BillingTestHost.Apply(new Dictionary<string, string?> { [Set] = "first", [Unset] = "first" });
        BillingTestHost.Apply(new Dictionary<string, string?> { [Set] = "second" });

        BillingTestHost.Restore();

        Assert.Equal("before", Environment.GetEnvironmentVariable(Set));
        Assert.Null(Environment.GetEnvironmentVariable(Unset));
    }
}

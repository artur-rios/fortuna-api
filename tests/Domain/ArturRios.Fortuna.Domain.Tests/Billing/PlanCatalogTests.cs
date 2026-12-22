using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Domain.Tests.Billing;

public sealed class PlanCatalogTests
{
    [UnitFact]
    public void GivenEachPlan_WhenAllowancesAreRead_ThenTheyMatchTheCatalogue()
    {
        Assert.Equal(1_073_741_824L, PlanCatalog.AttachmentBytes(Plan.Sync));
        Assert.Equal(1_073_741_824L, PlanCatalog.AttachmentBytes(Plan.SyncOpenFinance));
        Assert.Equal(0, PlanCatalog.Connections(Plan.Sync));
        Assert.Equal(5, PlanCatalog.Connections(Plan.SyncOpenFinance));
        Assert.False(PlanCatalog.IncludesOpenFinance(Plan.Sync));
        Assert.True(PlanCatalog.IncludesOpenFinance(Plan.SyncOpenFinance));
    }

    [UnitFact]
    public void GivenEachPlan_WhenCodeIsRead_ThenItIsMonetasCode()
    {
        Assert.Equal("sync", PlanCatalog.Code(Plan.Sync));
        Assert.Equal("sync-open-finance", PlanCatalog.Code(Plan.SyncOpenFinance));
        Assert.Equal(["sync", "sync-open-finance"], PlanCatalog.Codes);
    }

    [UnitFact]
    public void GivenExactCode_WhenParsed_ThenThePlanIsReturned()
    {
        Assert.True(PlanCatalog.TryParseCode("sync-open-finance", out var plan));
        Assert.Equal(Plan.SyncOpenFinance, plan);
    }

    [UnitFact]
    public void GivenCodeInOtherCase_WhenParsed_ThenItIsRefused()
    {
        Assert.False(PlanCatalog.TryParseCode("SYNC", out _));
        Assert.False(PlanCatalog.TryParseCode("other", out _));
    }
}

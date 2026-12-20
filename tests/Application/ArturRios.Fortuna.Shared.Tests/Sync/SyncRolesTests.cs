using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Shared.Tests.Sync;

public sealed class SyncRolesTests
{
    private static readonly Guid Card = Guid.Parse("0B7C5A2E-6F1D-4C3A-9E8B-1D2C3B4A5F60");

    [UnitFact]
    public void GivenStatementRole_WhenFormatted_ThenLowercaseIdAndIsoDate()
    {
        Assert.Equal(
            "statement:0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60:2026-01-10",
            SyncRoles.Statement(Card, new DateOnly(2026, 1, 10)));
    }

    [UnitFact]
    public void GivenOccurrenceRole_WhenFormatted_ThenLowercaseIdAndIsoDate()
    {
        Assert.Equal(
            "occurrence:0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60:2026-02-03",
            SyncRoles.Occurrence(Card, new DateOnly(2026, 2, 3)));
    }

    [UnitFact]
    public void GivenEachNamedRole_WhenFormatted_ThenContractVocabulary()
    {
        Assert.Equal("id", SyncRoles.Id);
        Assert.Equal("outbound", SyncRoles.Outbound);
        Assert.Equal("inbound", SyncRoles.Inbound);
        Assert.Equal("transfer", SyncRoles.Transfer);
        Assert.Equal("category:transfers", SyncRoles.TransfersCategory);
        Assert.Equal("charge:1", SyncRoles.Charge(1));
        Assert.Equal("charge:12", SyncRoles.Charge(12));
        Assert.Equal("counterparty:ACME LTDA", SyncRoles.Counterparty("ACME LTDA"));
        Assert.Equal("tag:FOOD", SyncRoles.Tag("FOOD"));
        Assert.Equal("category:HOUSE/RENT", SyncRoles.Category("HOUSE/RENT"));
    }

    [UnitFact]
    public void GivenChargeBelowOne_WhenFormatted_ThenRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SyncRoles.Charge(0));
    }
}

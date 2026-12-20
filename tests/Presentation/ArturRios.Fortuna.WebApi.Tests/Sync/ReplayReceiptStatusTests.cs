using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>Which answers a replay keeps as its receipt: the ones a device would get again, never the ones it retries.</summary>
public sealed class ReplayReceiptStatusTests
{
    [UnitTheory]
    [InlineData(200)]
    [InlineData(201)]
    [InlineData(202)]
    [InlineData(204)]
    [InlineData(299)]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(412)]
    [InlineData(413)]
    [InlineData(422)]
    public void GivenAnswerTheDeviceWouldGetAgain_WhenChecked_ThenKept(int status) =>
        Assert.True(ReplayReceipts.IsKept(status));

    [UnitTheory]
    [InlineData(301)]
    [InlineData(401)]
    [InlineData(402)]
    [InlineData(405)]
    [InlineData(408)]
    [InlineData(410)]
    [InlineData(415)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public void GivenAnswerTheDeviceRetries_WhenChecked_ThenNotKept(int status) =>
        Assert.False(ReplayReceipts.IsKept(status));

    [UnitFact]
    public void GivenTheClaimTimeout_WhenRead_ThenTwoMinutes() =>
        Assert.Equal(TimeSpan.FromMinutes(2), ReplayReceipts.ClaimTimeout);
}

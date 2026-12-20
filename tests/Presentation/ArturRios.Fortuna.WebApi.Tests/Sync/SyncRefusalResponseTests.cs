using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Controllers;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>A handler's sync refusal carries its code in the failure envelope's <c>data</c>, as a billing one does.</summary>
public sealed class SyncRefusalResponseTests
{
    [UnitFact]
    public void GivenSyncRefusalMessage_WhenResponded_ThenDataCarriesItsCodeWithTheStatusAndErrors()
    {
        var result = DataOutput<string?>.New.WithError(SyncMessages.InvalidCursor);

        var answer = new Probe().Answer(result, new Dictionary<string, int>
        {
            [SyncMessages.InvalidCursor] = 400
        });

        var objectResult = Assert.IsType<ObjectResult>(answer.Result);
        Assert.Equal(400, objectResult.StatusCode);
        var body = Assert.IsType<DataOutput<SyncRefusal?>>(objectResult.Value);
        Assert.Equal(SyncRefusal.InvalidCursor, body.Data?.Code);
        Assert.Equal([SyncMessages.InvalidCursor], body.Errors);
    }

    [UnitFact]
    public void GivenBillingRefusalMessage_WhenResponded_ThenStillABillingRefusal()
    {
        var result = DataOutput<string?>.New.WithError(BillingMessages.PaymentOverdue);

        var answer = new Probe().Answer(result, new Dictionary<string, int> { [BillingMessages.PaymentOverdue] = 402 });

        var body = Assert.IsType<DataOutput<BillingRefusal?>>(Assert.IsType<ObjectResult>(answer.Result).Value);
        Assert.Equal(BillingRefusal.PaymentOverdue, body.Data?.Code);
    }

    private sealed class Probe : FortunaController
    {
        public ActionResult<DataOutput<string?>> Answer(
            DataOutput<string?> result,
            IReadOnlyDictionary<string, int> statusMap) =>
            Respond(result, statusMap);
    }
}

using System.Text.Json;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Filters;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

public sealed class SyncRefusalExceptionFilterTests
{
    private static readonly Guid Held = Guid.NewGuid();

    [UnitTheory]
    [InlineData("taken", StatusCodes.Status409Conflict, SyncRefusal.IdTaken, SyncMessages.IdTaken)]
    [InlineData("mismatch", StatusCodes.Status412PreconditionFailed, SyncRefusal.ChangedSince, SyncMessages.ChangedSince)]
    [InlineData("wrapped", StatusCodes.Status412PreconditionFailed, SyncRefusal.ChangedSince, SyncMessages.ChangedSince)]
    [InlineData("aggregate", StatusCodes.Status409Conflict, SyncRefusal.IdTaken, SyncMessages.IdTaken)]
    public void GivenSyncRefusal_WhenThrown_ThenAnsweredWithItsCodeAndNoRecordNamed(
        string thrown,
        int status,
        string code,
        string message)
    {
        var context = Context(thrown switch
        {
            "taken" => new AssignedIdTakenException(Held),
            "mismatch" => new SyncVersionMismatchException(Held, 4),
            "aggregate" => new AggregateException(
                new InvalidOperationException("first"),
                new AggregateException(new DbUpdateException("save failed", new AssignedIdTakenException(Held)))),
            _ => new DbUpdateException("save failed", new SyncVersionMismatchException(Held, 4))
        });

        new SyncRefusalExceptionFilter().OnException(context);

        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(status, result.StatusCode);
        var body = JsonSerializer.Serialize(result.Value, JsonSerializerOptions.Web);
        var root = JsonDocument.Parse(body).RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal(code, root.GetProperty("data").GetProperty("code").GetString());
        Assert.Equal(message, root.GetProperty("errors")[0].GetString());
        Assert.DoesNotContain(Held.ToString("D"), body, StringComparison.OrdinalIgnoreCase);
    }

    [UnitFact]
    public void GivenOtherException_WhenThrown_ThenLeftAlone()
    {
        var context = Context(new InvalidOperationException("other"));

        new SyncRefusalExceptionFilter().OnException(context);

        Assert.False(context.ExceptionHandled);
        Assert.Null(context.Result);
    }

    private static ExceptionContext Context(Exception exception) =>
        new(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), [])
        {
            Exception = exception
        };
}

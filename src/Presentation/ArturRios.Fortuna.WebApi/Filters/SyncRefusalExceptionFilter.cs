using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Output;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Fortuna.WebApi.Filters;

/// <summary>
///     Answers the local copy refusals a write raises below its handler, wherever in the exception's chain they are:
///     an assigned id another record holds (<see cref="AssignedIdTakenException" />, 409 <c>id-taken</c>) and a record
///     that moved past the version the write expected (<see cref="SyncVersionMismatchException" />, 412
///     <c>changed-since</c>). An aggregate's exceptions are each looked through. The body names no record: an id held by another account is never confirmed to exist.
///     Registered globally by <c>AddSyncProtocol</c>.
/// </summary>
public sealed class SyncRefusalExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        foreach (var exception in Chain(context.Exception))
        {
            var refusal = exception switch
            {
                AssignedIdTakenException => IdTaken(),
                SyncVersionMismatchException => Result(StatusCodes.Status412PreconditionFailed,
                    SyncRefusal.ChangedSince, SyncMessages.ChangedSince),
                _ => null
            };
            if (refusal is not null)
            {
                context.Result = refusal;
                context.ExceptionHandled = true;

                return;
            }
        }
    }

    /// <summary>The exception and every exception inside it: its inner one, or each of an aggregate's.</summary>
    private static IEnumerable<Exception> Chain(Exception? exception)
    {
        if (exception is null)
        {
            yield break;
        }

        yield return exception;
        var inner = exception is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions
            : (IEnumerable<Exception>)[exception.InnerException!];
        foreach (var nested in inner.Where(item => item is not null).SelectMany(Chain))
        {
            yield return nested;
        }
    }

    /// <summary>
    ///     The one answer to an assigned id another record holds: 409 <c>id-taken</c>, naming no record (an id another
    ///     account holds is never confirmed to exist).
    /// </summary>
    public static ObjectResult IdTaken() =>
        Result(StatusCodes.Status409Conflict, SyncRefusal.IdTaken, SyncMessages.IdTaken);

    /// <summary>A sync refusal's answer: <paramref name="status" /> with <see cref="Body" />.</summary>
    public static ObjectResult Result(int status, string code, string message) =>
        new(Body(code, message)) { StatusCode = status };

    /// <summary>The failure envelope of a sync refusal: its code in <c>data</c>, its message in <c>errors[0]</c>.</summary>
    public static DataOutput<SyncRefusal?> Body(string code, string message) =>
        DataOutput<SyncRefusal?>.New.WithData(new SyncRefusal { Code = code }).WithError(message);
}

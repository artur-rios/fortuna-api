using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Mediator.Command;
using ArturRios.Mediator.Query;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Controllers;

/// <summary>
///     Base for Fortuna's API controllers: dispatches commands and queries through the request's
///     mediators and turns their envelopes into responses with the controller's status map, which
///     is built over <see cref="FortunaStatusMap.Shared" />. An action with its own map passes it
///     explicitly. Queries are read-only and stop when the client disconnects; commands run to
///     completion so a disconnect never leaves a change half applied.
/// </summary>
public abstract class FortunaController : Controller
{
    /// <summary>The controller's message-to-status map, merged over the shared entries.</summary>
    protected virtual IReadOnlyDictionary<string, int> StatusMap => FortunaStatusMap.Shared;

    protected CommandMediator Commands =>
        HttpContext.RequestServices.GetRequiredService<CommandMediator>();

    protected QueryMediator Queries =>
        HttpContext.RequestServices.GetRequiredService<QueryMediator>();

    protected async Task<ActionResult<DataOutput<TOutput?>>> SendAsync<TCommand, TOutput>(
        TCommand command,
        IReadOnlyDictionary<string, int>? statusMap = null)
        where TCommand : BaseCommand
        where TOutput : CommandOutput
    {
        if (!RetriedOnDeadlock)
        {
            // A server-only command can call an outside service before it writes: it never runs twice.
            return Respond(await Commands.ExecuteCommandAsync<TCommand, TOutput>(command), statusMap);
        }

        // A deadlock aborts the command's transaction: it runs once more, in a fresh scope (each execution builds its
        // own), with what the first attempt recorded for the response forgotten.
        var sync = HttpContext.RequestServices.GetService<ISyncRequestAccessor>()?.Current;
        var logger = HttpContext.RequestServices.GetService<ILogger<FortunaController>>();
        var result = await SyncDeadlock.RetryOnceAsync(
            attempt =>
            {
                if (attempt > 1)
                {
                    sync?.BeginAttempt();
                }

                return Commands.ExecuteCommandAsync<TCommand, TOutput>(command);
            },
            logger);

        return Respond(result, statusMap);
    }

    /// <summary>
    ///     Whether the action's route is one the core also answers (<see cref="RetriedOnDeadlockAttribute" /> on the
    ///     action or its controller), whose command may run once more after a deadlock.
    /// </summary>
    private bool RetriedOnDeadlock =>
        ControllerContext.ActionDescriptor?.EndpointMetadata.OfType<RetriedOnDeadlockAttribute>().Any() == true;

    protected async Task<ActionResult<DataOutput<TOutput?>>> QueryAsync<TQuery, TOutput>(
        TQuery query,
        IReadOnlyDictionary<string, int>? statusMap = null)
        where TQuery : BaseQuery
        where TOutput : QueryOutput =>
        Respond(
            await Queries.ExecuteQueryAsync<TQuery, TOutput>(query, HttpContext.RequestAborted),
            statusMap);

    protected async Task<ActionResult<PaginatedOutput<TOutput>>> QueryPageAsync<TQuery, TOutput>(
        TQuery query)
        where TQuery : BaseQuery
        where TOutput : QueryOutput =>
        Respond(await Queries.ExecutePaginatedQueryAsync<TQuery, TOutput>(
            query,
            HttpContext.RequestAborted));

    /// <summary>
    ///     Resolves an envelope with <paramref name="statusMap" />, or the controller's map. A
    ///     controller whose envelopes can carry their status some other way overrides it.
    /// </summary>
    protected virtual ActionResult<DataOutput<T?>> Respond<T>(
        DataOutput<T?> result,
        IReadOnlyDictionary<string, int>? statusMap = null) =>
        WithRefusal(result, result.ToActionResult(statusMap: statusMap ?? StatusMap));

    /// <summary>
    ///     A billing or sync refusal carries its code in the failure envelope's <c>data</c> (<see cref="BillingRefusal" />,
    ///     <see cref="SyncRefusal" />), whatever the handler's output type: the answer keeps its status, messages and
    ///     errors. An output that carries its own refusal (<see cref="IBillingRefusalCarrier" />) gives it, with its byte
    ///     counts.
    /// </summary>
    private static ActionResult<DataOutput<T?>> WithRefusal<T>(
        DataOutput<T?> result,
        ActionResult<DataOutput<T?>> answer)
    {
        if (result.Success || answer.Result is not ObjectResult { StatusCode: { } status })
        {
            return answer;
        }

        var message = result.Errors.FirstOrDefault();
        if (((result.Data as IBillingRefusalCarrier)?.Refusal ?? BillingRefusal.ForMessage(message)) is { } billing)
        {
            return Refusal(billing, result, status);
        }

        return SyncRefusal.ForMessage(message) is { } sync ? Refusal(sync, result, status) : answer;
    }

    private static ObjectResult Refusal<TRefusal, T>(TRefusal refusal, DataOutput<T?> result, int status)
    {
        var body = DataOutput<TRefusal?>.New.WithData(refusal).WithErrors(result.Errors);
        body.AddMessages(result.Messages);

        return new ObjectResult(body) { StatusCode = status };
    }

    /// <summary>Resolves a page with the controller's map.</summary>
    protected ActionResult<PaginatedOutput<T>> Respond<T>(PaginatedOutput<T> result) =>
        result.ToActionResult(statusMap: StatusMap);
}

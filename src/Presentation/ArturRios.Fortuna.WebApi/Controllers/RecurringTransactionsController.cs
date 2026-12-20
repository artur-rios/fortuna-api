using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.WebApi.Filters;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Output;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Controllers;

[ApiController]
[Route("api/recurring-transactions")]
[RetriedOnDeadlock]
public sealed class RecurringTransactionsController : FortunaController
{
    private static readonly IReadOnlyDictionary<string, int> Statuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [RecurringTransactionMessages.RecordedSuccessfully] = StatusCodes.Status201Created,
            [RecurringTransactionMessages.RetrievedSuccessfully] = StatusCodes.Status200OK,
            [RecurringTransactionMessages.ListedSuccessfully] = StatusCodes.Status200OK,
            [RecurringTransactionMessages.InvalidPageNumber] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.InvalidPageSize] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.SortByUnsupported] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.MaterializedSuccessfully] = StatusCodes.Status200OK,
            [RecurringTransactionMessages.UpdatedSuccessfully] = StatusCodes.Status200OK,
            [RecurringTransactionMessages.DeletedSuccessfully] = StatusCodes.Status200OK,
            [RecurringTransactionMessages.FinancialAccountNotFound] = StatusCodes.Status404NotFound,
            [RecurringTransactionMessages.CreditCardNotFound] = StatusCodes.Status404NotFound,
            [RecurringTransactionMessages.CategoryNotFound] = StatusCodes.Status404NotFound,
            [RecurringTransactionMessages.NotFound] = StatusCodes.Status404NotFound,
            [RecurringTransactionMessages.ExactlyOneTargetRequired] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.CategoryIdRequired] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.DirectionInvalid] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.AmountPositive] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.AmountPrecisionInvalid] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.FrequencyInvalid] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.StartsOnRequired] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.DateRangeInvalid] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.DescriptionTooLong] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.CounterpartyTooLong] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.OwnerImmutable] = StatusCodes.Status400BadRequest,
            [RecurringTransactionMessages.IdRequired] = StatusCodes.Status400BadRequest
        });

    protected override IReadOnlyDictionary<string, int> StatusMap => Statuses;

    [HttpGet]
    [AllowedQuery("PageNumber", "PageSize", "Active", "IncludeDeleted", "SortBy", "Descending")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<PaginatedOutput<RecurringTransactionOutput>>> List(
        [FromQuery] ListRecurringTransactionsQuery query)
    {
        return await QueryPageAsync<
            ListRecurringTransactionsQuery,
            RecurringTransactionOutput>(query);
    }

    [HttpGet("{id:guid}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<RecurringTransactionOutput?>>> GetById(Guid id)
    {
        return await QueryAsync<
            GetRecurringTransactionByIdQuery,
            RecurringTransactionOutput>(new GetRecurringTransactionByIdQuery { Id = id });
    }

    [HttpPost]
    [RoleRequirement((int)HeimdallRoles.User)]
    [ProducesResponseType(typeof(DataOutput<DefineRecurringTransactionCommandOutput?>),
        StatusCodes.Status201Created)]
    public async Task<ActionResult<DataOutput<DefineRecurringTransactionCommandOutput?>>> Define(
        [FromBody] DefineRecurringTransactionCommand command)
    {
        return await SendAsync<
            DefineRecurringTransactionCommand,
            DefineRecurringTransactionCommandOutput>(command);
    }

    [HttpPut("{id:guid}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<UpdateRecurringTransactionCommandOutput?>>> Update(
        Guid id,
        [FromBody] UpdateRecurringTransactionCommand command)
    {
        command.Id = id;

        return await SendAsync<
            UpdateRecurringTransactionCommand,
            UpdateRecurringTransactionCommandOutput>(command);
    }

    [HttpDelete("{id:guid}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<RecurringTransactionLifecycleCommandOutput?>>> Delete(Guid id)
    {
        return await SendAsync<
            DeleteRecurringTransactionCommand,
            RecurringTransactionLifecycleCommandOutput>(new DeleteRecurringTransactionCommand { Id = id });
    }

    [HttpPost("materialize")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<MaterializeRecurringTransactionsCommandOutput?>>> Materialize(
        [FromBody] MaterializeRecurringTransactionsCommand command)
    {
        return await SendAsync<
            MaterializeRecurringTransactionsCommand,
            MaterializeRecurringTransactionsCommandOutput>(command);
    }
}

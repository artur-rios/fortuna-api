using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.WebApi.Filters;
using ArturRios.Fortuna.WebApi.Requests;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Output;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Controllers;

[ApiController]
[Route("api/transactions")]
[RetriedOnDeadlock]
public sealed class TransactionsController(
    UploadLimits uploadLimits) : FortunaController
{
    private static readonly IReadOnlyDictionary<string, int> Statuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [TransactionMessages.RecordedSuccessfully] = StatusCodes.Status201Created,
            [TransactionMessages.UpdatedSuccessfully] = StatusCodes.Status200OK,
            [TransactionMessages.ReconciledSuccessfully] = StatusCodes.Status200OK,
            [TransactionMessages.UnreconciledSuccessfully] = StatusCodes.Status200OK,
            [TransactionMessages.DeletedSuccessfully] = StatusCodes.Status200OK,
            [TransactionMessages.RestoredSuccessfully] = StatusCodes.Status200OK,
            [TransactionMessages.HardDeletedSuccessfully] = StatusCodes.Status200OK,
            [TransactionMessages.FinancialAccountNotFound] = StatusCodes.Status404NotFound,
            [TransactionMessages.CreditCardNotFound] = StatusCodes.Status404NotFound,
            [TransactionMessages.CategoryNotFound] = StatusCodes.Status404NotFound,
            [TransactionMessages.CurrencyNotSupported] = StatusCodes.Status400BadRequest,
            [TransactionMessages.ConvertedAmountTooSmall] = StatusCodes.Status400BadRequest,
            [TransactionMessages.AmountPositive] = StatusCodes.Status400BadRequest,
            [TransactionMessages.AmountPrecisionInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.OccurredOnRequired] = StatusCodes.Status400BadRequest,
            [TransactionMessages.OccurredOnTooFarInFuture] = StatusCodes.Status400BadRequest,
            [TransactionMessages.DirectionInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.ExactlyOneTargetRequired] = StatusCodes.Status400BadRequest,
            [TransactionMessages.CategoryIdRequired] = StatusCodes.Status400BadRequest,
            [TransactionMessages.CurrencyInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.DescriptionTooLong] = StatusCodes.Status400BadRequest,
            [TransactionMessages.CounterpartyTooLong] = StatusCodes.Status400BadRequest,
            [TransactionMessages.TooManyTags] = StatusCodes.Status400BadRequest,
            [TransactionMessages.TagRequired] = StatusCodes.Status400BadRequest,
            [TransactionMessages.TagTooLong] = StatusCodes.Status400BadRequest,
            [TransactionMessages.OwnerImmutable] = StatusCodes.Status400BadRequest,
            [TransactionMessages.TransactionTargetImmutable] = StatusCodes.Status400BadRequest,
            [TransactionMessages.TransactionCurrencyImmutable] = StatusCodes.Status400BadRequest,
            [TransactionMessages.SettledStatementFrozen] = StatusCodes.Status409Conflict,
            [TransactionMessages.TransferFieldsRestricted] = StatusCodes.Status400BadRequest,
            [TransactionMessages.InstallmentFieldsRestricted] = StatusCodes.Status400BadRequest,
            [TransactionMessages.RestoreRequiresSoftDeletion] = StatusCodes.Status409Conflict,
            [TransactionMessages.HardDeleteRequiresSoftDeletion] = StatusCodes.Status409Conflict,
            [TransactionMessages.NotFound] = StatusCodes.Status404NotFound,
            [TransactionMessages.ImportedRecordNotFound] = StatusCodes.Status404NotFound,
            [TransactionMessages.AlreadyReconciled] = StatusCodes.Status409Conflict,
            [TransactionMessages.NotReconciled] = StatusCodes.Status409Conflict,
            [TransactionMessages.ImportedRecordAlreadyMatched] = StatusCodes.Status409Conflict,
            [TransactionMessages.TransactionIdRequired] = StatusCodes.Status400BadRequest,
            [TransactionMessages.InvalidPageNumber] = StatusCodes.Status400BadRequest,
            [TransactionMessages.InvalidPageSize] = StatusCodes.Status400BadRequest,
            [TransactionMessages.DateRangeInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.FinancialAccountIdInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.CreditCardIdInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.CategoryFilterIdInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.TagIdInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.CounterpartyIdInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.MinimumAmountInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.MaximumAmountInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.AmountRangeInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.SearchTextTooLong] = StatusCodes.Status400BadRequest,
            [TransactionMessages.DisplayCurrencyInvalid] = StatusCodes.Status400BadRequest,
            [TransactionMessages.SortByUnsupported] = StatusCodes.Status400BadRequest,
            [AttachmentMessages.AttachedSuccessfully] = StatusCodes.Status201Created,
            [AttachmentMessages.ListedSuccessfully] = StatusCodes.Status200OK,
            [AttachmentMessages.InvalidPageNumber] = StatusCodes.Status400BadRequest,
            [AttachmentMessages.InvalidPageSize] = StatusCodes.Status400BadRequest,
            [AttachmentMessages.TransactionNotFound] = StatusCodes.Status404NotFound,
            [AttachmentMessages.FileRequired] = StatusCodes.Status400BadRequest,
            [AttachmentMessages.FileNameRequired] = StatusCodes.Status400BadRequest,
            [AttachmentMessages.FileNameTooLong] = StatusCodes.Status400BadRequest,
            [AttachmentMessages.PersistenceFailed] = StatusCodes.Status500InternalServerError,
            [TagMessages.AttachedSuccessfully] = StatusCodes.Status200OK,
            [TagMessages.AlreadyAttached] = StatusCodes.Status200OK,
            [TagMessages.DetachedSuccessfully] = StatusCodes.Status200OK,
            [TagMessages.AlreadyDetached] = StatusCodes.Status200OK,
            [TagMessages.AssignmentNotFound] = StatusCodes.Status404NotFound,
            [TagMessages.TransactionIdInvalid] = StatusCodes.Status400BadRequest,
            [TagMessages.TagIdInvalid] = StatusCodes.Status400BadRequest,
            [TagMessages.MaximumExceeded] = StatusCodes.Status400BadRequest
        });

    protected override IReadOnlyDictionary<string, int> StatusMap => Statuses;

    [HttpGet]
    [AllowedQuery(
        "PageNumber", "PageSize", "From", "To", "FinancialAccountId", "CreditCardId", "CategoryId", "TagId",
        "CounterpartyId", "Direction", "MinimumAmount", "MaximumAmount", "Text", "IncludeDeleted",
        "DeletedOnly", "DisplayCurrencyCode", "FigureDate", "SortBy", "Descending")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<TransactionSearchOutput?>>> Search(
        [FromQuery] SearchTransactionsQuery query)
    {
        return await QueryAsync<
            SearchTransactionsQuery,
            TransactionSearchOutput>(query);
    }

    [HttpGet("{id:guid}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<TransactionOutput?>>> GetById(
        Guid id,
        [FromQuery] bool includeDeleted = false)
    {
        return await QueryAsync<
            GetTransactionByIdQuery,
            TransactionOutput>(new GetTransactionByIdQuery
            {
                Id = id,
                IncludeDeleted = includeDeleted
            });
    }

    [HttpPost]
    [RoleRequirement((int)HeimdallRoles.User)]
    [ProducesResponseType(typeof(DataOutput<RecordTransactionCommandOutput?>),
        StatusCodes.Status201Created)]
    public async Task<ActionResult<DataOutput<RecordTransactionCommandOutput?>>> Record(
        [FromBody] RecordTransactionCommand command)
    {
        return await SendAsync<
            RecordTransactionCommand,
            RecordTransactionCommandOutput>(command);
    }

    [HttpGet("{id:guid}/attachments")]
    [AllowedQuery("PageNumber", "PageSize", "IncludeDeleted")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<PaginatedOutput<AttachmentOutput>>> ListAttachments(
        Guid id,
        [FromQuery] ListTransactionAttachmentsRequest request)
    {
        var query = new ListTransactionAttachmentsQuery
        {
            TransactionId = id,
            IncludeDeleted = request.IncludeDeleted,
            PageNumber = request.PageNumber,
            PageSize = request.PageSize
        };

        return await QueryPageAsync<
            ListTransactionAttachmentsQuery,
            AttachmentOutput>(query);
    }

    [HttpPost("{id:guid}/attachments")]
    [Consumes("multipart/form-data")]
    [UploadLimit(UploadKind.Attachment)]
    [RoleRequirement((int)HeimdallRoles.User)]
    [BillingGate(BillingGates.AttachmentQuota)]
    [ProducesResponseType(typeof(DataOutput<AttachDocumentCommandOutput?>),
        StatusCodes.Status201Created)]
    public async Task<ActionResult<DataOutput<AttachDocumentCommandOutput?>>> AttachDocument(
        Guid id,
        [FromForm] AttachDocumentRequest request)
    {
        var file = await UploadedFile.ReadAsync(
            request.File,
            uploadLimits.MaximumFileBytes(UploadKind.Attachment),
            HttpContext.RequestAborted);
        if (file.TooLarge)
        {
            return BadRequest(DataOutput<AttachDocumentCommandOutput?>.New
                .WithError(uploadLimits.FileTooLarge(UploadKind.Attachment)));
        }

        var command = new AttachDocumentCommand
        {
            TransactionId = id,
            FileName = Path.GetFileName(file.FileName),
            ContentType = file.ContentType,
            Content = file.Content
        };

        return await SendAsync<
            AttachDocumentCommand,
            AttachDocumentCommandOutput>(command);
    }

    [HttpPut("{id:guid}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<UpdateTransactionCommandOutput?>>> Update(
        Guid id,
        [FromBody] UpdateTransactionCommand command)
    {
        command.Id = id;

        return await SendAsync<
            UpdateTransactionCommand,
            UpdateTransactionCommandOutput>(command);
    }

    [HttpPost("{id:guid}/tags/{tagId:guid}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<TransactionTagCommandOutput?>>> AttachTag(
        Guid id,
        Guid tagId)
    {
        return await SendAsync<
            AttachTransactionTagCommand,
            TransactionTagCommandOutput>(new AttachTransactionTagCommand
            {
                Id = id,
                TagId = tagId
            });
    }

    [HttpDelete("{id:guid}/tags/{tagId:guid}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<TransactionTagCommandOutput?>>> DetachTag(
        Guid id,
        Guid tagId)
    {
        return await SendAsync<
            DetachTransactionTagCommand,
            TransactionTagCommandOutput>(new DetachTransactionTagCommand
            {
                Id = id,
                TagId = tagId
            });
    }

    [HttpPost("{id:guid}/reconcile")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<ReconcileTransactionCommandOutput?>>> Reconcile(
        Guid id,
        [FromBody] ReconcileTransactionCommand command)
    {
        command.Id = id;

        return await SendAsync<
            ReconcileTransactionCommand,
            ReconcileTransactionCommandOutput>(command);
    }

    [HttpDelete("{id:guid}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<TransactionLifecycleCommandOutput?>>> Delete(Guid id)
    {
        return await SendAsync<
            DeleteTransactionCommand,
            TransactionLifecycleCommandOutput>(new DeleteTransactionCommand { Id = id });
    }

    [HttpPost("{id:guid}/restore")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<TransactionLifecycleCommandOutput?>>> Restore(Guid id)
    {
        return await SendAsync<
            RestoreTransactionCommand,
            TransactionLifecycleCommandOutput>(new RestoreTransactionCommand { Id = id });
    }

    [HttpDelete("{id:guid}/hard")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<TransactionLifecycleCommandOutput?>>> HardDelete(
        Guid id)
    {
        return await SendAsync<
            HardDeleteTransactionCommand,
            TransactionLifecycleCommandOutput>(new HardDeleteTransactionCommand { Id = id });
    }
}

public sealed class AttachDocumentRequest
{
    public IFormFile? File { get; set; }
}

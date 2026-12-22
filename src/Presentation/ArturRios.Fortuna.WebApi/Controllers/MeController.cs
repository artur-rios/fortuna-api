using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.WebApi.Filters;
using ArturRios.Fortuna.WebApi.OpenApi;
using ArturRios.Fortuna.WebApi.Requests;
using ArturRios.Fortuna.WebApi.Sync;
using ArturRios.Output;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Controllers;

[ApiController]
[Route("api/me")]
public sealed class MeController(UploadLimits uploadLimits) : FortunaController
{
    private static readonly IReadOnlyDictionary<string, int> Statuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [UserErasureMessages.ConfirmationInvalid] = StatusCodes.Status400BadRequest,
            [UserErasureMessages.UserNotFound] = StatusCodes.Status404NotFound,
            [BillingMessages.BillingUnavailable] = StatusCodes.Status503ServiceUnavailable,
            [PersonalDataExportMessages.NotFound] = StatusCodes.Status404NotFound,
            [PersonalDataExportMessages.Expired] = StatusCodes.Status404NotFound,
            [PersonalDataExportMessages.FileNotFound] = StatusCodes.Status404NotFound,
            [ProcessingConsentMessages.UnknownPurpose] = StatusCodes.Status400BadRequest,
            [ProcessingConsentMessages.VersionRequired] = StatusCodes.Status400BadRequest,
            [ProcessingConsentMessages.VersionNotCurrent] = StatusCodes.Status400BadRequest,
            [ProcessingConsentMessages.NotFound] = StatusCodes.Status404NotFound,
            [ArchiveImportMessages.NotFound] = StatusCodes.Status404NotFound,
            [ArchiveImportMessages.Expired] = StatusCodes.Status404NotFound
        });

    private static readonly IReadOnlyDictionary<string, int> DataExportRequestStatuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [PersonalDataExportMessages.Accepted] = StatusCodes.Status202Accepted
        });

    private static readonly IReadOnlyDictionary<string, int> DataImportRequestStatuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [ArchiveImportMessages.Accepted] = StatusCodes.Status202Accepted,
            [ArchiveImportMessages.ModeInvalid] = StatusCodes.Status400BadRequest,
            [ArchiveImportMessages.ArchiveRequired] = StatusCodes.Status400BadRequest,
            [ArchiveImportMessages.AccountNotEmpty] = StatusCodes.Status409Conflict,
            [ArchiveImportMessages.AttachmentQuotaExceeded] = StatusCodes.Status413PayloadTooLarge,
            [ArchiveImportMessages.FileTooLarge] = StatusCodes.Status413PayloadTooLarge,
            [ArchiveImportMessages.StorageUnavailable] = StatusCodes.Status503ServiceUnavailable,
            [UserErasureMessages.UserNotFound] = StatusCodes.Status404NotFound
        });

    protected override IReadOnlyDictionary<string, int> StatusMap => Statuses;

    [HttpGet]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<UserProfileOutput?>>> Get()
    {
        return await QueryAsync<GetMyProfileQuery, UserProfileOutput>(
            new GetMyProfileQuery());
    }

    [HttpPost("erasure")]
    [RoleRequirement((int)HeimdallRoles.User)]
    [ProducesResponseType<DataOutput<EraseUserCommandOutput>>(StatusCodes.Status200OK)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DataOutput<EraseUserCommandOutput?>>> Erase(
        [FromBody] EraseUserCommand command)
    {
        command.IsSelfService = true;

        return await SendAsync<
            EraseUserCommand,
            EraseUserCommandOutput>(command);
    }

    [RetriedOnDeadlock]
    [HttpPost("data-export")]
    [RoleRequirement((int)HeimdallRoles.User, (int)HeimdallRoles.SystemAdmin)]
    [ProducesResponseType(typeof(DataOutput<RequestPersonalDataExportCommandOutput?>),
        StatusCodes.Status202Accepted)]
    public async Task<ActionResult<DataOutput<RequestPersonalDataExportCommandOutput?>>> RequestDataExport()
    {
        var command = new RequestPersonalDataExportCommand
        {
            CorrelationId = HttpContext.TraceIdentifier
        };

        return await SendAsync<
            RequestPersonalDataExportCommand,
            RequestPersonalDataExportCommandOutput>(command, DataExportRequestStatuses);
    }

    [HttpGet("data-export/{jobId:guid}")]
    [RoleRequirement((int)HeimdallRoles.User, (int)HeimdallRoles.SystemAdmin)]
    [ProducesResponseType(typeof(DataOutput<PersonalDataExportQueryOutput?>),
        StatusCodes.Status200OK)]
    [ProducesFile(StatusCodes.Status200OK, "application/zip",
        Description = "The job's report (JSON) until the archive is ready; the ZIP archive once it is.",
        Ranges = true)]
    public async Task<IActionResult> GetDataExport(Guid jobId)
    {
        var result = await Queries.ExecuteQueryAsync<
            GetPersonalDataExportQuery,
            PersonalDataExportQueryOutput>(
            new GetPersonalDataExportQuery { JobId = jobId },
            HttpContext.RequestAborted);
        if (result.Success && result.Data?.Content is not null)
        {
            return File(
                result.Data.Content,
                result.Data.ContentType!,
                result.Data.FileName,
                enableRangeProcessing: true);
        }

        var response = Respond(result);

        return response.Result ?? Ok(response.Value);
    }

    /// <summary>
    ///     Restores a personal-data archive into the caller's account (UC-92): <c>mode</c> <c>empty</c> refuses an
    ///     account that holds records, <c>replace</c> removes them first. Answers a job handle; the restore runs in the
    ///     background, all or nothing.
    /// </summary>
    [RetriedOnDeadlock]
    [HttpPost("data-import")]
    [Consumes("multipart/form-data")]
    [UploadLimit(UploadKind.ArchiveImport)]
    [RoleRequirement((int)HeimdallRoles.User, (int)HeimdallRoles.SystemAdmin)]
    [ProducesResponseType(typeof(DataOutput<RequestPersonalDataImportCommandOutput?>),
        StatusCodes.Status202Accepted)]
    [ProducesResponseType<DataOutput<BillingRefusal>>(StatusCodes.Status413PayloadTooLarge)]
    public async Task<ActionResult<DataOutput<RequestPersonalDataImportCommandOutput?>>> RequestDataImport(
        [FromForm] RequestPersonalDataImportRequest request)
    {
        if (request.Archive is { } file && file.Length > uploadLimits.MaximumFileBytes(UploadKind.ArchiveImport))
        {
            return StatusCode(
                StatusCodes.Status413PayloadTooLarge,
                DataOutput<RequestPersonalDataImportCommandOutput?>.New.WithError(ArchiveImportMessages.FileTooLarge));
        }

        await using var archive = request.Archive?.OpenReadStream();
        var command = new RequestPersonalDataImportCommand
        {
            Mode = request.Mode,
            Archive = archive,
            CorrelationId = HttpContext.TraceIdentifier
        };

        return await SendAsync<
            RequestPersonalDataImportCommand,
            RequestPersonalDataImportCommandOutput>(command, DataImportRequestStatuses);
    }

    [HttpGet("data-import/{jobId:guid}")]
    [RoleRequirement((int)HeimdallRoles.User, (int)HeimdallRoles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<PersonalDataImportQueryOutput?>>> GetDataImport(Guid jobId)
    {
        return await QueryAsync<GetPersonalDataImportQuery, PersonalDataImportQueryOutput>(
            new GetPersonalDataImportQuery { JobId = jobId });
    }

    [HttpGet("consents")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<ProcessingConsentQueryOutput?>>> GetConsents()
    {
        return await QueryAsync<
            GetMyProcessingConsentsQuery,
            ProcessingConsentQueryOutput>(new GetMyProcessingConsentsQuery());
    }

    [HttpPost("consents")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<GrantProcessingConsentCommandOutput?>>> GrantConsent(
        [FromBody] GrantProcessingConsentCommand command)
    {
        return await SendAsync<
            GrantProcessingConsentCommand,
            GrantProcessingConsentCommandOutput>(command);
    }

    [HttpDelete("consents/{purpose}")]
    [RoleRequirement((int)HeimdallRoles.User)]
    public async Task<ActionResult<DataOutput<WithdrawProcessingConsentCommandOutput?>>> WithdrawConsent(
        string purpose)
    {
        return await SendAsync<
            WithdrawProcessingConsentCommand,
            WithdrawProcessingConsentCommandOutput>(new WithdrawProcessingConsentCommand
            {
                Purpose = purpose
            });
    }
}

/// <summary>The form of <c>POST /api/me/data-import</c>.</summary>
public sealed class RequestPersonalDataImportRequest
{
    /// <summary>The personal-data archive, as <c>GET /api/me/data-export/{jobId}</c> gave it.</summary>
    public IFormFile? Archive { get; set; }

    /// <summary><c>empty</c> or <c>replace</c>.</summary>
    public string? Mode { get; set; }
}

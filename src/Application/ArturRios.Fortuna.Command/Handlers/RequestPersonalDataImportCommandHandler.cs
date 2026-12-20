using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Jobs;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Handlers;

/// <summary>
///     Accepts an archive import (UC-92): what can be decided at once is, before anything is stored (an account that is
///     not empty in <c>empty</c> mode, AF-01; attachments past the plan's allowance, AF-03); the archive is then stored
///     and the import queued, answered by a job handle.
/// </summary>
public sealed class RequestPersonalDataImportCommandHandler(
    ICurrentProfileResolver profileResolver,
    IRequestActorAccessor actors,
    IDataImportStore imports,
    IPersonalDataArchiveInspector inspector,
    IAttachmentStore storage,
    IBackgroundJobQueue queue,
    ISubscriptionStore subscriptions,
    BillingOptions billing,
    TimeProvider timeProvider,
    ILogger<RequestPersonalDataImportCommandHandler> logger)
    : ICommandHandlerAsync<RequestPersonalDataImportCommand, RequestPersonalDataImportCommandOutput>
{
    public async Task<DataOutput<RequestPersonalDataImportCommandOutput?>> HandleAsync(
        RequestPersonalDataImportCommand command,
        CancellationToken cancellationToken = default)
    {
        var profile = await profileResolver.ResolveAsync();
        var owner = profile is null ? null : await imports.FindOwnerAsync(profile.Id, cancellationToken);
        if (owner is null)
        {
            return Failure(UserErasureMessages.UserNotFound);
        }

        var mode = command.Mode == RequestPersonalDataImportCommand.ReplaceMode
            ? DataImportMode.Replace
            : DataImportMode.Empty;
        if (mode == DataImportMode.Empty && owner.HoldsRecords)
        {
            return Failure(ArchiveImportMessages.AccountNotEmpty);
        }

        var archive = command.Archive!;
        var refusal = await QuotaRefusalAsync(owner.UserId, mode, archive, cancellationToken);
        if (refusal is not null)
        {
            return DataOutput<RequestPersonalDataImportCommandOutput?>.New
                .WithData(new RequestPersonalDataImportCommandOutput { Refusal = refusal })
                .WithError(ArchiveImportMessages.AttachmentQuotaExceeded);
        }

        var importId = Guid.NewGuid();
        var storageKey = PersonalDataImportJob.StorageKey(owner.UserPublicId, importId);
        archive.Position = 0;
        try
        {
            await storage.WriteAsync(storageKey, archive, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Could not store the archive of import {ImportId}", importId);
            await TryDeleteAsync(storageKey);

            return Failure(ArchiveImportMessages.StorageUnavailable);
        }

        QueueDataImportResult queued;
        try
        {
            queued = await imports.QueueAsync(
                new QueueDataImportRequest(
                    importId,
                    owner.UserId,
                    mode,
                    storageKey,
                    SynchronizationGate.IsGated(actors.Actor),
                    command.CorrelationId,
                    timeProvider.GetUtcNow()),
                CancellationToken.None);
        }
        catch
        {
            // Nothing refers to the stored archive.
            await TryDeleteAsync(storageKey);
            throw;
        }

        await queue.EnqueueAsync(queued.BackgroundJobId, CancellationToken.None);

        return DataOutput<RequestPersonalDataImportCommandOutput?>.New
            .WithData(new RequestPersonalDataImportCommandOutput
            {
                JobId = queued.ImportId,
                Mode = mode == DataImportMode.Replace
                    ? RequestPersonalDataImportCommand.ReplaceMode
                    : RequestPersonalDataImportCommand.EmptyMode,
                Status = DataImportStatus.Pending
            })
            .WithMessage(ArchiveImportMessages.Accepted);
    }

    /// <summary>
    ///     FR-BL-14 under <see cref="ArchiveImportQuota" />, the rule the job applies too: the attachments the archive's ZIP
    ///     declares, plus in <c>empty</c> mode what the account stores (replace mode removes it), must fit the plan's
    ///     allowance. The declared sizes may understate the files; the job checks the records again.
    /// </summary>
    private async Task<BillingRefusal?> QuotaRefusalAsync(
        long userId,
        DataImportMode mode,
        Stream archive,
        CancellationToken cancellationToken)
    {
        var billed = SynchronizationGate.IsGated(actors.Actor);
        if (!billing.PaymentsEnabled || !billed)
        {
            return null;
        }

        var allowance = ArchiveImportQuota.Allowance(
            billing,
            billed,
            await subscriptions.FindByUserAsync(userId, cancellationToken));
        if (allowance is null)
        {
            return null;
        }

        archive.Position = 0;
        var declared = inspector.DeclaredAttachmentBytes(archive);
        if (declared is null)
        {
            // Not a ZIP this server reads: the job refuses it with its reason.
            return null;
        }

        var stored = mode == DataImportMode.Empty
            ? (await subscriptions.UsageAsync(userId, cancellationToken)).AttachmentBytes
            : 0;
        var allowed = allowance.Value;

        return declared.Value > allowed - stored
            ? new BillingRefusal
            {
                Code = BillingRefusal.AttachmentQuota,
                StoredBytes = stored,
                AllowedBytes = allowed
            }
            : null;
    }

    private async Task TryDeleteAsync(string storageKey)
    {
        try
        {
            await storage.DeleteAsync(storageKey, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not delete the uploaded archive {StorageKey}", storageKey);
        }
    }

    private static DataOutput<RequestPersonalDataImportCommandOutput?> Failure(string error) =>
        DataOutput<RequestPersonalDataImportCommandOutput?>.New.WithError(error);
}

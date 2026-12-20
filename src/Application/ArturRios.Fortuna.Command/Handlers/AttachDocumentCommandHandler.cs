using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Handlers;

public sealed class AttachDocumentCommandHandler(
    ICurrentProfileResolver profileResolver,
    IAttachmentMetadataStore metadata,
    IAttachmentStore storage,
    TimeProvider timeProvider,
    ILogger<AttachDocumentCommandHandler> logger)
    : ICommandHandlerAsync<AttachDocumentCommand, AttachDocumentCommandOutput>
{
    public async Task<DataOutput<AttachDocumentCommandOutput?>> HandleAsync(
        AttachDocumentCommand command,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<AttachDocumentCommandOutput?>.New;
        var profile = await profileResolver.ResolveAsync();
        if (profile is null)
        {
            return output.WithError(AttachmentMessages.ProfileNotFound);
        }

        if (!await metadata.IsOwnedLiveTransactionAsync(
                profile.Id,
                command.TransactionId,
                cancellationToken))
        {
            return output.WithError(AttachmentMessages.TransactionNotFound);
        }

        try
        {
            if (!await storage.IsHealthyAsync(cancellationToken))
            {
                return output.WithError(AttachmentMessages.StorageUnavailable);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Attachment storage health check failed");

            return output.WithError(AttachmentMessages.StorageUnavailable);
        }

        var key = $"attachments/{profile.Id:N}/{Guid.NewGuid():N}";
        try
        {
            await using var content = new MemoryStream(command.Content, writable: false);
            await storage.WriteAsync(key, content, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Attachment storage write failed");
            await TryDeleteAsync(key);

            return output.WithError(AttachmentMessages.StorageUnavailable);
        }

        AttachmentMetadataResult result;
        try
        {
            result = await metadata.CreateAsync(
                new AttachmentMetadataWrite(
                    profile.Id,
                    command.TransactionId,
                    command.FileName.Trim(),
                    command.ContentType.Trim().ToLowerInvariant(),
                    command.Content.LongLength,
                    key,
                    timeProvider.GetUtcNow()),
                cancellationToken);
        }
        catch (Exception exception) when (SyncDeadlock.IsDeadlock(exception))
        {
            // The request runs the command once more (a new key is written then): this attempt's object goes.
            await TryDeleteAsync(key);
            throw;
        }
        catch (Exception exception) when (SyncVersionMismatchException.IsIn(exception))
        {
            // The transaction moved past the version the request expected (412 changed-since): nothing is kept.
            await TryDeleteAsync(key);
            throw;
        }
        catch (Exception exception) when (AssignedIdTakenException.IsIn(exception))
        {
            // The assigned id names another record (409 id-taken): nothing is kept.
            await TryDeleteAsync(key);
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Attachment metadata persistence failed");
            await TryDeleteAsync(key);

            return output.WithError(AttachmentMessages.PersistenceFailed);
        }

        if (result.Outcome != AttachmentMetadataOutcome.Succeeded || result.Attachment is null)
        {
            await TryDeleteAsync(key);

            return output.WithError(AttachmentMessages.TransactionNotFound);
        }

        if (result.Existing)
        {
            // A repeated upload: the attachment already has its object, so the one just written goes.
            await TryDeleteAsync(key);
        }

        var attachment = result.Attachment;

        return output
            .WithData(new AttachDocumentCommandOutput
            {
                Id = attachment.Id,
                TransactionId = attachment.TransactionId,
                FileName = attachment.FileName,
                ContentType = attachment.ContentType,
                SizeInBytes = attachment.SizeInBytes,
                CreatedAt = attachment.CreatedAt
            })
            .WithMessage(AttachmentMessages.AttachedSuccessfully);
    }

    private async Task TryDeleteAsync(string key)
    {
        try
        {
            // Compensation runs to completion even when the request was cancelled, so a written
            // object is never left behind without its metadata.
            await storage.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to compensate attachment storage write");
        }
    }
}

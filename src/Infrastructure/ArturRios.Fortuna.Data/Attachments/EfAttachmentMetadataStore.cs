using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Domain.Attachments;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Sync;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Attachments;

public sealed class EfAttachmentMetadataStore(AppDbContext context, ISyncRequestAccessor? syncRequests = null)
    : IAttachmentMetadataStore, IAttachmentMetadataReader
{
    public Task<AttachmentReadSnapshot?> FindOwnedAsync(
        Guid userId,
        Guid attachmentId,
        CancellationToken cancellationToken) => context.Attachments
        .Where(attachment => attachment.PublicId == attachmentId &&
            attachment.Transaction.User.PublicId == userId &&
            !attachment.IsDeleted)
        .Select(attachment => new AttachmentReadSnapshot(
            attachment.PublicId,
            attachment.FileName,
            attachment.ContentType,
            attachment.SizeInBytes,
            attachment.StorageKey))
        .SingleOrDefaultAsync(cancellationToken);

    public Task<bool> IsOwnedTransactionAsync(
        Guid userId,
        Guid transactionId,
        CancellationToken cancellationToken) => context.FinancialTransactions.AnyAsync(
            transaction => transaction.PublicId == transactionId &&
                transaction.User.PublicId == userId,
            cancellationToken);

    public IQueryable<AttachmentListSnapshot> QueryForTransaction(
        Guid userId,
        Guid transactionId) => context.Attachments
        .AsNoTracking()
        .Where(attachment => attachment.Transaction.PublicId == transactionId &&
            attachment.Transaction.User.PublicId == userId)
        .Select(attachment => new AttachmentListSnapshot
        {
            Id = attachment.PublicId,
            TransactionId = attachment.Transaction.PublicId,
            FileName = attachment.FileName,
            ContentType = attachment.ContentType,
            SizeInBytes = attachment.SizeInBytes,
            IsDeleted = attachment.IsDeleted,
            CreatedAt = attachment.CreatedAt,
            UpdatedAt = attachment.UpdatedAt
        });

    public Task<bool> IsOwnedLiveTransactionAsync(
        Guid userId,
        Guid transactionId,
        CancellationToken cancellationToken) => context.FinancialTransactions.AnyAsync(
            transaction => transaction.PublicId == transactionId &&
                transaction.User.PublicId == userId &&
                !transaction.IsDeleted,
            cancellationToken);

    public async Task<AttachmentMetadataResult> CreateAsync(
        AttachmentMetadataWrite write,
        CancellationToken cancellationToken)
    {
        var transaction = await context.FinancialTransactions
            .SingleOrDefaultAsync(item => item.PublicId == write.TransactionId &&
                item.User.PublicId == write.UserId &&
                !item.IsDeleted,
                cancellationToken);
        if (transaction is null)
        {
            return new AttachmentMetadataResult(AttachmentMetadataOutcome.TransactionNotFound);
        }

        var ids = AssignedIds.Of(syncRequests);
        if (await AssignedIdentifiers.FindExistingAsync<Attachment>(
                context, ids, transaction.UserId, cancellationToken) is { } repeated)
        {
            if (repeated.TransactionId != transaction.Id)
            {
                // The id names the account's attachment of another transaction: another record, not this one.
                throw new AssignedIdTakenException(repeated.PublicId);
            }

            // A repeated upload (FR-SY-12): the attachment as it is; the caller drops the object it just wrote.
            return new AttachmentMetadataResult(
                AttachmentMetadataOutcome.Succeeded,
                Snapshot(repeated),
                Existing: true);
        }

        var attachment = new Attachment(
            transaction,
            write.FileName,
            write.ContentType,
            write.SizeInBytes,
            write.StorageKey,
            write.CreatedAt);
        AssignedIdentifiers.Apply(attachment, ids, SyncRoles.Id);
        context.Attachments.Add(attachment);
        await context.SaveChangesAsync(cancellationToken);

        return new AttachmentMetadataResult(AttachmentMetadataOutcome.Succeeded, Snapshot(attachment));
    }

    private static AttachmentSnapshot Snapshot(Attachment attachment) => new(
        attachment.PublicId,
        attachment.Transaction.PublicId,
        attachment.FileName,
        attachment.ContentType,
        attachment.SizeInBytes,
        attachment.CreatedAt);
}

using ArturRios.Fortuna.Command.Handlers;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Input.Validation;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Command.Tests;

public sealed class AttachDocumentCommandHandlerTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 9, 6, 23, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid TransactionId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [UnitFact]
    public async Task GivenValidOwnedTransaction_WhenDocumentAttached_ThenObjectAndMetadataAreSaved()
    {
        var metadata = new StubMetadataStore();
        var storage = new StubAttachmentStore();

        var result = await Handler(metadata, storage).HandleAsync(Command());

        Assert.True(result.Success);
        Assert.Equal(TransactionId, result.Data?.TransactionId);
        Assert.Equal("receipt.pdf", result.Data?.FileName);
        Assert.Equal("application/pdf", result.Data?.ContentType);
        Assert.Equal(8, result.Data?.SizeInBytes);
        Assert.Equal("%PDF-1.7"u8.ToArray(), storage.WrittenContent);
        Assert.Equal(storage.WrittenKey, metadata.Write?.StorageKey);
        Assert.Null(storage.DeletedKey);
    }

    [UnitFact]
    public async Task GivenForeignOrDeletedTransaction_WhenDocumentAttached_ThenItIsHiddenAndNothingIsStored()
    {
        var metadata = new StubMetadataStore { IsOwned = false };
        var storage = new StubAttachmentStore();

        var result = await Handler(metadata, storage).HandleAsync(Command());

        Assert.False(result.Success);
        Assert.Contains(AttachmentMessages.TransactionNotFound, result.Errors);
        Assert.Null(storage.WrittenKey);
        Assert.Null(metadata.Write);
    }

    [UnitFact]
    public async Task GivenUnavailableStorage_WhenDocumentAttached_ThenServiceUnavailableIsReturnedWithoutMetadata()
    {
        var metadata = new StubMetadataStore();
        var storage = new StubAttachmentStore { Healthy = false };

        var result = await Handler(metadata, storage).HandleAsync(Command());

        Assert.False(result.Success);
        Assert.Contains(AttachmentMessages.StorageUnavailable, result.Errors);
        Assert.Null(storage.WrittenKey);
        Assert.Null(metadata.Write);
    }

    [UnitFact]
    public async Task GivenStorageWriteFailure_WhenDocumentAttached_ThenPartialObjectIsCompensated()
    {
        var metadata = new StubMetadataStore();
        var storage = new StubAttachmentStore { ThrowOnWrite = true };

        var result = await Handler(metadata, storage).HandleAsync(Command());

        Assert.False(result.Success);
        Assert.Contains(AttachmentMessages.StorageUnavailable, result.Errors);
        Assert.NotNull(storage.DeletedKey);
        Assert.Null(metadata.Write);
    }

    [UnitFact]
    public async Task GivenMetadataFailureAfterWrite_WhenDocumentAttached_ThenObjectIsDeleted()
    {
        var metadata = new StubMetadataStore { ThrowOnCreate = true };
        var storage = new StubAttachmentStore();

        var result = await Handler(metadata, storage).HandleAsync(Command());

        Assert.False(result.Success);
        Assert.Contains(AttachmentMessages.PersistenceFailed, result.Errors);
        Assert.Equal(storage.WrittenKey, storage.DeletedKey);
    }

    [UnitFact]
    public async Task GivenMetadataDeadlock_WhenDocumentAttached_ThenObjectIsDeletedAndTheDeadlockPropagates()
    {
        // The request runs the command once more after a deadlock: the handler must let it through, not answer it.
        var metadata = new StubMetadataStore { DeadlockOnCreate = true };
        var storage = new StubAttachmentStore();

        await Assert.ThrowsAsync<TestDeadlockException>(() => Handler(metadata, storage).HandleAsync(Command()));

        Assert.NotNull(storage.WrittenKey);
        Assert.Equal(storage.WrittenKey, storage.DeletedKey);
    }

    [UnitFact]
    public async Task GivenAssignedIdTaken_WhenDocumentAttached_ThenObjectIsDeletedAndTheRefusalPropagates()
    {
        // 409 id-taken is answered above the handler: it must let the refusal through, not answer it as a failure.
        var metadata = new StubMetadataStore { TakenOnCreate = true };
        var storage = new StubAttachmentStore();

        await Assert.ThrowsAsync<AssignedIdTakenException>(() => Handler(metadata, storage).HandleAsync(Command()));

        Assert.NotNull(storage.WrittenKey);
        Assert.Equal(storage.WrittenKey, storage.DeletedKey);
    }

    [UnitFact]
    public async Task GivenRepeatedUpload_WhenTheStoreAnswersTheExistingAttachment_ThenItIsAnsweredAndTheNewObjectDeleted()
    {
        var existing = new AttachmentSnapshot(
            Guid.NewGuid(), TransactionId, "first.pdf", "application/pdf", 5, Now.AddDays(-1));
        var metadata = new StubMetadataStore { Existing = existing };
        var storage = new StubAttachmentStore();

        var result = await Handler(metadata, storage).HandleAsync(Command());

        Assert.True(result.Success);
        Assert.Equal(existing.Id, result.Data?.Id);
        Assert.Equal("first.pdf", result.Data?.FileName);
        Assert.Equal(existing.CreatedAt, result.Data?.CreatedAt);
        Assert.NotNull(storage.WrittenKey);
        Assert.Equal(storage.WrittenKey, storage.DeletedKey);
    }

    [UnitFact]
    public async Task GivenTransactionDeletedDuringUpload_WhenMetadataSaved_ThenObjectIsDeleted()
    {
        var metadata = new StubMetadataStore
        {
            Outcome = AttachmentMetadataOutcome.TransactionNotFound
        };
        var storage = new StubAttachmentStore();

        var result = await Handler(metadata, storage).HandleAsync(Command());

        Assert.False(result.Success);
        Assert.Contains(AttachmentMessages.TransactionNotFound, result.Errors);
        Assert.Equal(storage.WrittenKey, storage.DeletedKey);
    }

    [UnitTheory]
    [InlineData("too-large")]
    [InlineData("wrong-type")]
    [InlineData("missing")]
    public async Task GivenInvalidFile_WhenDocumentAttached_ThenNothingIsStored(string invalidity)
    {
        var command = Command();
        command.Content = invalidity switch
        {
            "too-large" => new byte[5],
            "missing" => [],
            _ => command.Content
        };
        command.ContentType = invalidity == "wrong-type" ? "text/plain" : command.ContentType;
        var metadata = new StubMetadataStore();
        var storage = new StubAttachmentStore();

        var result = await Handler(metadata, storage, maximumBytes: 3).HandleAsync(command);

        Assert.False(result.Success);
        Assert.Null(storage.WrittenKey);
        Assert.Null(metadata.Write);
    }

    private static ICommandHandlerAsync<AttachDocumentCommand, AttachDocumentCommandOutput> Handler(
        StubMetadataStore metadata,
        StubAttachmentStore storage,
        int maximumBytes = 1024) => new AttachDocumentCommandHandler(
        new CurrentProfileResolver(
            new StubActorAccessor(new RequestActor(UserId, 3, null, []) { IsLocal = true }),
            new StubProfileReader(new UserProfileSnapshot(
                UserId, null, "Owner", "BRL", false, Now, Now))),
        metadata,
        storage,
        new FixedTimeProvider(),
        NullLogger<AttachDocumentCommandHandler>.Instance)
            .Validated(new AttachDocumentCommandValidator(new AttachmentOptions(
            maximumBytes,
            ["application/pdf", "image/png"])));

    private static AttachDocumentCommand Command() => new()
    {
        TransactionId = TransactionId,
        FileName = "receipt.pdf",
        ContentType = "application/pdf",
        Content = "%PDF-1.7"u8.ToArray()
    };

    private sealed class StubMetadataStore : IAttachmentMetadataStore
    {
        public bool IsOwned { get; init; } = true;
        public bool ThrowOnCreate { get; init; }
        public bool DeadlockOnCreate { get; init; }
        public bool TakenOnCreate { get; init; }
        public AttachmentSnapshot? Existing { get; init; }
        public AttachmentMetadataOutcome Outcome { get; init; } = AttachmentMetadataOutcome.Succeeded;
        public AttachmentMetadataWrite? Write { get; private set; }

        public Task<bool> IsOwnedLiveTransactionAsync(
            Guid userId, Guid transactionId, CancellationToken cancellationToken) =>
            Task.FromResult(IsOwned);

        public Task<AttachmentMetadataResult> CreateAsync(
            AttachmentMetadataWrite write,
            CancellationToken cancellationToken)
        {
            Write = write;
            if (ThrowOnCreate)
            {
                throw new InvalidOperationException("database unavailable");
            }

            if (DeadlockOnCreate)
            {
                throw new TestDeadlockException();
            }

            if (TakenOnCreate)
            {
                throw new AssignedIdTakenException(Guid.NewGuid());
            }

            if (Existing is not null)
            {
                return Task.FromResult(new AttachmentMetadataResult(
                    AttachmentMetadataOutcome.Succeeded, Existing, Existing: true));
            }

            var snapshot = Outcome == AttachmentMetadataOutcome.Succeeded
                ? new AttachmentSnapshot(
                    Guid.NewGuid(),
                    write.TransactionId,
                    write.FileName,
                    write.ContentType,
                    write.SizeInBytes,
                    write.CreatedAt)
                : null;

            return Task.FromResult(new AttachmentMetadataResult(Outcome, snapshot));
        }
    }

    private sealed class StubAttachmentStore : IAttachmentStore
    {
        public bool Healthy { get; init; } = true;
        public bool ThrowOnWrite { get; init; }
        public string? WrittenKey { get; private set; }
        public byte[]? WrittenContent { get; private set; }
        public string? DeletedKey { get; private set; }

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Healthy);

        public async Task WriteAsync(
            string key,
            Stream content,
            CancellationToken cancellationToken)
        {
            WrittenKey = key;
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            WrittenContent = copy.ToArray();
            if (ThrowOnWrite)
            {
                throw new IOException("write failed");
            }
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            DeletedKey = key;

            return Task.CompletedTask;
        }

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubProfileReader(UserProfileSnapshot? profile) : IUserProfileReader
    {
        public Task<UserProfileSnapshot?> FindByExternalSubjectAsync(
            Guid externalSubject, CancellationToken cancellationToken) => Task.FromResult(profile);

        public Task<UserProfileSnapshot?> FindByPublicIdAsync(
            Guid publicId, CancellationToken cancellationToken) => Task.FromResult(profile);
    }

    private sealed class StubActorAccessor(RequestActor? actor) : IRequestActorAccessor
    {
        public RequestActor? Actor => actor;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

using System.Data.Common;
using System.Text.Json;
using ArturRios.Fortuna.Command.Handlers;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Jobs;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Fortuna.Command.Tests;

public sealed class PersonalDataImportJobHandlerTests
{
    private const long UserId = 7;
    private const string Key = "imports/archives/user/import.zip";
    private const long Gibibyte = 1_073_741_824;
    private static readonly Guid ImportId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
    private static readonly Guid UserPublicId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-20T12:00:00Z");
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    [UnitTheory]
    [InlineData("40001")]
    [InlineData("40P01")]
    public async Task GivenTransientFailureTwice_WhenJobRuns_ThenRetriedAndCompleted(string sqlState)
    {
        var world = new World();
        world.Restorer.Fail(sqlState, times: 2);

        var output = await world.RunAsync();

        Assert.True(output.Success, string.Join(" ", output.Errors));
        Assert.Equal(3, world.Restorer.Calls);
        Assert.Equal(2, world.Imports.Completed!["tags"]);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenTransientFailureEveryTime_WhenJobRuns_ThenFailedAfterBoundedAttempts()
    {
        var world = new World();
        world.Restorer.Fail("40001", times: int.MaxValue);

        var output = await world.RunAsync();

        Assert.False(output.Success);
        Assert.Equal(PersonalDataImportJobHandler.MaximumRestoreAttempts, world.Restorer.Calls);
        Assert.Equal(ArchiveImportMessages.RestoreConflicted, world.Imports.FailedReason);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenImportAlreadyRestored_WhenJobRuns_ThenCompletedWithCountsUnknown()
    {
        var world = new World();
        world.Restorer.Result = ArchiveRestoreResult.Refused(ArchiveImportMessages.ImportAlreadyRestored);

        var output = await world.RunAsync();

        Assert.True(output.Success);
        Assert.True(world.Imports.CompletedCalled);
        Assert.Null(world.Imports.Completed);
        Assert.Null(world.Imports.FailedReason);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenRefusedArchive_WhenJobRuns_ThenFailedWithTheReasonAndArchiveDeleted()
    {
        var world = new World();
        world.Restorer.Result = ArchiveRestoreResult.Refused(ArchiveImportMessages.NotAZip);

        var output = await world.RunAsync();

        Assert.False(output.Success);
        Assert.Equal(ArchiveImportMessages.NotAZip, world.Imports.FailedReason);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenImportClaimedByAnotherRun_WhenJobRuns_ThenItFailsBusyWithoutTouchingTheImport()
    {
        // The shared background job must not read as done: the run did not do the work. Start-up reconciliation
        // reopens it if the holder dies before it records the import's outcome.
        var world = new World();
        world.Imports.Claim = () => new DataImportClaim(DataImportClaimOutcome.Busy);

        var output = await world.RunAsync();

        Assert.False(output.Success);
        Assert.Equal([ArchiveImportMessages.ImportBusy], output.Errors);
        Assert.Equal(0, world.Restorer.Calls);
        Assert.False(world.Imports.CompletedCalled);
        Assert.Null(world.Imports.FailedReason);
        Assert.True(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenFinishedImport_WhenJobRunsAgain_ThenItsArchiveIsDeleted()
    {
        var world = new World();
        world.Imports.Claim = () => new DataImportClaim(DataImportClaimOutcome.Finished, storageKey: Key);

        var output = await world.RunAsync();

        Assert.True(output.Success);
        Assert.Equal(0, world.Restorer.Calls);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenInterruptedTooOften_WhenClaimedAgain_ThenFailedWithoutRestoring()
    {
        var world = new World { Attempt = PersonalDataImportJobHandler.MaximumClaims + 1 };

        var output = await world.RunAsync();

        Assert.False(output.Success);
        Assert.Equal(0, world.Restorer.Calls);
        Assert.Equal(ArchiveImportMessages.ImportInterrupted, world.Imports.FailedReason);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenInterruptedTooOften_WhenClaimedAgain_ThenTheFilesItsRunsStoredAreDeleted()
    {
        var world = new World { Attempt = PersonalDataImportJobHandler.MaximumClaims + 1 };
        var stored = ArchiveImportFiles.Key(UserPublicId, ImportId, Guid.NewGuid());
        var otherImport = ArchiveImportFiles.Key(UserPublicId, Guid.NewGuid(), Guid.NewGuid());
        var otherUser = ArchiveImportFiles.Key(Guid.NewGuid(), ImportId, Guid.NewGuid());
        foreach (var key in new[] { stored, otherImport, otherUser })
        {
            world.Storage.Put(key, [1]);
        }

        await world.RunAsync();

        Assert.Equal(ArchiveImportMessages.ImportInterrupted, world.Imports.FailedReason);
        Assert.False(world.Storage.Contains(stored));
        Assert.True(world.Storage.Contains(otherImport));
        Assert.True(world.Storage.Contains(otherUser));
    }

    [UnitFact]
    public async Task GivenInterruptedTooOftenAfterItsRestoreCommitted_WhenClaimedAgain_ThenItsFilesAreKept()
    {
        var world = new World { Attempt = PersonalDataImportJobHandler.MaximumClaims + 1 };
        world.Imports.Restored = true;
        var stored = ArchiveImportFiles.Key(UserPublicId, ImportId, Guid.NewGuid());
        world.Storage.Put(stored, [1]);

        await world.RunAsync();

        Assert.True(world.Imports.CompletedCalled);
        Assert.True(world.Storage.Contains(stored));
    }

    [UnitFact]
    public async Task GivenStorageUnavailableAtStart_WhenJobRuns_ThenARetryIsAskedAndTheImportIsLeftRunning()
    {
        var world = new World();
        world.Storage.Unavailable = true;

        await Assert.ThrowsAsync<BackgroundJobRetryException>(() => world.RunAsync());

        Assert.Null(world.Imports.FailedReason);
        Assert.False(world.Imports.CompletedCalled);
        Assert.Equal(0, world.Restorer.Calls);
        world.Storage.Unavailable = false;
        Assert.True(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenStorageFailureWhileTheRestoreStoresFiles_WhenJobRuns_ThenARetryIsAskedAndTheArchiveKept()
    {
        var world = new World();
        world.Restorer.Result = ArchiveRestoreResult.StorageFailure("attachments: a file could not be stored.");

        await Assert.ThrowsAsync<BackgroundJobRetryException>(() => world.RunAsync());

        Assert.Null(world.Imports.FailedReason);
        Assert.False(world.Imports.CompletedCalled);
        Assert.True(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenConnectionLostDuringTheRestore_WhenJobRuns_ThenARetryIsAskedAndTheArchiveKept()
    {
        var world = new World();
        world.Restorer.Throw = new DbUpdateException("The restore was abandoned.", new ConnectionLostException());

        var retry = await Assert.ThrowsAsync<BackgroundJobRetryException>(() => world.RunAsync());

        Assert.IsType<DbUpdateException>(retry.InnerException);
        Assert.Equal(1, world.Restorer.Calls);
        Assert.Null(world.Imports.FailedReason);
        Assert.False(world.Imports.CompletedCalled);
        Assert.True(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenConnectionLostWhileClaiming_WhenJobRuns_ThenARetryIsAsked()
    {
        var world = new World();
        world.Imports.Claim = () => throw new ConnectionLostException();

        await Assert.ThrowsAsync<BackgroundJobRetryException>(() => world.RunAsync());

        Assert.Equal(0, world.Restorer.Calls);
        Assert.Null(world.Imports.FailedReason);
        Assert.True(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenInterruptedTooOftenAfterItsRestoreCommitted_WhenClaimedAgain_ThenCompletedWithoutRestoring()
    {
        var world = new World { Attempt = PersonalDataImportJobHandler.MaximumClaims + 1 };
        world.Imports.Restored = true;

        var output = await world.RunAsync();

        Assert.True(output.Success, string.Join(" ", output.Errors));
        Assert.Equal(0, world.Restorer.Calls);
        Assert.True(world.Imports.CompletedCalled);
        Assert.Null(world.Imports.Completed);
        Assert.Null(world.Imports.FailedReason);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenImportRequestedByAnUnbilledActor_WhenJobRunsWithPaymentsOn_ThenNoQuotaApplies()
    {
        var world = new World { PaymentsEnabled = true, Billed = false };
        world.Inspector.Recorded = 5 * Gibibyte;

        var output = await world.RunAsync();

        Assert.True(output.Success, string.Join(" ", output.Errors));
        Assert.Equal(1, world.Restorer.Calls);
    }

    [UnitFact]
    public async Task GivenSubscriptionThatDoesNotAdmitTheServer_WhenJobRunsWithPaymentsOn_ThenNoAllowanceApplies()
    {
        var world = new World { PaymentsEnabled = true, Granted = false };
        world.Inspector.Recorded = 5 * Gibibyte;

        var output = await world.RunAsync();

        Assert.True(output.Success, string.Join(" ", output.Errors));
        Assert.Equal(1, world.Restorer.Calls);
    }

    [UnitTheory]
    [InlineData(ArchiveImportMode.Empty, 100, true)]
    [InlineData(ArchiveImportMode.Replace, 100, false)]
    public async Task GivenRecordedAttachmentsWithPaymentsOn_WhenJobRuns_ThenQuotaCountsCurrentBytesOnlyInEmptyMode(
        ArchiveImportMode mode,
        long storedBytes,
        bool refused)
    {
        var world = new World { Mode = mode, PaymentsEnabled = true, StoredBytes = storedBytes };
        world.Inspector.Recorded = Gibibyte - 50;
        world.Inspector.Declared = 10;

        var output = await world.RunAsync();

        Assert.Equal(!refused, output.Success);
        Assert.Equal(refused ? 0 : 1, world.Restorer.Calls);
        Assert.Equal(refused ? ArchiveImportMessages.AttachmentQuota : null, world.Imports.FailedReason);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenRecordsOverQuotaWithPaymentsOff_WhenJobRuns_ThenNoQuotaApplies()
    {
        var world = new World { PaymentsEnabled = false };
        world.Inspector.Recorded = 5 * Gibibyte;

        var output = await world.RunAsync();

        Assert.True(output.Success);
        Assert.Equal(1, world.Restorer.Calls);
    }

    [UnitFact]
    public async Task GivenStoredArchiveGone_WhenJobRuns_ThenFailedArchiveMissing()
    {
        var world = new World();
        world.Storage.Remove(Key);

        var output = await world.RunAsync();

        Assert.False(output.Success);
        Assert.Equal(0, world.Restorer.Calls);
        Assert.Equal(ArchiveImportMessages.ArchiveMissing, world.Imports.FailedReason);
    }

    [UnitFact]
    public async Task GivenUnexpectedFailure_WhenRestoreThrows_ThenFailedAndArchiveDeletedAndRethrown()
    {
        var world = new World();
        world.Restorer.Throw = new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(() => world.RunAsync());

        Assert.Equal(ArchiveImportMessages.RestoreFailed, world.Imports.FailedReason);
        Assert.False(world.Storage.Contains(Key));
    }

    [UnitFact]
    public async Task GivenHostShutdown_WhenRestoreCancelled_ThenArchiveKeptForTheNextRun()
    {
        var world = new World();
        using var cancellation = new CancellationTokenSource();
        world.Restorer.OnCall = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.RunAsync(cancellation.Token));

        Assert.Null(world.Imports.FailedReason);
        Assert.False(world.Imports.CompletedCalled);
        Assert.True(world.Storage.Contains(Key));
    }

    private sealed class World
    {
        public FakeImports Imports { get; } = new();
        public FakeRestorer Restorer { get; } = new();
        public FakeInspector Inspector { get; } = new();
        public MemoryStorage Storage { get; } = new();
        public ArchiveImportMode Mode { get; init; } = ArchiveImportMode.Empty;
        public int Attempt { get; init; } = 1;
        public bool PaymentsEnabled { get; init; }
        public long StoredBytes { get; init; }
        public bool Billed { get; init; } = true;
        public bool Granted { get; init; } = true;

        public World() => Storage.Put(Key, [80, 75, 5, 6]);

        public Task<ArturRios.Output.ProcessOutput> RunAsync(CancellationToken cancellationToken = default)
        {
            Imports.Claim ??= () => new DataImportClaim(
                DataImportClaimOutcome.Claimed,
                new DataImportWorkItem(ImportId, UserId, UserPublicId, Mode, Key, Attempt, Billed));
            var subscription = Subscription.ForUser(UserId);
            if (Granted)
            {
                subscription.Grant(Plan.Sync, null, Now.AddDays(-1));
            }

            var handler = new PersonalDataImportJobHandler(
                Imports,
                Restorer,
                Inspector,
                Storage,
                new FakeSubscriptions(subscription, StoredBytes),
                new BillingOptions(PaymentsEnabled, 30, 7, null, null),
                new DataExportOptions(1000, Retention, "pt-BR"),
                new FixedTimeProvider(Now),
                NullLogger<PersonalDataImportJobHandler>.Instance);

            return handler.ExecuteAsync(
                JsonSerializer.Serialize(new PersonalDataImportJobPayload(ImportId), JsonSerializerOptions.Web),
                cancellationToken);
        }
    }

    private sealed class FakeImports : IDataImportStore
    {
        public Func<DataImportClaim>? Claim { get; set; }
        public bool CompletedCalled { get; private set; }
        public IReadOnlyDictionary<string, int>? Completed { get; private set; }
        public string? FailedReason { get; private set; }
        public bool Restored { get; set; }

        public Task<bool> IsRestoredAsync(Guid importId, CancellationToken cancellationToken) =>
            Task.FromResult(Restored);

        public Task<DataImportClaim> ClaimAsync(Guid importId, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult(Claim!());

        public Task<JobTransitionOutcome> CompleteAsync(
            Guid importId,
            IReadOnlyDictionary<string, int>? counts,
            DateTimeOffset completedAt,
            TimeSpan retention,
            CancellationToken cancellationToken)
        {
            Assert.Equal(Retention, retention);
            CompletedCalled = true;
            Completed = counts;

            return Task.FromResult(JobTransitionOutcome.Applied);
        }

        public Task<JobTransitionOutcome> FailAsync(
            Guid importId,
            string reason,
            DateTimeOffset failedAt,
            TimeSpan retention,
            CancellationToken cancellationToken)
        {
            FailedReason = reason;

            return Task.FromResult(JobTransitionOutcome.Applied);
        }

        public Task<DataImportOwner?> FindOwnerAsync(Guid userPublicId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<QueueDataImportResult> QueueAsync(QueueDataImportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DataImportSnapshot?> FindOwnedAsync(
            Guid userPublicId,
            Guid importId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeRestorer : IPersonalDataArchiveRestorer
    {
        private string? sqlState;
        private int failures;

        public int Calls { get; private set; }
        public Exception? Throw { get; set; }
        public Action? OnCall { get; set; }

        public ArchiveRestoreResult Result { get; set; } = ArchiveRestoreResult.Restored(
            new Dictionary<string, int>(StringComparer.Ordinal) { ["tags"] = 2, ["profile"] = 1 });

        public void Fail(string state, int times)
        {
            sqlState = state;
            failures = times;
        }

        public Task<ArchiveRestoreResult> RestoreAsync(
            long userId,
            Guid importId,
            Stream archive,
            ArchiveImportMode mode,
            CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(UserId, userId);
            Assert.Equal(ImportId, importId);
            Assert.Equal(0, archive.Position);
            OnCall?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Throw is not null)
            {
                throw Throw;
            }

            if (failures > 0)
            {
                failures--;

                throw new DbUpdateException("The restore was abandoned.", new SqlStateException(sqlState!));
            }

            return Task.FromResult(Result);
        }
    }

    private sealed class SqlStateException(string sqlState) : DbException("serialization")
    {
        public override string SqlState { get; } = sqlState;
    }

    /// <summary>A dropped connection, as Npgsql reports one: transient, with no SQL state.</summary>
    private sealed class ConnectionLostException() : DbException("Exception while reading from stream")
    {
        public override bool IsTransient => true;
    }

    private sealed class FakeInspector : IPersonalDataArchiveInspector
    {
        public long? Declared { get; set; } = 0;
        public long? Recorded { get; set; } = 0;

        public long? DeclaredAttachmentBytes(Stream archive) => Declared;

        public Task<long?> RecordedAttachmentBytesAsync(Stream archive, CancellationToken cancellationToken) =>
            Task.FromResult(Recorded);
    }

    private sealed class FakeSubscriptions(Subscription subscription, long storedBytes) : ISubscriptionStore
    {
        public Task<Subscription?> FindByUserAsync(long userId, CancellationToken cancellationToken) =>
            Task.FromResult<Subscription?>(subscription);

        public Task<Subscription> GetOrCreateAsync(long userId, CancellationToken cancellationToken) =>
            Task.FromResult(subscription);

        public Task<BillingUsage> UsageAsync(long userId, CancellationToken cancellationToken) =>
            Task.FromResult(new BillingUsage(storedBytes, 0, storedBytes > 0));

        public Task<IReadOnlyList<Subscription>> ListRunCandidatesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Subscription>>([]);

        public Task SaveAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void DiscardChanges()
        {
        }
    }

    private sealed class MemoryStorage : IAttachmentStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);

        public void Put(string key, byte[] content) => values[key] = content;

        public void Remove(string key) => values.Remove(key);

        public bool Unavailable { get; set; }

        public bool Contains(string key) => values.ContainsKey(key);

        public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            values[key] = copy.ToArray();
        }

        public Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(Unavailable
                ? AttachmentReadResult.Unavailable
                : values.TryGetValue(key, out var content)
                    ? AttachmentReadResult.Found(new MemoryStream(content, writable: false))
                    : AttachmentReadResult.NotFound);

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            values.Remove(key);

            return Task.CompletedTask;
        }

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken)
        {
            foreach (var key in values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                values.Remove(key);
            }

            return Task.CompletedTask;
        }

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

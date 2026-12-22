using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Domain.Transactions;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Ingestion;
using ArturRios.Fortuna.Shared.Jobs;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Command.Handlers;

public sealed class RetryImportJobCommandHandler(
    ICurrentProfileResolver profileResolver,
    IImportJobRetryStore importJobs,
    IBackgroundJobQueue queue,
    IRequestActorAccessor actors,
    IImportJobReader jobs,
    SynchronizationGate gate,
    TimeProvider timeProvider)
    : ICommandHandlerAsync<RetryImportJobCommand, RetryImportJobCommandOutput>
{
    public async Task<DataOutput<RetryImportJobCommandOutput?>> HandleAsync(
        RetryImportJobCommand command,
        CancellationToken cancellationToken = default)
    {
        var profile = await profileResolver.ResolveAsync();
        if (profile is null)
        {
            return DataOutput<RetryImportJobCommandOutput?>.New.WithError(
                ImportJobMessages.ProfileNotFound);
        }

        if (await RefuseSynchronizationAsync(profile.Id, command.Id, cancellationToken) is { } refusal)
        {
            return DataOutput<RetryImportJobCommandOutput?>.New.WithError(refusal);
        }

        var result = await importJobs.RetryAsync(
            profile.Id,
            command.Id,
            timeProvider.GetUtcNow(),
            cancellationToken);
        if (result.Outcome == RetryImportJobOutcome.Succeeded)
        {
            await queue.EnqueueAsync(result.BackgroundJobId!.Value, cancellationToken);
        }

        return Resolve(result);
    }

    /// <summary>
    ///     FR-BL-13: a retried Pluggy synchronization is refused as <c>/sync</c> is, with the same codes, since the
    ///     billing filter cannot tell a Pluggy job from a file import's. Null when payments are off, the caller is not
    ///     gated, or the job is not a synchronization.
    /// </summary>
    private async Task<string?> RefuseSynchronizationAsync(
        Guid userId,
        Guid importJobId,
        CancellationToken cancellationToken)
    {
        if (await gate.RefuseCallerAsync(actors.Actor, cancellationToken) is not { } refusal)
        {
            return null;
        }

        var job = await jobs.FindByIdAsync(userId, importJobId, cancellationToken);

        return job?.SourceType == TransactionSourceType.Pluggy ? refusal : null;
    }

    private static DataOutput<RetryImportJobCommandOutput?> Resolve(RetryImportJobResult result)
    {
        var output = DataOutput<RetryImportJobCommandOutput?>.New;
        if (result.Job is not null)
        {
            output = output.WithData(new RetryImportJobCommandOutput
            {
                Id = result.Job.Id,
                SourceType = result.Job.SourceType,
                Status = result.Job.Status,
                PeriodStart = result.Job.PeriodStart,
                PeriodEnd = result.Job.PeriodEnd,
                ImportedCount = result.Job.ImportedCount,
                DuplicateCount = result.Job.DuplicateCount,
                RejectedCount = result.Job.RejectedCount,
                CreatedAt = result.Job.CreatedAt,
                UpdatedAt = result.Job.UpdatedAt
            });
        }

        return result.Outcome switch
        {
            RetryImportJobOutcome.Succeeded => output.WithMessage(ImportJobMessages.RetryAccepted),
            RetryImportJobOutcome.NotFound => output.WithError(ImportJobMessages.NotFound),
            RetryImportJobOutcome.NotFailed => output.WithError(
                ImportJobMessages.RetryRequiresFailedJob),
            RetryImportJobOutcome.SourceFileNotRetained => output.WithError(
                ImportJobMessages.SourceFileNotRetained),
            RetryImportJobOutcome.ConnectionRevoked => output.WithError(ConnectionMessages.Revoked),
            RetryImportJobOutcome.ConnectionRequiresReauthentication => output.WithError(
                ConnectionMessages.RequiresReauthentication),
            RetryImportJobOutcome.SynchronizationAlreadyRunning => output.WithError(
                PluggySynchronizationMessages.AlreadyRunning),
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
    }
}

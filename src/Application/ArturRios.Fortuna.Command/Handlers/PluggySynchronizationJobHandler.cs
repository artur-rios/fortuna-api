using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Ingestion;
using ArturRios.Fortuna.Shared.Jobs;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Output;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Command.Handlers;

public sealed class PluggySynchronizationJobHandler(
    IPluggySynchronizationStore synchronizations,
    IPluggySynchronizationGateway pluggy,
    SynchronizationGate gate,
    TimeProvider timeProvider,
    ILogger<PluggySynchronizationJobHandler>? logger = null) : IBackgroundJobHandler
{
    public string JobType => PluggySynchronizationJob.Type;

    public async Task<ProcessOutput> ExecuteAsync(string payload, CancellationToken cancellationToken)
    {
        if (!JobPayload.TryRead<PluggySynchronizationJobPayload>(payload, out var request))
        {
            return ProcessOutput.New.WithError(BackgroundJobMessages.PayloadInvalid);
        }

        var context = await synchronizations.BeginAsync(
            request.ImportJobId,
            timeProvider.GetUtcNow(),
            cancellationToken);
        if (context is null)
        {
            return ProcessOutput.New.WithError(ImportJobMessages.NotFound);
        }

        // FR-BL-13: a job queued before its owner's suspension, or before a move to a plan without Open Finance, fails
        // rather than waiting: a pending job would hold its connection's one unfinished synchronization, and the
        // failure shows why; once paid, the job is retried or a new synchronization asked.
        if (await gate.RefuseOwnerAsync(context.UserId, cancellationToken) is { } refusal)
        {
            return await FailAsync(request.ImportJobId, refusal);
        }

        try
        {
            // The gateway authenticates with the application credentials; the key stored with the
            // connection expires after two hours and is not used for synchronization.
            var result = await pluggy.FetchAsync(
                context.ExternalReference,
                context.PeriodStart,
                context.PeriodEnd,
                cancellationToken);
            switch (result.Outcome)
            {
                case PluggySynchronizationFetchOutcome.RequiresReauthentication:
                    return await FailAsync(
                        request.ImportJobId,
                        PluggySynchronizationMessages.ReauthenticationRequired,
                        requiresReauthentication: true);
                case PluggySynchronizationFetchOutcome.ItemNotFound:
                    return await FailAsync(request.ImportJobId, PluggySynchronizationMessages.ItemNotFound);
                case PluggySynchronizationFetchOutcome.Unavailable:
                    return await FailAsync(request.ImportJobId, PluggySynchronizationMessages.SourceUnavailable);
            }

            // The synchronization writes the account's records: its counter is locked first, and a deadlock runs it
            // once more (the store rolls back and clears its tracker when a completion fails).
            ImportCompletionResult completion;
            using (SyncAccountScope.Enter(context.UserId))
            {
                completion = await SyncDeadlock.RetryOnceAsync(_ => synchronizations.CompleteAsync(
                    request.ImportJobId,
                    result.Batch!,
                    timeProvider.GetUtcNow(),
                    cancellationToken),
                    logger);
            }

            return completion.Outcome switch
            {
                ImportCompletionOutcome.Completed => ProcessOutput.New,
                ImportCompletionOutcome.JobNotFound => ProcessOutput.New.WithError(ImportJobMessages.NotFound),
                ImportCompletionOutcome.JobNotRunning =>
                    ProcessOutput.New.WithError(ImportJobMessages.NoLongerRunning),
                _ => ProcessOutput.New.WithError(completion.Reason ?? ImportJobMessages.ProcessingFailed)
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
            !cancellationToken.IsCancellationRequested)
        {
            // Unexpected (for example a database failure): leave the import job failed rather than
            // running forever, then let the processor record the defect.
            await FailAsync(request.ImportJobId, PluggySynchronizationMessages.SourceUnavailable);
            throw;
        }
    }

    private async Task<ProcessOutput> FailAsync(
        Guid importJobId,
        string reason,
        bool requiresReauthentication = false)
    {
        // The outcome is decided; host shutdown must not leave the import job running.
        await synchronizations.FailAsync(
            importJobId,
            reason,
            requiresReauthentication,
            timeProvider.GetUtcNow(),
            CancellationToken.None);

        return ProcessOutput.New.WithError(reason);
    }
}

using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Domain.Tests;

public sealed class BackgroundJobTests
{
    [UnitFact]
    public void GivenValidInput_WhenCreatingJob_ThenItStartsPending()
    {
        var now = new DateTimeOffset(2026, 9, 3, 12, 0, 0, TimeSpan.Zero);

        var job = BackgroundJob.Create("import", "{}", "request-42", "correlation-7", now);

        Assert.Equal(BackgroundJobState.Pending, job.State);
        Assert.Equal(now, job.CreatedAt);
        Assert.Null(job.StartedAt);
        Assert.Null(job.CompletedAt);
    }

    [UnitFact]
    public void GivenBlankIdempotencyKey_WhenCreatingJob_ThenArgumentExceptionIsThrown()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            BackgroundJob.Create("import", "{}", " ", null, DateTimeOffset.UtcNow));

        Assert.Equal("idempotencyKey", exception.ParamName);
    }

    [UnitFact]
    public void GivenPendingJob_WhenItCompletes_ThenStateAndTimestampsAdvance()
    {
        var created = new DateTimeOffset(2026, 9, 3, 12, 0, 0, TimeSpan.Zero);
        var started = created.AddMinutes(1);
        var completed = started.AddMinutes(2);
        var job = BackgroundJob.Create("import", "{}", "request-42", null, created);

        job.Start(started);
        job.Succeed(completed);

        Assert.Equal(BackgroundJobState.Succeeded, job.State);
        Assert.Equal(started, job.StartedAt);
        Assert.Equal(completed, job.CompletedAt);
    }

    [UnitFact]
    public void GivenRunningJobAfterRestart_WhenRequeued_ThenItReturnsToPending()
    {
        var job = BackgroundJob.Create("import", "{}", "request-42", null, DateTimeOffset.UtcNow);
        job.Start(DateTimeOffset.UtcNow);

        job.Requeue();

        Assert.Equal(BackgroundJobState.Pending, job.State);
        Assert.Null(job.StartedAt);
    }

    [UnitFact]
    public void GivenHandlerFailure_WhenJobFails_ThenReasonAndCompletionAreRecorded()
    {
        var job = BackgroundJob.Create("import", "{}", "request-42", null, DateTimeOffset.UtcNow);
        var completed = DateTimeOffset.UtcNow.AddMinutes(1);
        job.Start(DateTimeOffset.UtcNow);

        job.Fail("invalid document", completed);

        Assert.Equal(BackgroundJobState.Failed, job.State);
        Assert.Equal("invalid document", job.FailureReason);
        Assert.Equal(completed, job.CompletedAt);
    }

    [UnitFact]
    public void GivenBlankFailureReason_WhenJobFails_ThenSafeFallbackIsRecorded()
    {
        var job = BackgroundJob.Create("import", "{}", "request-42", null, DateTimeOffset.UtcNow);
        job.Start(DateTimeOffset.UtcNow);

        job.Fail(" ", DateTimeOffset.UtcNow);

        Assert.Equal("The job failed.", job.FailureReason);
    }

    [UnitFact]
    public void GivenCompletedJob_WhenRequeued_ThenInvalidOperationExceptionIsThrown()
    {
        var job = BackgroundJob.Create("import", "{}", "request-42", null, DateTimeOffset.UtcNow);
        job.Start(DateTimeOffset.UtcNow);
        job.Succeed(DateTimeOffset.UtcNow);

        Assert.Throws<InvalidOperationException>(job.Requeue);
    }

    [UnitFact]
    public void GivenFailedJob_WhenRetried_ThenAttemptReturnsToPending()
    {
        var now = DateTimeOffset.UtcNow;
        var job = BackgroundJob.Create("import", "{}", "request-42", null, now);
        job.Start(now.AddMinutes(1));
        job.Fail("temporary failure", now.AddMinutes(2));

        job.Retry();

        Assert.Equal(BackgroundJobState.Pending, job.State);
        Assert.Null(job.StartedAt);
        Assert.Null(job.CompletedAt);
        Assert.Null(job.FailureReason);
        Assert.Throws<InvalidOperationException>(job.Retry);
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void GivenFinishedJobWhoseWorkIsNotDone_WhenReopened_ThenItReturnsToPending(bool succeeded)
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var job = BackgroundJob.Create("personal-data-import", "{}", "import-1", null, now);
        job.Start(now);
        if (succeeded)
        {
            job.Succeed(now);
        }
        else
        {
            job.Fail("busy", now);
        }

        job.Reopen();

        Assert.Equal(BackgroundJobState.Pending, job.State);
        Assert.Null(job.StartedAt);
        Assert.Null(job.CompletedAt);
        Assert.Null(job.FailureReason);
    }

    [UnitFact]
    public void GivenPendingJob_WhenReopened_ThenInvalidOperationExceptionIsThrown()
    {
        var job = BackgroundJob.Create("personal-data-import", "{}", "import-2", null, DateTimeOffset.UtcNow);

        Assert.Throws<InvalidOperationException>(job.Reopen);
    }

    [UnitFact]
    public void GivenPendingJob_WhenSucceededWithoutStarting_ThenInvalidOperationExceptionIsThrown()
    {
        var job = BackgroundJob.Create("import", "{}", "request-42", null, DateTimeOffset.UtcNow);

        Assert.Throws<InvalidOperationException>(() => job.Succeed(DateTimeOffset.UtcNow));
    }

    [UnitFact]
    public void GivenNullPayload_WhenCreatingJob_ThenArgumentNullExceptionIsThrown()
    {
        var exception = Assert.Throws<ArgumentNullException>(() =>
            BackgroundJob.Create("import", null!, "request-42", null, DateTimeOffset.UtcNow));

        Assert.Equal("payload", exception.ParamName);
    }

    [UnitFact]
    public void GivenPaddedType_WhenJobIsCreated_ThenTypeIsTrimmed()
    {
        var job = BackgroundJob.Create(
            "  excel-import  ",
            "{}",
            "key",
            null,
            DateTimeOffset.Parse("2026-09-04T12:00:00Z"));

        Assert.Equal("excel-import", job.Type);
    }

    [UnitFact]
    public void GivenPendingJob_WhenFailed_ThenItFailsLikeOtherJobs()
    {
        var job = BackgroundJob.Create(
            "excel-import",
            "{}",
            "pending-failure",
            null,
            DateTimeOffset.Parse("2026-09-04T12:00:00Z"));

        job.Fail(new string('x', 1500), DateTimeOffset.Parse("2026-09-04T12:01:00Z"));

        Assert.Equal(BackgroundJobState.Failed, job.State);
        Assert.Equal(1000, job.FailureReason!.Length);
    }
}

using System.Data.Common;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Shared.Tests;

public sealed class SyncDeadlockTests
{
    [UnitFact]
    public async Task GivenDeadlockOnFirstAttempt_WhenRetried_ThenSecondAttemptAnswers()
    {
        var attempts = new List<int>();

        var answer = await SyncDeadlock.RetryOnceAsync(attempt =>
        {
            attempts.Add(attempt);

            return attempt == 1 ? throw Deadlock() : Task.FromResult("answered");
        });

        Assert.Equal("answered", answer);
        Assert.Equal([1, 2], attempts);
    }

    [UnitFact]
    public async Task GivenDeadlockTwice_WhenRetried_ThenSecondPropagates()
    {
        var attempts = 0;

        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => SyncDeadlock.RetryOnceAsync<string>(attempt =>
        {
            attempts++;

            throw Deadlock($"attempt {attempt}");
        }));

        Assert.Equal(2, attempts);
        Assert.Equal("attempt 2", failure.Message);
    }

    [UnitTheory]
    [InlineData("23505")]
    [InlineData("40001")]
    [InlineData(null)]
    public async Task GivenOtherFailure_WhenRetried_ThenNotRetried(string? sqlState)
    {
        Exception thrown = sqlState is null
            ? new InvalidOperationException("not a database failure")
            : new DbUpdateException("refused", new FakeDbException(sqlState));
        var attempts = 0;

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => SyncDeadlock.RetryOnceAsync<string>(_ =>
        {
            attempts++;

            throw thrown;
        }));

        Assert.Same(thrown, failure);
        Assert.Equal(1, attempts);
    }

    [UnitFact]
    public void GivenDeadlockWrappedInDbUpdateException_WhenChecked_ThenDetected()
    {
        var wrapped = new InvalidOperationException("outer", Deadlock());

        Assert.True(SyncDeadlock.IsDeadlock(wrapped));
        Assert.False(SyncDeadlock.IsDeadlock(new DbUpdateException("x", new FakeDbException("40001"))));
        Assert.False(SyncDeadlock.IsDeadlock(new InvalidOperationException("plain")));
    }

    [UnitFact]
    public void GivenSerializationFailureOrDeadlock_WhenCheckedAsConcurrencyAbort_ThenBoth()
    {
        Assert.True(SyncDeadlock.IsConcurrencyAbort(new DbUpdateException("x", new FakeDbException("40001"))));
        Assert.True(SyncDeadlock.IsConcurrencyAbort(Deadlock()));
        Assert.False(SyncDeadlock.IsConcurrencyAbort(new DbUpdateException("x", new FakeDbException("23505"))));
    }

    internal static DbUpdateException Deadlock(string message = "deadlock") =>
        new(message, new FakeDbException("40P01"));

    internal sealed class FakeDbException(string sqlState) : DbException("database refused")
    {
        public override string SqlState => sqlState;
    }
}

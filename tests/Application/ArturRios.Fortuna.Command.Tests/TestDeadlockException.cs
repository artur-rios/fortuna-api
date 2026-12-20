using System.Data.Common;

namespace ArturRios.Fortuna.Command.Tests;

/// <summary>What PostgreSQL raises when it aborts a transaction to break a deadlock (SQLSTATE 40P01).</summary>
internal sealed class TestDeadlockException() : DbException("deadlock detected")
{
    public override string SqlState => "40P01";
}

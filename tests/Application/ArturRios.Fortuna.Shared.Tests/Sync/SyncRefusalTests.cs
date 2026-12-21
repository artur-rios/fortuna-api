using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Shared.Tests.Sync;

public sealed class SyncRefusalTests
{
    [UnitTheory]
    [InlineData(SyncMessages.InvalidAssignedIds, "invalid-assigned-ids")]
    [InlineData(SyncMessages.IdTaken, "id-taken")]
    [InlineData(SyncMessages.ChangedSince, "changed-since")]
    [InlineData(SyncMessages.CursorExpired, "cursor-expired")]
    [InlineData(SyncMessages.InvalidCursor, "invalid-cursor")]
    [InlineData(SyncMessages.CopyAccountErased, "copy-account-erased")]
    [InlineData(SyncMessages.CopyCursorInvalid, "invalid-cursor")]
    public void GivenRefusalMessage_WhenMapped_ThenItsCode(string message, string code)
    {
        Assert.Equal(code, SyncRefusal.ForMessage(message)?.Code);
    }

    [UnitTheory]
    [InlineData(SyncMessages.ReplayIdMalformed)]
    [InlineData(SyncMessages.IfMatchMalformed)]
    [InlineData(SyncMessages.LocalCopiesDisabled)]
    [InlineData("Tag not found.")]
    [InlineData(null)]
    public void GivenMessageWithoutCode_WhenMapped_ThenNull(string? message)
    {
        Assert.Null(SyncRefusal.ForMessage(message));
    }
}

namespace ArturRios.Fortuna.Shared.Messages;

/// <summary>The messages of the local copy protocol: its refusals (each with its code, <c>SyncRefusal</c>) and answers.</summary>
public static class SyncMessages
{
    public const string InvalidAssignedIds =
        "Fortuna-Assigned-Ids must be a JSON object whose every value is a GUID.";
    public const string IdTaken = "An id the request assigned is already used by another record.";
    public const string ChangedSince = "The record changed since the version the request was based on.";
    public const string InvalidCursor = "The cursor or the page asked for is not valid.";
    public const string CursorExpired = "The cursor is older than the changes the server still keeps; start again.";
    public const string CopyAccountErased = "This copy belongs to an account that was erased.";
    public const string CopyCursorInvalid = "The Fortuna-Copy-Cursor header is missing or is not a cursor.";
    public const string LocalCopiesDisabled = "Local copies are not enabled on this server.";
    public const string ReplayIdMalformed = "Fortuna-Replay-Id must be a GUID.";
    public const string IfMatchMalformed = "If-Match must be a version: a non-negative whole number in quotes.";
    public const string ReplayInProgress = "The same replayed request is still being applied; try again shortly.";
    public const string ReplayApplied = "The replayed request was already applied; this is its answer.";
}

using ArturRios.Fortuna.Shared.Messages;

namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     The code of a local copy refusal, carried in the failure envelope's <c>data</c> beside the human message in
///     <c>errors[0]</c> (contract §2), as <see cref="Billing.BillingRefusal" /> does for billing.
/// </summary>
public sealed class SyncRefusal
{
    public const string InvalidAssignedIds = "invalid-assigned-ids";
    public const string IdTaken = "id-taken";
    public const string ChangedSince = "changed-since";
    public const string CursorExpired = "cursor-expired";
    public const string InvalidCursor = "invalid-cursor";
    public const string CopyAccountErased = "copy-account-erased";

    private static readonly IReadOnlyDictionary<string, string> CodesByMessage = new Dictionary<string, string>
    {
        [SyncMessages.InvalidAssignedIds] = InvalidAssignedIds,
        [SyncMessages.IdTaken] = IdTaken,
        [SyncMessages.ChangedSince] = ChangedSince,
        [SyncMessages.CursorExpired] = CursorExpired,
        [SyncMessages.InvalidCursor] = InvalidCursor,
        [SyncMessages.CopyAccountErased] = CopyAccountErased,
        [SyncMessages.CopyCursorInvalid] = InvalidCursor
    };

    /// <summary>The refusal's code, e.g. <c>changed-since</c>.</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>The refusal a handler's error message stands for, or null when the message carries no code.</summary>
    public static SyncRefusal? ForMessage(string? message) =>
        message is not null && CodesByMessage.TryGetValue(message, out var code)
            ? new SyncRefusal { Code = code }
            : null;
}

using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Output;

public sealed class PersonalDataImportQueryOutput : QueryOutput
{
    public Guid JobId { get; init; }

    /// <summary><c>empty</c> or <c>replace</c>.</summary>
    public string Mode { get; init; } = string.Empty;

    public DataImportStatus Status { get; init; }

    /// <summary>
    ///     The records restored per archive part, once completed; null before, on failure, and for an import whose
    ///     run committed the restore but stopped before it could record them.
    /// </summary>
    public IReadOnlyDictionary<string, int>? Counts { get; init; }

    /// <summary>Why the import failed, when it did.</summary>
    public string? Reason { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>When the handle stops being served: a finished import's completion plus the export retention.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

using System.Text.Json;

namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     The ids a request assigned to the records it creates (<c>Fortuna-Assigned-Ids</c>, role → GUID), honoured
///     whatever the sync setting (FR-SY-10), and the ones a natural key superseded: an assigned role whose record the
///     server already had, under its own id.
/// </summary>
public sealed class AssignedIds
{
    private readonly Dictionary<string, Guid> roles;
    private readonly Dictionary<Guid, Guid> superseded = [];
    private readonly HashSet<Guid> repeated = [];

    private AssignedIds(Dictionary<string, Guid> roles) => this.roles = roles;

    /// <summary>No assigned id: every role gets a fresh one.</summary>
    public static AssignedIds None { get; } = new(new Dictionary<string, Guid>(StringComparer.Ordinal));

    /// <summary>A request's own empty set (no header): what it supersedes is its own, never shared.</summary>
    public static AssignedIds CreateEmpty() => new(new Dictionary<string, Guid>(StringComparer.Ordinal));

    /// <summary>Every assigned role with its id, roles kept verbatim.</summary>
    public IReadOnlyDictionary<string, Guid> All => roles;

    /// <summary>The assigned ids the server answered with a record of its own: assigned id → server id.</summary>
    public IReadOnlyDictionary<Guid, Guid> Superseded => superseded;

    /// <summary>
    ///     The assigned ids the account's records already held when the write was checked: a create sent again, whose
    ///     earlier application made them. The answer names each at its current version.
    /// </summary>
    public IReadOnlyCollection<Guid> Repeated => repeated;

    /// <summary>The id assigned to the route's own record (role <c>id</c>).</summary>
    public Guid? Main => TryGet(SyncRoles.Id, out var id) ? id : null;

    /// <summary>
    ///     Reads the header: a JSON object whose every value is a GUID string (<c>"D"</c>, not empty). Anything else —
    ///     an array, a string, a number, a non-GUID or repeated key — is false.
    /// </summary>
    public static bool TryParse(string? header, out AssignedIds ids)
    {
        ids = None;
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(header);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var roles = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String ||
                    !Guid.TryParseExact(property.Value.GetString(), "D", out var id) ||
                    id == Guid.Empty ||
                    !roles.TryAdd(property.Name, id))
                {
                    return false;
                }
            }

            ids = new AssignedIds(roles);

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The ids of the work running now, <see cref="None" /> outside a request.</summary>
    public static AssignedIds Of(ISyncRequestAccessor? requests) => requests?.Current?.AssignedIds ?? None;

    /// <summary>The id assigned to <paramref name="role" />, else a fresh one.</summary>
    public Guid For(string role) => TryGet(role, out var id) ? id : Guid.NewGuid();

    public bool TryGet(string role, out Guid id) => roles.TryGetValue(role, out id);

    /// <summary>
    ///     Records that <paramref name="role" />'s record is the server's <paramref name="serverId" />, when the role was
    ///     assigned an id other than it.
    /// </summary>
    public void Supersede(string role, Guid serverId)
    {
        if (TryGet(role, out var assigned) && assigned != serverId)
        {
            superseded[assigned] = serverId;
        }
    }

    /// <summary>
    ///     Records <paramref name="mappings" /> (assigned id → server id) a first application of the request's replay
    ///     stored, for an answer given from what that application did (the crash rule).
    /// </summary>
    public void Restore(IReadOnlyDictionary<Guid, Guid> mappings)
    {
        if (mappings.Count == 0)
        {
            return;
        }

        if (ReferenceEquals(this, None))
        {
            throw new InvalidOperationException("The shared empty set never holds a request's mappings.");
        }

        foreach (var (assigned, server) in mappings)
        {
            superseded[assigned] = server;
        }
    }

    /// <summary>Notes that the account already holds <paramref name="ids" />, assigned ids of a repeated create.</summary>
    public void NoteRepeated(IEnumerable<Guid> ids)
    {
        if (!ReferenceEquals(this, None))
        {
            repeated.UnionWith(ids);
        }
    }

    /// <summary>Forgets what an aborted attempt superseded (a deadlock retry).</summary>
    internal void ForgetSuperseded()
    {
        if (!ReferenceEquals(this, None))
        {
            superseded.Clear();
        }
    }
}

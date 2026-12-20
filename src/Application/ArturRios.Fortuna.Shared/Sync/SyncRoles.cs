using System.Globalization;

namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     The roles of <c>Fortuna-Assigned-Ids</c> (contract §2): which record of a write an assigned id is for. Ids inside
///     a role are lowercase <c>"D"</c> GUIDs, dates <c>yyyy-MM-dd</c>, names the server's normalized names.
/// </summary>
public static class SyncRoles
{
    /// <summary>The record the route itself creates.</summary>
    public const string Id = "id";

    public const string Outbound = "outbound";
    public const string Inbound = "inbound";
    public const string Transfer = "transfer";

    /// <summary>The root category transfers are filed under.</summary>
    public const string TransfersCategory = "category:transfers";

    /// <summary>The <paramref name="number" />th charge of an installment plan, from 1.</summary>
    public static string Charge(int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);

        return $"charge:{number.ToString(CultureInfo.InvariantCulture)}";
    }

    public static string Statement(Guid cardId, DateOnly closingDate) => $"statement:{Of(cardId, closingDate)}";

    public static string Occurrence(Guid ruleId, DateOnly date) => $"occurrence:{Of(ruleId, date)}";

    public static string Counterparty(string normalizedName) => $"counterparty:{normalizedName}";

    public static string Tag(string normalizedName) => $"tag:{normalizedName}";

    /// <summary>A category by its normalized names from the root, joined with <c>/</c>.</summary>
    public static string Category(string normalizedPath) => $"category:{normalizedPath}";

    private static string Of(Guid id, DateOnly date) =>
        id.ToString("D") + ":" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

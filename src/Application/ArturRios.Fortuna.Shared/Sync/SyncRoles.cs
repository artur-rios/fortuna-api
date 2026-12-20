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

    /// <summary>
    ///     Whether <paramref name="role" /> is one of the contract's forms, exactly as this class writes it: a fixed role,
    ///     a charge from 1, a statement or an occurrence (lowercase <c>"D"</c> id, <c>yyyy-MM-dd</c> date), or a
    ///     counterparty, tag or category by its normalized name (a category's names joined with <c>/</c>).
    /// </summary>
    public static bool IsKnown(string role)
    {
        if (role is Id or Outbound or Inbound or Transfer or TransfersCategory)
        {
            return true;
        }

        var separator = role.IndexOf(':', StringComparison.Ordinal);
        if (separator < 0)
        {
            return false;
        }

        var value = role[(separator + 1)..];

        return role[..separator] switch
        {
            "charge" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                        number >= 1 && Charge(number) == role,
            "statement" or "occurrence" => IsIdAndDate(value),
            "counterparty" or "tag" => IsNormalized(value),
            "category" => value.Split('/').All(IsNormalized),
            _ => false
        };
    }

    /// <summary>Reads an occurrence role back into its rule and date; false for any other role.</summary>
    public static bool TryParseOccurrence(string role, out Guid ruleId, out DateOnly date)
    {
        ruleId = Guid.Empty;
        date = default;
        const string prefix = "occurrence:";
        if (!role.StartsWith(prefix, StringComparison.Ordinal) || !IsIdAndDate(role[prefix.Length..]))
        {
            return false;
        }

        var parts = role[prefix.Length..].Split(':');
        ruleId = Guid.ParseExact(parts[0], "D");
        date = DateOnly.ParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture);

        return true;
    }

    private static bool IsIdAndDate(string value)
    {
        var parts = value.Split(':');

        return parts.Length == 2 &&
               Guid.TryParseExact(parts[0], "D", out var id) && id.ToString("D") == parts[0] &&
               DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static bool IsNormalized(string name) =>
        name.Length > 0 && string.Equals(name, name.Trim().ToUpperInvariant(), StringComparison.Ordinal);

    private static string Of(Guid id, DateOnly date) =>
        id.ToString("D") + ":" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

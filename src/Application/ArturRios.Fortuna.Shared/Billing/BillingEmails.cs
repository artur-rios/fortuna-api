using System.Globalization;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>A composed email: a single-line subject and a plain-text body.</summary>
public sealed record BillingEmail(string Subject, string Body);

/// <summary>
///     The text of FR-BL-17's emails. The profile holds no language yet, so the text is English and the date is
///     written both as <c>yyyy-MM-dd</c> and in full (UTC), which reads the same everywhere.
/// </summary>
public static class BillingEmails
{
    public const string EndedSubject = "Your Fortuna subscription has ended";

    public static BillingEmail Ended(string displayName, DateTimeOffset deletesAt) => new(
        EndedSubject,
        $"""
         {Greeting(displayName)}

         Your Fortuna subscription has ended, so the server no longer keeps your data in sync.

         Your data stays on the server until {LongDate(deletesAt)}. On that day the server deletes it.

         To keep your data, open Fortuna and go to Settings → Billing before then: it takes your data from the server into the app on your device.

         If you subscribe again before that date, nothing is deleted and your data stays on the server as it is.

         Fortuna
         """);

    public static BillingEmail Warning(string displayName, DateTimeOffset deletesAt) => new(
        $"Fortuna deletes your data on {ShortDate(deletesAt)}",
        $"""
         {Greeting(displayName)}

         Your Fortuna subscription has ended, and the server deletes your data on {LongDate(deletesAt)}.

         To keep your data, open Fortuna and go to Settings → Billing before then: it takes your data from the server into the app on your device.

         If you subscribe again before that date, nothing is deleted and your data stays on the server as it is.

         Fortuna
         """);

    private static string Greeting(string displayName) =>
        string.IsNullOrWhiteSpace(displayName) ? "Hello," : $"Hello {displayName.Trim()},";

    private static string ShortDate(DateTimeOffset date) =>
        date.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string LongDate(DateTimeOffset date) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{ShortDate(date)} ({date.UtcDateTime:dddd, d MMMM yyyy}, UTC)");
}

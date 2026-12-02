namespace ArturRios.Fortuna.Shared.Security;

/// <summary>How Fortuna takes an invitation code (UC-82), in one place for the handlers and the gateway.</summary>
public static class InvitationCodes
{
    /// <summary>
    ///     The code as it is sent to Heimdall: trimmed, and none when missing or blank (a sign-up form with the field
    ///     left empty sends one). Heimdall canonicalises the rest.
    /// </summary>
    public static string? Normalized(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null : code.Trim();
}

namespace ArturRios.Fortuna.Shared.Security;

/// <summary>
///     Heimdall's own words for the answers the gateway recognises by their text. Fortuna relays them through
///     <c>HeimdallAuthMessages</c>, which takes its value from here, so there is one copy. They are kept apart
///     from the messages because the gateway only reads them: the OpenAPI catalog counts a message the code
///     names as one it can answer with, and every relay reaches the gateway.
/// </summary>
public static class HeimdallAnswers
{
    /// <summary>
    ///     Heimdall's <c>AuthMessages.RegistrationByInvitationOnly</c>: its <c>403</c> to a sign-up without a code
    ///     in an <c>InviteOnly</c> scope (UC-82 AF-05).
    /// </summary>
    public const string RegistrationByInvitationOnly = "This scope accepts registrations by invitation only.";
}

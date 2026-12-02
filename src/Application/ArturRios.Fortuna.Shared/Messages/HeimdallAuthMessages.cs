using ArturRios.Fortuna.Shared.Security;

namespace ArturRios.Fortuna.Shared.Messages;

public static class HeimdallAuthMessages
{
    public const string AuthenticatedSuccessfully = "Authentication succeeded.";
    public const string SignedOutSuccessfully = "Google session signed out successfully.";
    public const string AuthenticationRejected = "The supplied authentication credentials are invalid.";
    public const string TwoFactorRejected = "The supplied two-factor challenge or factor is invalid.";
    public const string ServiceUnavailable = "The identity service is temporarily unavailable.";
    public const string EmailRequired = "Email is required.";
    public const string EmailInvalid = "Email must be a valid address.";
    public const string EmailTooLong = "Email must be at most 256 characters.";
    public const string PasswordRequired = "Password is required.";
    public const string GoogleIdTokenRequired = "Google ID token is required.";
    public const string ChallengeTokenRequired = "Challenge token is required.";
    public const string FactorRequired = "A two-factor code or recovery code is required.";
    public const string FactorAmbiguous = "Supply either a two-factor code or a recovery code, not both.";
    public const string PasswordRecoveryRequested = "If the address is registered, recovery instructions were sent.";
    public const string RegistrationRequested =
        "If this address can be registered, we've sent it an email. Follow it, then sign in.";
    public const string RegistrationUnavailable = "This instance is not accepting new accounts.";

    /// <summary>
    ///     Heimdall's <c>AuthMessages.RegistrationByInvitationOnly</c>, word for word: its <c>403</c> to a sign-up
    ///     without a code in an <c>InviteOnly</c> scope (UC-82 AF-05). The gateway recognises that refusal by the
    ///     same text, and Fortuna relays it so a client knows to ask for a code.
    /// </summary>
    public const string RegistrationByInvitationOnly = HeimdallAnswers.RegistrationByInvitationOnly;

    /// <summary>
    ///     Heimdall's <c>AuthMessages.InvitationCodeInvalid</c>: answered for a code Heimdall refused with a
    ///     <c>400</c> that named no message of its own (UC-82 AF-04).
    /// </summary>
    public const string InvitationCodeInvalid = "This invitation code is not valid.";

    /// <summary>
    ///     Heimdall's <c>AuthMessages.AccountCreated</c>: a code created the account, which can sign in now. Answered
    ///     <c>201</c>, so a client tells it from a registration awaiting its email (<c>202</c>).
    /// </summary>
    public const string AccountCreated = "Your account is ready. You can sign in now.";

    public const string InvitationCodeTooLong = "Invitation code must be at most 64 characters.";
    public const string InvitationCodeRequired = "Invitation code is required.";
    public const string InvitationCodeChecked = "Invitation code checked successfully.";
    public const string RegistrationModeReturned = "Registration mode returned successfully.";
    public const string NameRequired = "Name is required.";
    public const string NameTooLong = "Name must be at most 200 characters.";
    public const string PasswordTooShort = "Password must be at least 8 characters.";
    public const string PasswordReset = "Password reset successfully.";
    public const string EmailVerified = "Email verified successfully.";
    public const string VerificationResent = "Verification message sent successfully.";
    public const string ChallengeCodeResent =
        "If the challenge is still valid, a new code has been sent.";
    public const string TwoFactorStatusReturned = "Two-factor status returned successfully.";
    public const string TwoFactorSetupStarted = "Two-factor setup started successfully.";
    public const string TwoFactorEnabled = "Two-factor authentication enabled successfully.";
    public const string TwoFactorDisabled = "Two-factor authentication disabled successfully.";
    public const string RecoveryCodesRegenerated = "Recovery codes regenerated successfully.";
    public const string RequestRejected = "The identity request is invalid.";
    public const string TwoFactorNotFound = "No active two-factor setup was found.";
    public const string TokenRequired = "Token is required.";
    public const string NewPasswordRequired = "New password is required.";
    public const string MethodsRequired = "At least one two-factor method is required.";
    public const string MethodInvalid = "Two-factor methods must be App or Email.";
    public const string ConfirmationPasswordRequired =
        "Enter the password you chose when you signed up to finish creating your account.";
    public const string ConfirmationPasswordIncorrect =
        "That password does not match the one chosen when signing up.";
    public const string TooManyAttempts = "Too many attempts. Wait a minute and try again.";
    public const string IdentityConflict = "The identity request conflicts with the account's current state.";
    public const string ConfirmationCodeRequired = "An app or email confirmation code is required.";
}

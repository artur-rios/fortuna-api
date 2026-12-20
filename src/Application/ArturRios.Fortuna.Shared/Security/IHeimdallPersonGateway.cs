namespace ArturRios.Fortuna.Shared.Security;

/// <summary>Reads the person's own record from Heimdall, with the person's own token.</summary>
public interface IHeimdallPersonGateway
{
    /// <summary>
    ///     The email on the person's Heimdall record, or null when Heimdall is unreachable, refuses, or holds no
    ///     address.
    /// </summary>
    Task<string?> GetEmailAsync(string bearerToken, Guid subjectId, CancellationToken cancellationToken);
}

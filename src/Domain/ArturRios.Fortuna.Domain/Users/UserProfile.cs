using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Guards;
using ArturRios.Fortuna.Domain.Lifecycle;

namespace ArturRios.Fortuna.Domain.Users;

/// <summary>A local Fortuna profile keyed by an external Heimdall subject.</summary>
public sealed class UserProfile : RecordLifecycleEntity
{
    private UserProfile()
    {
    }

    public UserProfile(
        Guid externalSubject,
        string displayName,
        Currency displayCurrency,
        DateTimeOffset createdAt)
        : this(displayName, displayCurrency, createdAt)
    {
        if (externalSubject == Guid.Empty)
        {
            throw new ArgumentException("An external subject is required.", nameof(externalSubject));
        }

        ExternalSubject = externalSubject.ToString("D");
    }

    public UserProfile(
        string displayName,
        Currency displayCurrency,
        DateTimeOffset createdAt) : base(createdAt)
    {
        DisplayName = BoundedText.Required(
            displayName,
            200,
            nameof(displayName),
            "A display name between 1 and 200 characters is required.");
        DisplayCurrency = displayCurrency ?? throw new ArgumentNullException(nameof(displayCurrency));
        DisplayCurrencyId = displayCurrency.Id;
    }

    public long Id { get; private set; }
    public string? ExternalSubject { get; private set; }
    public string DisplayName { get; private set; } = string.Empty;
    public long DisplayCurrencyId { get; private set; }
    public Currency DisplayCurrency { get; private set; } = null!;

    /// <summary>The address Heimdall holds for the person, recorded for billing emails.</summary>
    public string? Email { get; private set; }

    public void RecordEmail(string email)
    {
        var normalized = BoundedText.Required(email, 320, nameof(email));
        if (!normalized.Contains('@'))
        {
            throw new ArgumentException("An email address is required.", nameof(email));
        }

        Email = normalized;
    }
}

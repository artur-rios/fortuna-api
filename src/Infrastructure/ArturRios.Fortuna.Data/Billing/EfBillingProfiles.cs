using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Billing;

public sealed class EfBillingProfiles(AppDbContext context) : IBillingProfiles
{
    public Task<BillingRecipient?> FindRecipientAsync(long userId, CancellationToken cancellationToken) =>
        context.UserProfiles
            .AsNoTracking()
            .Where(item => item.Id == userId)
            .Select(item => new BillingRecipient(item.Email, item.DisplayName))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<BillingProfile?> FindByExternalSubjectAsync(
        Guid externalSubject,
        CancellationToken cancellationToken)
    {
        var subject = externalSubject.ToString("D");

        return await context.UserProfiles
            .AsNoTracking()
            .Where(item => item.ExternalSubject == subject)
            .Select(item => new BillingProfile(item.Id, item.PublicId, item.Email))
            .SingleOrDefaultAsync(cancellationToken);
    }
}

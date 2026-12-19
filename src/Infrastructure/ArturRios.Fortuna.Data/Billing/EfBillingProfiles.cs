using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.Data.Billing;

public sealed class EfBillingProfiles(AppDbContext context) : IBillingProfiles
{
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

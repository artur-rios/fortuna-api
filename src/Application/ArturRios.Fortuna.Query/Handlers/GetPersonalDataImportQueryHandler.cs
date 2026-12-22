using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Query.Handlers;

/// <summary>The acting user's archive import (UC-92): another user's, an unknown one and an expired one are not found.</summary>
public sealed class GetPersonalDataImportQueryHandler(
    ICurrentProfileResolver profileResolver,
    IDataImportStore imports,
    TimeProvider timeProvider)
    : IQueryHandlerAsync<GetPersonalDataImportQuery, PersonalDataImportQueryOutput>
{
    public async Task<DataOutput<PersonalDataImportQueryOutput?>> HandleAsync(
        GetPersonalDataImportQuery query,
        CancellationToken cancellationToken = default)
    {
        var profile = await profileResolver.ResolveAsync();
        var import = profile is null
            ? null
            : await imports.FindOwnedAsync(profile.Id, query.JobId, cancellationToken);
        if (import is null)
        {
            return DataOutput<PersonalDataImportQueryOutput?>.New.WithError(ArchiveImportMessages.NotFound);
        }

        if (import.ExpiresAt is { } expiresAt && expiresAt <= timeProvider.GetUtcNow())
        {
            return DataOutput<PersonalDataImportQueryOutput?>.New.WithError(ArchiveImportMessages.Expired);
        }

        return DataOutput<PersonalDataImportQueryOutput?>.New
            .WithData(new PersonalDataImportQueryOutput
            {
                JobId = import.Id,
                Mode = import.Mode == DataImportMode.Replace ? "replace" : "empty",
                Status = import.Status,
                Counts = import.Status == DataImportStatus.Completed ? import.Counts : null,
                Reason = import.Status == DataImportStatus.Failed ? import.Reason : null,
                CreatedAt = import.CreatedAt,
                UpdatedAt = import.UpdatedAt,
                ExpiresAt = import.ExpiresAt
            })
            .WithMessage(ArchiveImportMessages.RetrievedSuccessfully);
    }
}

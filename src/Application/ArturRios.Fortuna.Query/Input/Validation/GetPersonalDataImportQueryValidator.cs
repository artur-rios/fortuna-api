using ArturRios.Fortuna.Shared.Messages;
using FluentValidation;

namespace ArturRios.Fortuna.Query.Input.Validation;

public sealed class GetPersonalDataImportQueryValidator : AbstractValidator<GetPersonalDataImportQuery>
{
    public GetPersonalDataImportQueryValidator()
    {
        RuleFor(query => query.JobId)
            .NotEmpty()
            .WithMessage(ArchiveImportMessages.NotFound);
    }
}

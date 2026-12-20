using ArturRios.Fortuna.Shared.Messages;
using FluentValidation;

namespace ArturRios.Fortuna.Command.Input.Validation;

public sealed class RequestPersonalDataImportCommandValidator : AbstractValidator<RequestPersonalDataImportCommand>
{
    public RequestPersonalDataImportCommandValidator()
    {
        RuleFor(command => command.Mode)
            .Must(mode => mode is RequestPersonalDataImportCommand.EmptyMode or RequestPersonalDataImportCommand.ReplaceMode)
            .WithMessage(ArchiveImportMessages.ModeInvalid);
        RuleFor(command => command.Archive)
            .Must(archive => archive is { CanRead: true, CanSeek: true, Length: > 0 })
            .WithMessage(ArchiveImportMessages.ArchiveRequired);
    }
}

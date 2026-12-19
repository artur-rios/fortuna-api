using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using FluentValidation;

namespace ArturRios.Fortuna.Command.Input.Validation;

// With payments off every route answers 404 whatever the body holds, so nothing is validated then.
public sealed class StartCheckoutCommandValidator : AbstractValidator<StartCheckoutCommand>
{
    public StartCheckoutCommandValidator(BillingOptions billing)
    {
        When(_ => billing.PaymentsEnabled, () =>
        {
            RuleFor(command => command.Plan).Must(plan => Enum.IsDefined(plan)).WithMessage(BillingMessages.PlanUnknown);
            RuleFor(command => command.Period)
                .Must(period => Enum.IsDefined(period))
                .WithMessage(BillingMessages.PeriodUnknown);
        });
    }
}

public sealed class ChangePlanCommandValidator : AbstractValidator<ChangePlanCommand>
{
    public ChangePlanCommandValidator(BillingOptions billing)
    {
        When(_ => billing.PaymentsEnabled, () =>
        {
            RuleFor(command => command.Plan).Must(plan => Enum.IsDefined(plan)).WithMessage(BillingMessages.PlanUnknown);
            RuleFor(command => command.Period)
                .Must(period => Enum.IsDefined(period))
                .WithMessage(BillingMessages.PeriodUnknown);
        });
    }
}

public sealed class GrantPlanCommandValidator : AbstractValidator<GrantPlanCommand>
{
    public GrantPlanCommandValidator(BillingOptions billing)
    {
        When(_ => billing.PaymentsEnabled, () =>
        {
            RuleFor(command => command.Plan).Must(plan => Enum.IsDefined(plan)).WithMessage(BillingMessages.PlanUnknown);
        });
    }
}

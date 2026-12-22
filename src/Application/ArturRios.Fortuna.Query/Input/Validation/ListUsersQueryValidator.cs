using ArturRios.Fortuna.Shared.Messages;
using FluentValidation;

namespace ArturRios.Fortuna.Query.Input.Validation;

public sealed class ListUsersQueryValidator : AbstractValidator<ListUsersQuery>
{
    public ListUsersQueryValidator()
    {
        RuleFor(query => query.PageNumber).GreaterThanOrEqualTo(1).WithMessage(BillingMessages.UsersInvalidPageNumber);
        RuleFor(query => query.PageSize).GreaterThanOrEqualTo(1).WithMessage(BillingMessages.UsersInvalidPageSize);
    }
}

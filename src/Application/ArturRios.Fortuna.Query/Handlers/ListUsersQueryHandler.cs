using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Pagination;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Query.Handlers;

/// <summary>
///     Answers UC-90's list (FR-BL-23): name, email, creation date and subscription of each user. With payments off it is
///     no route (SRD §5.11, UC-90's precondition), so an instance without payments lists nobody.
/// </summary>
public sealed class ListUsersQueryHandler(
    BillingOptions billing,
    IBillingUsers users,
    PaginationOptions paginationOptions)
    : IPaginatedQueryHandlerAsync<ListUsersQuery, UserSummaryOutput>
{
    public async Task<PaginatedOutput<UserSummaryOutput>> HandleAsync(
        ListUsersQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!billing.PaymentsEnabled)
        {
            return PaginatedOutput<UserSummaryOutput>.New.WithError(BillingMessages.PaymentsDisabled);
        }

        var pageSize = Math.Min(query.PageSize, paginationOptions.MaximumPageSize);
        var page = await users.ListAsync(new PageRequest(query.PageNumber, pageSize), cancellationToken);
        var items = page.Items.Select(user => new UserSummaryOutput
        {
            Id = user.Id,
            DisplayName = user.DisplayName,
            Email = user.Email,
            CreatedAt = user.CreatedAt,
            Subscription = user is { Source: { } source, Plan: { } plan, State: { } state }
                ? new SubscriptionSummary
                {
                    Source = source,
                    Plan = plan,
                    State = state,
                    EndsAt = user.EndsAt,
                    DataDeletesAt = user.DataDeletesAt
                }
                : null
        }).ToList();

        return PaginatedOutput<UserSummaryOutput>.New
            .WithData(items)
            .WithPagination(query.PageNumber, pageSize, page.TotalItems)
            .WithMessage(BillingMessages.UsersListed);
    }
}

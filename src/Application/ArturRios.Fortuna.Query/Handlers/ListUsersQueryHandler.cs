using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Pagination;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Query.Handlers;

/// <summary>
///     Answers UC-90's list: name, email, creation date and subscription of each user. It stays available with payments
///     off (FR-BL-01 names only the subscription, billing and grant routes), where no subscription is shown.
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
        var pageSize = Math.Min(query.PageSize, paginationOptions.MaximumPageSize);
        var page = await users.ListAsync(new PageRequest(query.PageNumber, pageSize), cancellationToken);
        var items = page.Items.Select(user => new UserSummaryOutput
        {
            Id = user.Id,
            DisplayName = user.DisplayName,
            Email = user.Email,
            CreatedAt = user.CreatedAt,
            Subscription = billing.PaymentsEnabled && user is { Source: { } source, Plan: { } plan, State: { } state }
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

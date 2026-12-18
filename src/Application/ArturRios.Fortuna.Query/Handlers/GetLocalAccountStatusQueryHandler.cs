using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Query.Handlers;

/// <summary>
///     Tells a client whether to offer local sign-in or creation (UC-07 AF-04). Hidden, as every
///     local-account route is, where local accounts are off.
/// </summary>
public sealed class GetLocalAccountStatusQueryHandler(
    ILocalAccountStore accounts,
    LocalAccountOptions options)
    : IQueryHandlerAsync<GetLocalAccountStatusQuery, GetLocalAccountStatusQueryOutput>
{
    public async Task<DataOutput<GetLocalAccountStatusQueryOutput?>> HandleAsync(
        GetLocalAccountStatusQuery query,
        CancellationToken cancellationToken = default)
    {
        var output = DataOutput<GetLocalAccountStatusQueryOutput?>.New;
        if (!options.Enabled)
        {
            return output.WithError(LocalAccountMessages.Disabled);
        }

        var exists = await accounts.ExistsAsync(cancellationToken);

        return output
            .WithData(new GetLocalAccountStatusQueryOutput { Exists = exists })
            .WithMessage(LocalAccountMessages.StatusRetrieved);
    }
}

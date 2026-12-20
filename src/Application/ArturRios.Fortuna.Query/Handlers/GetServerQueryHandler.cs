using ArturRios.Billing;
using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using PlanPriceAmount = ArturRios.Fortuna.Query.Output.PriceAmount;

namespace ArturRios.Fortuna.Query.Handlers;

/// <summary>
///     Answers UC-83: whether payments are on and, when they are, the plans with their allowances and the prices
///     Moneta's catalogue holds. A price whose code is not a plan of the catalogue is ignored (UC-83 AF-04).
/// </summary>
public sealed class GetServerQueryHandler(BillingOptions billing, SyncOptions sync, IPlanPrices prices)
    : IQueryHandlerAsync<GetServerQuery, ServerQueryOutput>
{
    public async Task<DataOutput<ServerQueryOutput?>> HandleAsync(
        GetServerQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!billing.PaymentsEnabled)
        {
            return DataOutput<ServerQueryOutput?>.New.WithData(new ServerQueryOutput
            {
                PaymentsEnabled = false,
                LocalCopies = sync.Enabled
            });
        }

        var priced = await prices.GetAsync(cancellationToken);

        return DataOutput<ServerQueryOutput?>.New.WithData(new ServerQueryOutput
        {
            PaymentsEnabled = true,
            LocalCopies = sync.Enabled,
            Plans =
            [
                .. Enum.GetValues<Plan>().Select(plan => new PlanOffer
                {
                    Plan = plan,
                    AttachmentBytes = PlanCatalog.AttachmentBytes(plan),
                    Connections = PlanCatalog.Connections(plan),
                    Prices = PricesOf(priced, PlanCatalog.Code(plan))
                })
            ]
        });
    }

    private static List<PlanPrice> PricesOf(IReadOnlyList<Price> priced, string code)
    {
        var result = new List<PlanPrice>();

        foreach (var (cycle, period) in new[]
                 {
                     (BillingCycles.Monthly, BillingPeriod.Monthly),
                     (BillingCycles.Yearly, BillingPeriod.Yearly)
                 })
        {
            if (priced.FirstOrDefault(price => price.Cycle == cycle && price.Code == code) is { } found)
            {
                result.Add(new PlanPrice
                {
                    Period = period,
                    Amounts =
                    [
                        .. found.Amounts
                            .OrderBy(amount => amount.CurrencyCode, StringComparer.Ordinal)
                            .Select(amount => new PlanPriceAmount
                            {
                                CurrencyCode = amount.CurrencyCode, Amount = amount.Amount
                            })
                    ]
                });
            }
        }

        return result;
    }
}

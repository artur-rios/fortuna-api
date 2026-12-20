using ArturRios.Billing;

namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>
///     The prices Moneta's catalogue holds, as the server answer shows them (FR-BL-02, FR-BL-03). Read lazily and
///     kept for a while, so most reads do not ask Moneta. With payments off Moneta is never asked.
/// </summary>
public interface IPlanPrices
{
    /// <summary>
    ///     Every price per plan code and period: the last good answer of Moneta, or empty when payments are off or
    ///     Moneta has never answered.
    /// </summary>
    Task<IReadOnlyList<Price>> GetAsync(CancellationToken cancellationToken);
}

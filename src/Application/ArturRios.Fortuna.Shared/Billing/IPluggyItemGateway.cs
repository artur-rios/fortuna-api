namespace ArturRios.Fortuna.Shared.Billing;

/// <summary>Pluggy's items, removed when a plan stops including Open Finance (FR-BL-15).</summary>
public interface IPluggyItemGateway
{
    /// <summary>
    ///     Deletes an item at Pluggy. True when it is gone: deleted now, or already absent. False when Pluggy refused,
    ///     failed, could not be reached or is not configured, so the deletion is tried again. Throws only when
    ///     <paramref name="cancellationToken" /> is cancelled.
    /// </summary>
    Task<bool> DeleteAsync(string itemId, CancellationToken cancellationToken);
}

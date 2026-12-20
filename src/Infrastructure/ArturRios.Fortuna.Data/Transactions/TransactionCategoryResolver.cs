using ArturRios.Fortuna.Data.Classification;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Domain.Classification;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Fortuna.Shared.Sync;

namespace ArturRios.Fortuna.Data.Transactions;

internal static class TransactionCategoryResolver
{
    public const string Transfers = "Transfers";

    /// <summary>The user's root "Transfers" category under its role, <c>category:transfers</c>.</summary>
    public static Task<Category> GetOrCreateTransfersAsync(
        AppDbContext context,
        UserProfile user,
        DateTimeOffset createdAt,
        AssignedIds ids,
        CancellationToken cancellationToken) => ClassificationResolver.GetOrCreateRootCategoryAsync(
        context,
        user,
        Transfers,
        createdAt,
        ids,
        cancellationToken,
        SyncRoles.TransfersCategory);
}

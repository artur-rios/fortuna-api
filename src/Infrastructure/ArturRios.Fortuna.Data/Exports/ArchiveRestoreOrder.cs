namespace ArturRios.Fortuna.Data.Exports;

/// <summary>
///     The parts a restore writes, dependencies first (docs/archive-format.md, "Order of writing"). The profile is
///     restored apart, for its display name and display currency only; every other part of the archive is never
///     restored.
/// </summary>
public static class ArchiveRestoreOrder
{
    public static IReadOnlyList<PersonalDataArchivePart> Parts { get; } =
    [
        PersonalDataArchiveCoverage.Categories,
        PersonalDataArchiveCoverage.Tags,
        PersonalDataArchiveCoverage.Counterparties,
        PersonalDataArchiveCoverage.FinancialAccounts,
        PersonalDataArchiveCoverage.CreditCards,
        PersonalDataArchiveCoverage.CreditCardStatements,
        PersonalDataArchiveCoverage.Investments,
        PersonalDataArchiveCoverage.InvestmentMovements,
        PersonalDataArchiveCoverage.InvestmentValuations,
        PersonalDataArchiveCoverage.ImportJobs,
        PersonalDataArchiveCoverage.ImportedRecords,
        PersonalDataArchiveCoverage.InstallmentPlans,
        PersonalDataArchiveCoverage.RecurringTransactions,
        PersonalDataArchiveCoverage.Transactions,
        PersonalDataArchiveCoverage.Transfers,
        PersonalDataArchiveCoverage.Budgets,
        PersonalDataArchiveCoverage.Goals,
        PersonalDataArchiveCoverage.Attachments
    ];

    /// <summary>The names of every part a restore reads, the profile included.</summary>
    public static IReadOnlySet<string> RestoredNames { get; } = new HashSet<string>(
        Parts.Select(part => part.Name).Append(PersonalDataArchiveCoverage.Profile.Name),
        StringComparer.Ordinal);
}

using System.Reflection;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Fortuna.WebApi.Tests.Sync;

/// <summary>
///     A bulk statement (<c>ExecuteUpdate</c>, <c>ExecuteDelete</c>) bypasses the change tracker, so the journal
///     interceptor never sees it: every type whose code runs one on a synced table, or on a many-to-many link table,
///     journals what it changed itself, through <see cref="SyncJournal" />. Read from the compiled code, lambdas and
///     async state machines included.
/// </summary>
public sealed class SyncJournalArchitectureTests
{
    private static readonly HashSet<string> BulkStatements = new(StringComparer.Ordinal)
    {
        nameof(EntityFrameworkQueryableExtensions.ExecuteUpdate),
        nameof(EntityFrameworkQueryableExtensions.ExecuteUpdateAsync),
        nameof(EntityFrameworkQueryableExtensions.ExecuteDelete),
        nameof(EntityFrameworkQueryableExtensions.ExecuteDeleteAsync)
    };

    // A link of a many-to-many is a shared-type entity: a dictionary of its columns.
    private static readonly HashSet<Type> SyncedTables =
        SyncResources.All.Select(resource => resource.EntityType)
            .Append(typeof(Dictionary<string, object>))
            .ToHashSet();

    [UnitFact]
    public void GivenDataAssembly_WhenBulkStatementsRead_ThenEachOnASyncedTableJournals()
    {
        var types = typeof(AppDbContext).Assembly.GetTypes().Where(type => !type.IsNested).ToArray();

        var bulk = types.Where(type => SyncedBulkStatements(type).Any()).Select(type => type.Name).ToArray();
        var unjournaled = Unjournaled(types);

        // The check reads what it should: the stores known to run bulk statements on synced tables are found.
        Assert.Subset(
            bulk.ToHashSet(),
            new HashSet<string>
            {
                "UserRecordsDeletion", "EfUserErasureStore", "EfCategoryStore", "EfCounterpartyStore"
            });
        Assert.True(unjournaled.Count == 0, string.Join(Environment.NewLine, unjournaled));
    }

    [UnitFact]
    public void GivenTypeWithAnUnjournaledBulkDelete_WhenChecked_ThenItIsReported()
    {
        var unjournaled = Unjournaled([typeof(UnjournaledBulkDeleteSample), typeof(JournaledBulkDeleteSample)]);

        var reported = Assert.Single(unjournaled);
        Assert.StartsWith(typeof(UnjournaledBulkDeleteSample).FullName!, reported, StringComparison.Ordinal);
        Assert.Contains("Tag", reported, StringComparison.Ordinal);
    }

    private static List<string> Unjournaled(IEnumerable<Type> types)
    {
        var reports = new List<string>();
        foreach (var type in types)
        {
            var tables = SyncedBulkStatements(type).Select(table => table.Name).Distinct().Order().ToArray();
            if (tables.Length > 0 && !Journals(type))
            {
                reports.Add($"{type.FullName} runs a bulk statement on {string.Join(", ", tables)} and calls no " +
                            $"{nameof(SyncJournal)} method.");
            }
        }

        return reports;
    }

    private static IEnumerable<Type> SyncedBulkStatements(Type type) =>
        IlReader.Bodies(type)
            .SelectMany(IlReader.Calls)
            .OfType<MethodInfo>()
            .Where(call => call.IsGenericMethod && BulkStatements.Contains(call.Name))
            .Select(call => call.GetGenericArguments()[0])
            .Where(SyncedTables.Contains);

    private static bool Journals(Type type) =>
        IlReader.Bodies(type).SelectMany(IlReader.Calls).Any(call => call.DeclaringType == typeof(SyncJournal));
}

/// <summary>A bulk delete of a synced table that journals nothing: the check must report it.</summary>
internal static class UnjournaledBulkDeleteSample
{
    public static Task<int> DeleteTagsAsync(AppDbContext context, long userId) =>
        context.Tags.Where(tag => tag.UserId == userId).ExecuteDeleteAsync();
}

/// <summary>The same delete, journaled: the check passes it.</summary>
internal static class JournaledBulkDeleteSample
{
    public static async Task DeleteTagsAsync(AppDbContext context, long userId, IReadOnlyCollection<Guid> tags)
    {
        await context.Tags.Where(tag => tag.UserId == userId).ExecuteDeleteAsync();
        await SyncJournal.TombstoneAsync(
            context,
            userId,
            new Dictionary<string, IReadOnlyCollection<Guid>> { ["tags"] = tags },
            CancellationToken.None);
    }
}

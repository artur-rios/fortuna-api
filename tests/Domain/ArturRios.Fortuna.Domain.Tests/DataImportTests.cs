using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Exports;
using ArturRios.Fortuna.Domain.Jobs;
using ArturRios.Fortuna.Domain.Users;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Domain.Tests;

public sealed class DataImportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    [UnitFact]
    public void GivenUpload_WhenImportCreated_ThenItIsPendingWithNoExpiry()
    {
        var user = User();
        var id = Guid.NewGuid();

        var import = new DataImport(user, id, DataImportMode.Replace, "imports/archives/a/b.zip", true, Now);

        Assert.Equal(id, import.PublicId);
        Assert.True(import.Billed);
        Assert.Equal(DataImportStatus.Pending, import.Status);
        Assert.Equal(DataImportMode.Replace, import.Mode);
        Assert.Equal(0, import.Attempts);
        Assert.Null(import.ExpiresAt);
    }

    [UnitFact]
    public void GivenRunningImport_WhenCompleted_ThenCountsAreKeptAndItExpiresAfterRetention()
    {
        var import = Import();
        import.AttachBackgroundJob(BackgroundJob.Create("personal-data-import", "{}", "import-1", null, Now));
        import.Start(Now.AddMinutes(1));

        import.Complete("{\"tags\":2}", Now.AddMinutes(2), Retention);

        Assert.Equal(DataImportStatus.Completed, import.Status);
        Assert.Equal(1, import.Attempts);
        Assert.Equal("{\"tags\":2}", import.CountsJson);
        Assert.Equal(Now.AddMinutes(2).Add(Retention), import.ExpiresAt);
    }

    [UnitFact]
    public void GivenRunningImportWhoseRunStopped_WhenStartedAgain_ThenItStaysRunningAndCountsTheClaim()
    {
        var import = Import();
        import.Start(Now);

        import.Start(Now.AddMinutes(5));

        Assert.Equal(DataImportStatus.Running, import.Status);
        Assert.Equal(2, import.Attempts);
        Assert.Equal(Now.AddMinutes(5), import.UpdatedAt);
    }

    [UnitFact]
    public void GivenFinishedImport_WhenStartedAgain_ThenItIsRejected()
    {
        var import = Import();
        import.Start(Now);
        import.Fail("refused", Now, Retention);

        Assert.Throws<InvalidOperationException>(() => import.Start(Now));
    }

    [UnitFact]
    public void GivenPendingImport_WhenCompletedBeforeStart_ThenItIsRejected()
    {
        var import = Import();

        Assert.Throws<InvalidOperationException>(() => import.Complete(null, Now, Retention));
    }

    [UnitFact]
    public void GivenRunningImport_WhenFailed_ThenReasonIsKeptAndItExpiresAfterRetention()
    {
        var import = Import();
        import.Start(Now);

        import.Fail("  not a zip  ", Now.AddMinutes(1), Retention);

        Assert.Equal(DataImportStatus.Failed, import.Status);
        Assert.Equal("not a zip", import.Reason);
        Assert.Equal(Now.AddMinutes(1).Add(Retention), import.ExpiresAt);
    }

    [UnitFact]
    public void GivenEmptyIdentifier_WhenImportCreated_ThenItIsRejected()
    {
        Assert.Throws<ArgumentException>(() =>
            new DataImport(User(), Guid.Empty, DataImportMode.Empty, "imports/archives/a/b.zip", false, Now));
    }

    private static DataImport Import() =>
        new(User(), Guid.NewGuid(), DataImportMode.Empty, "imports/archives/a/b.zip", false, Now);

    private static UserProfile User() =>
        new(Guid.NewGuid(), "Importing Owner", new Currency("BRL", "Brazilian Real", 2), Now.AddDays(-1));
}

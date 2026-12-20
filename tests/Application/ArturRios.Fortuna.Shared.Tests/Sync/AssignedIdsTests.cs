using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Shared.Tests.Sync;

public sealed class AssignedIdsTests
{
    private static readonly Guid First = Guid.Parse("0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60");
    private static readonly Guid Second = Guid.Parse("7e9a1c3b-2d4f-4a6b-8c0d-e1f2a3b4c5d6");

    [UnitFact]
    public void GivenMapOfRolesToGuids_WhenParsed_ThenEveryRoleKept()
    {
        var header = $$"""{"id":"{{First:D}}","counterparty:ACME":"{{Second.ToString("D").ToUpperInvariant()}}"}""";

        Assert.True(AssignedIds.TryParse(header, out var ids));

        Assert.Equal(2, ids.All.Count);
        Assert.Equal(First, ids.All["id"]);
        Assert.Equal(Second, ids.All["counterparty:ACME"]);
        Assert.Equal(First, ids.Main);
        Assert.Empty(ids.Superseded);
    }

    [UnitFact]
    public void GivenEmptyObject_WhenParsed_ThenValidWithNoRole()
    {
        Assert.True(AssignedIds.TryParse("{}", out var ids));

        Assert.Empty(ids.All);
        Assert.Null(ids.Main);
    }

    [UnitTheory]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("{\"id\":1}")]
    [InlineData("{\"id\":\"nope\"}")]
    [InlineData("{")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("{\"id\":\"00000000-0000-0000-0000-000000000000\"}")]
    [InlineData("{\"id\":\"0b7c5a2e6f1d4c3a9e8b1d2c3b4a5f60\"}")]
    [InlineData("{\"id\":\"0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60\",\"id\":\"7e9a1c3b-2d4f-4a6b-8c0d-e1f2a3b4c5d6\"}")]
    [InlineData("{\"id\":\"0b7c5a2e-6f1d-4c3a-9e8b-1d2c3b4a5f60\"} {}")]
    public void GivenArrayOrStringOrNonGuidValue_WhenParsed_ThenInvalid(string? header)
    {
        Assert.False(AssignedIds.TryParse(header, out var ids));
        Assert.Same(AssignedIds.None, ids);
    }

    [UnitFact]
    public void GivenAssignedRole_WhenFor_ThenAssignedId()
    {
        Assert.True(AssignedIds.TryParse($$"""{"outbound":"{{First:D}}"}""", out var ids));

        Assert.Equal(First, ids.For(SyncRoles.Outbound));
        Assert.True(ids.TryGet(SyncRoles.Outbound, out var found));
        Assert.Equal(First, found);
    }

    [UnitFact]
    public void GivenUnassignedRole_WhenFor_ThenFreshId()
    {
        Assert.True(AssignedIds.TryParse($$"""{"outbound":"{{First:D}}"}""", out var ids));

        var first = ids.For(SyncRoles.Inbound);
        var second = ids.For(SyncRoles.Inbound);

        Assert.NotEqual(Guid.Empty, first);
        Assert.NotEqual(first, second);
        Assert.NotEqual(First, first);
        Assert.False(ids.TryGet(SyncRoles.Inbound, out _));
        Assert.NotEqual(Guid.Empty, AssignedIds.None.For(SyncRoles.Id));
    }

    [UnitFact]
    public void GivenAssignedRoleAnsweredByAnotherRecord_WhenSuperseded_ThenAssignedIdMapsToServerId()
    {
        Assert.True(AssignedIds.TryParse($$"""{"counterparty:ACME":"{{First:D}}"}""", out var ids));

        ids.Supersede("counterparty:ACME", Second);

        Assert.Equal(new Dictionary<Guid, Guid> { [First] = Second }, ids.Superseded);
    }

    [UnitFact]
    public void GivenNoMappings_WhenRestoredOnTheSharedEmptySet_ThenNothingHappens()
    {
        AssignedIds.None.Restore(new Dictionary<Guid, Guid>());

        Assert.Empty(AssignedIds.None.Superseded);
    }

    [UnitFact]
    public void GivenMappings_WhenRestoredOnTheSharedEmptySet_ThenRefused()
    {
        Assert.Throws<InvalidOperationException>(() =>
            AssignedIds.None.Restore(new Dictionary<Guid, Guid> { [First] = Second }));
        Assert.Empty(AssignedIds.None.Superseded);
    }

    [UnitFact]
    public void GivenMappings_WhenRestored_ThenSuperseded()
    {
        var ids = AssignedIds.CreateEmpty();

        ids.Restore(new Dictionary<Guid, Guid> { [First] = Second });

        Assert.Equal(new Dictionary<Guid, Guid> { [First] = Second }, ids.Superseded);
    }

    [UnitFact]
    public void GivenSupersededToItself_WhenRead_ThenNotListed()
    {
        Assert.True(AssignedIds.TryParse($$"""{"counterparty:ACME":"{{First:D}}"}""", out var ids));

        ids.Supersede("counterparty:ACME", First);
        ids.Supersede("tag:FOOD", Second);
        AssignedIds.None.Supersede(SyncRoles.Id, Second);

        Assert.Empty(ids.Superseded);
        Assert.Empty(AssignedIds.None.Superseded);
    }

    [UnitFact]
    public void GivenTwoRequests_WhenEachCreatesEmptyIds_ThenEachHasItsOwnAndNeitherIsNone()
    {
        var first = AssignedIds.CreateEmpty();
        var second = AssignedIds.CreateEmpty();

        Assert.NotSame(first, second);
        Assert.NotSame(AssignedIds.None, first);
        Assert.Empty(first.All);
        Assert.Null(first.Main);
    }

    [UnitFact]
    public void GivenRequestWithIds_WhenOf_ThenItsIdsElseNone()
    {
        Assert.True(AssignedIds.TryParse($$"""{"id":"{{First:D}}"}""", out var ids));
        var request = new SyncRequest { AssignedIds = ids };

        Assert.Same(ids, AssignedIds.Of(new Accessor(request)));
        Assert.Same(AssignedIds.None, AssignedIds.Of(new Accessor(null)));
        Assert.Same(AssignedIds.None, AssignedIds.Of(null));
        Assert.Same(AssignedIds.None, new SyncRequest().AssignedIds);
    }

    private sealed class Accessor(SyncRequest? current) : ISyncRequestAccessor
    {
        public SyncRequest? Current { get; } = current;
    }
}

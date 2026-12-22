using System.Text;
using System.Text.Json;
using ArturRios.Fortuna.Data.Configuration;
using ArturRios.Fortuna.Data.Sync;
using ArturRios.Fortuna.Shared.Sync;

namespace ArturRios.Fortuna.WebApi.Sync;

/// <summary>
///     The local copy protocol's headers (contract §2), and what a write's answer carries: every synced record it changed
///     with its version (<see cref="Versions" />, with sync on) and every assigned id a natural key answered with a
///     server record (<see cref="Superseded" />, whatever the setting).
/// </summary>
public static class SyncHeaders
{
    public const string AssignedIds = "Fortuna-Assigned-Ids";
    public const string ReplayId = "Fortuna-Replay-Id";
    public const string CopyCursor = "Fortuna-Copy-Cursor";
    public const string Versions = "Fortuna-Versions";
    public const string Superseded = "Fortuna-Superseded";
    public const string Replayed = "Fortuna-Replayed";

    /// <summary>
    ///     Writes the answer's headers from <paramref name="request" /> on a 2xx (a refused or failed write changed
    ///     nothing): <c>{"versions":{"&lt;id&gt;":&lt;version&gt;,…},"purged":["&lt;id&gt;",…],"observed":["&lt;id&gt;",…]}</c>
    ///     with sync on, <c>observed</c> naming the versions reported without the request having written their records
    ///     (<see cref="SyncRequest.ObservedIds" />, R35), and the superseded ids when there are any. Past <see cref="SyncOptions.VersionsHeaderLimit" /> records (a bulk
    ///     write) the versions name the request's range of the account's journal instead,
    ///     <c>{"range":{"after":"&lt;cursor&gt;","through":B}}</c>: the request held the account's counter, so its
    ///     changes are the feed's rows after the cursor's account sequence up to B, which the device reads from the
    ///     feed. Only when its rows are one unbroken run (<see cref="SyncRequest.RangeBroken" />): a request that
    ///     committed more than once with another writer's rows between its commits lists its records, however many. The cursor carries the rate sequence <see cref="PrepareAsync" /> read. The superseded ids are never
    ///     capped. Idempotent: a second call writes the request's state again, so a caller
    ///     may apply them before the answer starts (a receipt) and the response's start applies them once more.
    ///     A replayed answer (<see cref="SyncRequest.Replayed" />) keeps the headers it was given. An answer that names
    ///     its range is refused until <see cref="PrepareAsync" /> read its rate sequence, rather than written with 0.
    /// </summary>
    public static void Apply(HttpResponse response, SyncRequest request, SyncOptions sync)
    {
        if (response.HasStarted || request.Replayed)
        {
            return;
        }

        if (NamesRange(response, request, sync) && request.RangeRateSequence is null)
        {
            throw new InvalidOperationException(
                $"The answer names its journal range: call {nameof(SyncHeaders)}.{nameof(PrepareAsync)} before " +
                $"{nameof(Apply)}, so its cursor carries the exchange rates' sequence.");
        }

        response.Headers.Remove(Versions);
        response.Headers.Remove(Superseded);
        if (response.StatusCode is < StatusCodes.Status200OK or >= StatusCodes.Status300MultipleChoices)
        {
            return;
        }

        if (sync.Enabled)
        {
            response.Headers[Versions] = NamesRange(response, request, sync)
                ? RangeValue(request)
                : VersionsValue(request);
        }

        if (request.AssignedIds.Superseded.Count > 0)
        {
            response.Headers[Superseded] = SupersededValue(request.AssignedIds);
        }
    }

    private static string VersionsValue(SyncRequest request) => Json(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("versions");
        foreach (var (id, version) in request.Versions)
        {
            writer.WriteNumber(id.ToString("D"), version);
        }

        writer.WriteEndObject();
        writer.WriteStartArray("purged");
        foreach (var id in request.Purged)
        {
            writer.WriteStringValue(id.ToString("D"));
        }

        writer.WriteEndArray();
        writer.WriteStartArray("observed");
        foreach (var id in request.ObservedIds)
        {
            writer.WriteStringValue(id.ToString("D"));
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    });

    /// <summary>
    ///     Reads what the answer's headers need beyond the request's state, before <see cref="Apply" />: the exchange
    ///     rates' sequence, for an answer that names its range only.
    /// </summary>
    public static async Task PrepareAsync(HttpContext context, SyncRequest request, SyncOptions sync)
    {
        if (!NamesRange(context.Response, request, sync) || request.RangeRateSequence is not null)
        {
            return;
        }

        var services = context.RequestServices;
        request.RangeRateSequence = await services.GetRequiredService<SyncJournalWriter>()
            .RateSequenceAsync(services.GetRequiredService<AppDbContext>(), CancellationToken.None);
    }

    // A successful answer with sync on that changed more records than the header lists, on an account it can name,
    // whose journal rows are one unbroken run: a range with a gap could name another writer's rows (R36).
    private static bool NamesRange(HttpResponse response, SyncRequest request, SyncOptions sync) =>
        sync.Enabled &&
        response.StatusCode is >= StatusCodes.Status200OK and < StatusCodes.Status300MultipleChoices &&
        request.ChangeCount > sync.VersionsHeaderLimit &&
        request is { Range: not null, RangeBroken: false, AccountId: not null };

    private static string RangeValue(SyncRequest request) => Json(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("range");
        writer.WriteString("after",
            new SyncCursor(request.AccountId!.Value, request.Range!.After, request.RangeRateSequence!.Value).Encode());
        writer.WriteNumber("through", request.Range.Through);
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    private static string SupersededValue(AssignedIds ids) => Json(writer =>
    {
        writer.WriteStartObject();
        foreach (var (device, server) in ids.Superseded)
        {
            writer.WriteString(device.ToString("D"), server.ToString("D"));
        }

        writer.WriteEndObject();
    });

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

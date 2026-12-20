using System.Text;
using System.Text.Json;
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
    public const string Versions = "Fortuna-Versions";
    public const string Superseded = "Fortuna-Superseded";
    public const string Replayed = "Fortuna-Replayed";

    /// <summary>
    ///     Writes the answer's headers from <paramref name="request" /> on a 2xx (a refused or failed write changed
    ///     nothing): <c>{"versions":{"&lt;id&gt;":&lt;version&gt;,…},"purged":["&lt;id&gt;",…]}</c> with sync on, and
    ///     the superseded ids when there are any. Past <see cref="SyncOptions.VersionsHeaderLimit" /> records (a bulk
    ///     write) the versions name the request's range of the account's journal instead,
    ///     <c>{"range":{"after":A,"through":B}}</c>: the request held the account's counter, so its changes are the
    ///     feed's rows after A up to B, which the device reads from the feed. The superseded ids are never capped. Idempotent: a second call writes the request's state again, so a caller
    ///     may apply them before the answer starts (a receipt) and the response's start applies them once more.
    /// </summary>
    public static void Apply(HttpResponse response, SyncRequest request, SyncOptions sync)
    {
        if (response.HasStarted)
        {
            return;
        }

        response.Headers.Remove(Versions);
        response.Headers.Remove(Superseded);
        if (response.StatusCode is < StatusCodes.Status200OK or >= StatusCodes.Status300MultipleChoices)
        {
            return;
        }

        if (sync.Enabled)
        {
            response.Headers[Versions] =
                request.ChangeCount > sync.VersionsHeaderLimit &&
                request.Range is { } range
                    ? RangeValue(range)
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
        writer.WriteEndObject();
    });

    private static string RangeValue(SyncRange range) => Json(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("range");
        writer.WriteNumber("after", range.After);
        writer.WriteNumber("through", range.Through);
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

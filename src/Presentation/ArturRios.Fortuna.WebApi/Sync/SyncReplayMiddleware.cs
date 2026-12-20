using System.Text.Json;
using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Output;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace ArturRios.Fortuna.WebApi.Sync;

/// <summary>
///     Answers a replayed write once (contract §2, FR-SY on receipts). With sync on, a write carrying
///     <c>Fortuna-Replay-Id</c> claims its account's receipt of that replay before it runs:
///     <list type="bullet">
///         <item>already answered: the stored status, headers and body again, with <c>Fortuna-Replayed: true</c>;</item>
///         <item>
///             claimed by a delivery still running: 503 with <c>Retry-After</c>, so the device sends it again later
///             rather than applying it twice or meeting its own write as a 412;
///         </item>
///         <item>
///             claimed, but the account's journal or stored mappings already carry the replay id (the write committed
///             and its receipt was lost, a crash): the crash rule, 200 <c>ReplayApplied</c> with the
///             <c>Fortuna-Versions</c> and <c>Fortuna-Superseded</c> of what it applied, kept as the receipt;
///         </item>
///         <item>
///             claimed: the write runs with its answer held back, which is kept as the receipt when its status is one a
///             device would get again (<see cref="ReplayReceipts.IsKept" />) and otherwise releases the claim. An answer
///             longer than <see cref="SyncOptions.ReceiptBodyLimit" /> is sent as it is written and not kept.
///         </item>
///     </list>
///     Runs right after <see cref="SyncRequestMiddleware" />, which has read the replay id and the account. A deadlock
///     retry happens inside the one request, so its receipt is the successful attempt's answer.
/// </summary>
public sealed class SyncReplayMiddleware(RequestDelegate next, ILogger<SyncReplayMiddleware> logger)
{
    public const int RetryAfterSeconds = 5;

    // What a receipt keeps of an answer besides its status and body.
    private static readonly string[] KeptHeaders =
        [HeaderNames.ContentType, HeaderNames.Location, SyncHeaders.Versions, SyncHeaders.Superseded];

    public async Task InvokeAsync(
        HttpContext context,
        ISyncRequestAccessor requests,
        IReplayReceiptStore receipts,
        SyncOptions sync,
        TimeProvider time)
    {
        if (!sync.Enabled || !SyncRequestMiddleware.IsWrite(context.Request.Method) ||
            requests.Current is not { ReplayId: { } replayId, AccountId: { } account } request)
        {
            await next(context);

            return;
        }

        var claim = await receipts.ClaimAsync(account, replayId, time.GetUtcNow(), context.RequestAborted);
        switch (claim.Outcome)
        {
            case ReplayClaimOutcome.Answered:
                await AnswerAsync(context, request, claim.Answer!);

                return;
            case ReplayClaimOutcome.InProgress:
                await RetryLaterAsync(context);

                return;
        }

        try
        {
            var applied = await receipts.AppliedAsync(account, replayId, context.RequestAborted);
            if (applied.Applied)
            {
                await AnswerAppliedAsync(context, request, applied, receipts, sync, time);

                return;
            }

            await RunAsync(context, request, receipts, sync, time);
        }
        catch
        {
            await ReleaseAsync(receipts, account, replayId);
            throw;
        }
    }

    // The write runs with its answer held back: kept, or the claim released, before a byte of it is sent.
    private async Task RunAsync(
        HttpContext context,
        SyncRequest request,
        IReplayReceiptStore receipts,
        SyncOptions sync,
        TimeProvider time)
    {
        var (account, replayId) = (request.AccountId!.Value, request.ReplayId!);
        var prior = context.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
        var held = new HeldBody(prior.Stream, sync.ReceiptBodyLimit);
        var holding = new StreamResponseBodyFeature(held, prior);
        context.Features.Set<IHttpResponseBodyFeature>(holding);
        try
        {
            await next(context);
            await holding.CompleteAsync();
        }
        finally
        {
            context.Features.Set(prior);
        }

        if (held.Sent)
        {
            // Too long to keep: it went out as it was written. A repeat finds what it applied (the crash rule).
            await ReleaseAsync(receipts, account, replayId);

            return;
        }

        var response = context.Response;
        await SyncHeaders.PrepareAsync(context, request, sync);
        SyncHeaders.Apply(response, request, sync);
        if (ReplayReceipts.IsKept(response.StatusCode))
        {
            await receipts.CompleteAsync(
                account, replayId, new StoredReplay(response.StatusCode, Kept(response), held.Content.ToArray()),
                time.GetUtcNow(), CancellationToken.None);
        }
        else
        {
            await receipts.ReleaseAsync(account, replayId, CancellationToken.None);
        }

        if (!held.Content.IsEmpty)
        {
            await response.Body.WriteAsync(held.Content, context.RequestAborted);
        }
    }

    // The crash rule: the write committed and its receipt was lost; the answer is what the journal says it applied.
    private static async Task AnswerAppliedAsync(
        HttpContext context,
        SyncRequest request,
        SyncVersions applied,
        IReplayReceiptStore receipts,
        SyncOptions sync,
        TimeProvider time)
    {
        request.BeginAttempt();
        foreach (var (id, version) in applied.Versions)
        {
            request.Recorded(id, version, SyncChangeKind.Upsert);
        }

        foreach (var id in applied.Purged)
        {
            request.Recorded(id, 0, SyncChangeKind.Purge);
        }

        if (applied.Range is { } range)
        {
            request.Sequenced(range.After + 1, range.Through);
        }

        request.AssignedIds.Restore(applied.Superseded);
        request.SupersededStored(applied.Superseded.Keys);

        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json; charset=utf-8";
        await SyncHeaders.PrepareAsync(context, request, sync);
        SyncHeaders.Apply(response, request, sync);
        var json = context.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var body = JsonSerializer.SerializeToUtf8Bytes(
            DataOutput<object?>.New.WithMessage(SyncMessages.ReplayApplied), json);
        await receipts.CompleteAsync(
            request.AccountId!.Value, request.ReplayId!, new StoredReplay(response.StatusCode, Kept(response), body),
            time.GetUtcNow(), CancellationToken.None);

        request.Replayed = true;
        response.Headers[SyncHeaders.Replayed] = "true";
        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, context.RequestAborted);
    }

    // A receipt's answer, as it was first given: its headers stand (SyncHeaders.Apply leaves a replayed answer alone).
    private static async Task AnswerAsync(HttpContext context, SyncRequest request, StoredReplay answer)
    {
        request.Replayed = true;
        var response = context.Response;
        response.StatusCode = answer.Status;
        foreach (var (name, value) in answer.Headers)
        {
            response.Headers[name] = value;
        }

        response.Headers[SyncHeaders.Replayed] = "true";
        response.ContentLength = answer.Body.Length;
        if (answer.Body.Length > 0)
        {
            await response.Body.WriteAsync(answer.Body, context.RequestAborted);
        }
    }

    private static async Task RetryLaterAsync(HttpContext context)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await response.WriteAsJsonAsync(
            DataOutput<object?>.New.WithError(SyncMessages.ReplayInProgress), context.RequestAborted);
    }

    private static Dictionary<string, string> Kept(HttpResponse response) =>
        KeptHeaders
            .Where(name => response.Headers.ContainsKey(name))
            .ToDictionary(name => name, name => response.Headers[name].ToString(), StringComparer.OrdinalIgnoreCase);

    // A failed release leaves a claim that times out; it must not hide the failure that led to it.
    private async Task ReleaseAsync(IReplayReceiptStore receipts, Guid account, string replayId)
    {
        try
        {
            await receipts.ReleaseAsync(account, replayId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The claim of replay {ReplayId} was not released; it times out instead",
                replayId);
        }
    }

    /// <summary>
    ///     Holds an answer's body up to <paramref name="limit" /> bytes, so it can be kept before it is sent. Past the
    ///     limit it sends what it held and everything after straight to <paramref name="inner" /> (a long or streamed
    ///     answer goes out as it would without a receipt).
    /// </summary>
    private sealed class HeldBody(Stream inner, int limit) : Stream
    {
        private MemoryStream? held = new();

        /// <summary>Whether the body went past the limit and was sent.</summary>
        public bool Sent => held is null;

        public ReadOnlyMemory<byte> Content =>
            held is { } buffer ? buffer.GetBuffer().AsMemory(0, (int)buffer.Length) : ReadOnlyMemory<byte>.Empty;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Holds(count))
            {
                held!.Write(buffer, offset, count);

                return;
            }

            if (Release() is { } pending)
            {
                inner.Write(pending.Span);
            }

            inner.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Holds(buffer.Length))
            {
                held!.Write(buffer.Span);

                return;
            }

            if (Release() is { } pending)
            {
                await inner.WriteAsync(pending, cancellationToken);
            }

            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush()
        {
            if (held is null)
            {
                inner.Flush();
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            held is null ? inner.FlushAsync(cancellationToken) : Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private bool Holds(int count) => held is { } buffer && buffer.Length + count <= limit;

        // Stops holding: what was held, to be sent first.
        private ReadOnlyMemory<byte>? Release()
        {
            if (held is not { } buffer)
            {
                return null;
            }

            held = null;

            return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        }
    }
}

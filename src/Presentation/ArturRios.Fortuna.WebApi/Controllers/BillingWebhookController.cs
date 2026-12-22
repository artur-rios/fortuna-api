using System.Text;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Output;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Fortuna.WebApi.Controllers;

/// <summary>The payment provider's events (UC-89, FR-BL-06).</summary>
[ApiController]
[Route("api/billing")]
public sealed class BillingWebhookController : FortunaController
{
    /// <summary>The rate-limit policy of the webhook: 300 requests a minute per client address.</summary>
    public const string RateLimitPolicy = "BillingWebhook";

    /// <summary>The requests a client address may send in a minute, far above Moneta's own rate.</summary>
    public const int RateLimitPermits = 300;

    /// <summary>The largest body read: a subscription event is a few kilobytes.</summary>
    private const int MaxBodyBytes = 65_536;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static readonly IReadOnlyDictionary<string, int> Statuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [BillingMessages.PaymentsDisabled] = StatusCodes.Status404NotFound,
            [BillingMessages.UnknownProvider] = StatusCodes.Status404NotFound,
            [BillingMessages.InvalidSignature] = StatusCodes.Status401Unauthorized,
            [BillingMessages.EventUnreadable] = StatusCodes.Status400BadRequest
        });

    protected override IReadOnlyDictionary<string, int> StatusMap => Statuses;

    /// <summary>
    ///     Receives one event of the payment provider <c>{provider}</c> names (<c>moneta</c>). Anonymous: the provider
    ///     signs its own request, so the raw body and the headers are handed to it unread, never bound from JSON. 200
    ///     for every authentic event, applied or not; 401 when the signature is refused and 400 when the body is not an
    ///     event, recording nothing; 404 for another provider or while payments are off. A body over 64 KiB is refused
    ///     by the server. Limited to 300 requests a minute per address (429 beyond).
    /// </summary>
    [HttpPost("{provider}/webhook")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicy)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<DataOutput<ReceiveBillingEventCommandOutput?>>> Receive(string provider)
    {
        string body;
        using (var reader = new StreamReader(Request.Body, Utf8, detectEncodingFromByteOrderMarks: false))
        {
            body = await reader.ReadToEndAsync(HttpContext.RequestAborted);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in Request.Headers)
        {
            headers[name] = string.Join(",", values.ToArray());
        }

        return await SendAsync<ReceiveBillingEventCommand, ReceiveBillingEventCommandOutput>(
            new ReceiveBillingEventCommand { Provider = provider, Headers = headers, Body = body });
    }
}

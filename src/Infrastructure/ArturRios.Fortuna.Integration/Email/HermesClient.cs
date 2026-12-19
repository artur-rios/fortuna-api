using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Fortuna.Shared.Billing;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Integration.Email;

/// <summary>
///     <see cref="IHermesClient" /> over Hermes' one endpoint, <c>POST api/emails</c>, with Fortuna's API key as a bearer
///     token (ported from moneta-api). Hermes sets the sender from the key. Neither the address, the text nor the key
///     is ever logged.
/// </summary>
public sealed class HermesClient(
    HttpClient http,
    BillingOptions options,
    ILogger<HermesClient> logger) : IHermesClient
{
    public const string EmailsPath = "api/emails";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<EmailDeliveryOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, EmailsPath)
            {
                Content = JsonContent.Create(
                    new { to = message.To, subject = message.Subject, body = message.Body },
                    options: JsonOptions)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.HermesApiKey);

            // The status alone says what became of the message: an accepted one is never sent twice because its
            // answer could not be read.
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return EmailDeliveryOutcome.Accepted;
            }

            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                status >= 500)
            {
                logger.LogWarning("Hermes could not take an email now: HTTP {StatusCode}", status);

                return EmailDeliveryOutcome.RetryLater;
            }

            logger.LogWarning("Hermes refused an email: HTTP {StatusCode}", status);

            return EmailDeliveryOutcome.Refused;
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning("Hermes could not be reached ({Failure})", exception.HttpRequestError);

            return EmailDeliveryOutcome.RetryLater;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Hermes did not answer in time");

            return EmailDeliveryOutcome.RetryLater;
        }
    }
}

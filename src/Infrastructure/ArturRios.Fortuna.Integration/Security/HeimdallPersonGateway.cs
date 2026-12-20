using System.Net.Http.Headers;
using System.Text.Json;
using ArturRios.Fortuna.Shared.Security;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Integration.Security;

public sealed class HeimdallPersonGateway(
    HttpClient httpClient,
    ILogger<HeimdallPersonGateway>? logger = null) : IHeimdallPersonGateway
{
    public async Task<string?> GetEmailAsync(string bearerToken, Guid subjectId, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"api/persons/{subjectId:D}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Heimdall person lookup failed with status {StatusCode}.", (int)response.StatusCode);

                return null;
            }

            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("email", out var email) &&
                email.ValueKind == JsonValueKind.String &&
                email.GetString() is { } address &&
                !string.IsNullOrWhiteSpace(address))
            {
                return address.Trim();
            }

            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or
            JsonException or NotSupportedException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            logger?.LogWarning("Heimdall person lookup failed: {ExceptionType}.", exception.GetType().Name);

            return null;
        }
    }
}

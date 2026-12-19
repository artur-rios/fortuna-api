using System.Net;
using System.Text.Json;
using ArturRios.Fortuna.Shared.Billing;

namespace ArturRios.Fortuna.Integration.Ingestion;

/// <summary>
///     Deletes Pluggy items (<c>DELETE items/{id}</c>) under a fresh API key, as <see cref="PluggyConnectionGateway" />
///     reads them. An item Pluggy no longer has (404) is gone, which is what was asked.
/// </summary>
public sealed class PluggyItemGateway(
    HttpClient client,
    PluggySourceOptions options) : IPluggyItemGateway
{
    public async Task<bool> DeleteAsync(string itemId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        if (!options.IsNetworkAvailable ||
            string.IsNullOrWhiteSpace(options.ClientId) ||
            string.IsNullOrWhiteSpace(options.ClientSecret) ||
            options.BaseUri is null)
        {
            return false;
        }

        try
        {
            var credential = await PluggyApiKeyClient.RequestAsync(client, options, cancellationToken);
            if (credential.Outcome != PluggyApiKeyOutcome.Issued)
            {
                return false;
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Delete,
                $"items/{Uri.EscapeDataString(itemId)}");
            request.Headers.Add("X-API-KEY", credential.ApiKey);
            using var response = await client.SendAsync(request, cancellationToken);

            return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

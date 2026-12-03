using Polly;
using System.Net;
using System.Text.Json;

namespace NTG.Agent.AITools.SearchOnlineTool.Extensions;

internal static class HttpClientExtensions
{
    /// <summary>
    /// Sends a search provider request and parses the JSON response. Network, HTTP and parsing
    /// failures surface as <see cref="InvalidOperationException"/> naming the provider.
    /// </summary>
    public static async Task<JsonDocument> SendSearchRequestAsync(
        this HttpClient httpClient,
        HttpRequestMessage request,
        string providerName,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);
        }
        // HttpRequestException covers DNS/connection/TLS failures and TaskCanceledException covers HttpClient timeouts.
        // ExecutionRejectedException covers the host's standard resilience handler (timeouts, open circuit).
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or ExecutionRejectedException)
            && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Failed to reach {providerName}: {ex.Message}", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var hint = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? " Check the configured API key."
                    : string.Empty;
                throw new InvalidOperationException($"{providerName} returned HTTP {(int)response.StatusCode}.{hint}");
            }

            try
            {
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"{providerName} returned an invalid response.", ex);
            }
        }
    }
}

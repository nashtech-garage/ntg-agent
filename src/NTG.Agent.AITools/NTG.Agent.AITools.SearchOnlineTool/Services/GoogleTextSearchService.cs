using NTG.Agent.AITools.SearchOnlineTool.Dtos;
using NTG.Agent.AITools.SearchOnlineTool.Extensions;

namespace NTG.Agent.AITools.SearchOnlineTool.Services;

/// <summary>
/// Searches with the Google Custom Search JSON API (https://developers.google.com/custom-search/v1/overview).
/// Kept so existing Google setups keep working; Google retires this API on 2027-01-01. Google returns
/// only a short snippet per result, so the pages are scraped for their content.
/// </summary>
public sealed class GoogleTextSearchService : ITextSearchService
{
    private const string SearchEndpoint = "https://www.googleapis.com/customsearch/v1";

    // The Custom Search JSON API returns at most 10 results per request.
    private const int MaxResults = 10;

    private readonly HttpClient _httpClient;
    private readonly string? _apiKey;
    private readonly string? _searchEngineId;

    public GoogleTextSearchService(HttpClient httpClient, string? apiKey, string? searchEngineId)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _apiKey = apiKey;
        _searchEngineId = searchEngineId;
    }

    public bool ReturnsPageContent => false;

    public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int top, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey) || string.IsNullOrWhiteSpace(_searchEngineId))
        {
            throw new InvalidOperationException(
                "The Google search API key or engine ID is not configured on the server (Google:ApiKey, Google:SearchEngineId).");
        }

        var requestUri = $"{SearchEndpoint}?key={Uri.EscapeDataString(_apiKey)}&cx={Uri.EscapeDataString(_searchEngineId)}" +
            $"&q={Uri.EscapeDataString(query)}&num={Math.Min(top, MaxResults)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);

        using var json = await _httpClient.SendSearchRequestAsync(request, "Google", cancellationToken);
        // A query with no hits comes back without "items".
        if (!json.RootElement.TryGetProperty("items", out var items))
        {
            return [];
        }

        return items.EnumerateArray()
            .Select(item => new WebSearchResult
            {
                Title = item.GetStringOrEmpty("title"),
                Url = item.GetStringOrEmpty("link"),
                Content = item.GetStringOrEmpty("snippet")
            })
            .Where(result => result.Url.Length > 0)
            .ToList();
    }
}

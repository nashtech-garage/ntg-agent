using NTG.Agent.AITools.SearchOnlineTool.Dtos;
using NTG.Agent.AITools.SearchOnlineTool.Extensions;

namespace NTG.Agent.AITools.SearchOnlineTool.Services;

/// <summary>
/// Searches Google through SerpApi (https://serpapi.com/search-api). SerpApi returns only a short
/// snippet per result, so the pages are scraped for their content.
/// </summary>
public sealed class SerpApiTextSearchService : ITextSearchService
{
    private const string SearchEndpoint = "https://serpapi.com/search.json";

    private readonly HttpClient _httpClient;
    private readonly string? _apiKey;

    public SerpApiTextSearchService(HttpClient httpClient, string? apiKey)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _apiKey = apiKey;
    }

    public bool ReturnsPageContent => false;

    public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int top, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new InvalidOperationException("The web search API key is not configured on the server (WebSearch:ApiKey).");
        }

        var requestUri = $"{SearchEndpoint}?engine=google&q={Uri.EscapeDataString(query)}&num={top}&api_key={Uri.EscapeDataString(_apiKey)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);

        using var json = await _httpClient.SendSearchRequestAsync(request, "SerpApi", cancellationToken);
        // A query with no hits comes back as 200 with an "error" message and no organic_results.
        if (!json.RootElement.TryGetProperty("organic_results", out var items))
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
            .Take(top)
            .ToList();
    }
}

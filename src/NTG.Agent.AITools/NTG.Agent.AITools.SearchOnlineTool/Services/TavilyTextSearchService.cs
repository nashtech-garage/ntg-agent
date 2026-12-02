using NTG.Agent.AITools.SearchOnlineTool.Dtos;
using NTG.Agent.AITools.SearchOnlineTool.Extensions;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace NTG.Agent.AITools.SearchOnlineTool.Services;

/// <summary>
/// Searches with Tavily (https://docs.tavily.com/documentation/api-reference/endpoint/search).
/// Tavily returns the parts of each page relevant to the query, so the pages need not be scraped.
/// </summary>
public sealed class TavilyTextSearchService : ITextSearchService
{
    private const string SearchEndpoint = "https://api.tavily.com/search";

    private readonly HttpClient _httpClient;
    private readonly string? _apiKey;

    public TavilyTextSearchService(HttpClient httpClient, string? apiKey)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _apiKey = apiKey;
    }

    public bool ReturnsPageContent => true;

    public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int top, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new InvalidOperationException("The web search API key is not configured on the server (WebSearch:ApiKey).");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, SearchEndpoint)
        {
            Content = JsonContent.Create(new { query, max_results = top })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using var json = await _httpClient.SendSearchRequestAsync(request, "Tavily", cancellationToken);
        if (!json.RootElement.TryGetProperty("results", out var items))
        {
            return [];
        }

        return items.EnumerateArray()
            .Select(item => new WebSearchResult
            {
                Title = item.GetStringOrEmpty("title"),
                Url = item.GetStringOrEmpty("url"),
                Content = item.GetStringOrEmpty("content")
            })
            .Where(result => result.Url.Length > 0)
            .ToList();
    }
}

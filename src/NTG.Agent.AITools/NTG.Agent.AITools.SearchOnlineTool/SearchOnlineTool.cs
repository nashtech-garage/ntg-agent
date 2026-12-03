using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using NTG.Agent.AITools.SearchOnlineTool.Dtos;
using NTG.Agent.AITools.SearchOnlineTool.Extensions;
using NTG.Agent.AITools.SearchOnlineTool.Services;
using System.ComponentModel;
using System.Text.Json;

namespace NTG.Agent.MCP.Server.McpTools;

[McpServerToolType]
public sealed class SearchOnlineTool
{
    private const int MaxResults = 10;

    private readonly ITextSearchService _textSearchService;

    private readonly IWebScraper _webScraper;

    private readonly ILogger<SearchOnlineTool> _logger;

    public SearchOnlineTool(
        ITextSearchService textSearchService,
        IWebScraper webScraper,
        ILogger<SearchOnlineTool> logger)
    {
        _textSearchService = textSearchService;
        _webScraper = webScraper;
        _logger = logger;
    }

    [McpServerTool, Description("Search the web for up-to-date information, such as news, prices or anything that " +
        "may have changed after your training data. Returns the title, URL and content of each result; cite the URLs " +
        "you use.")]
    public async Task<string> SearchOnlineAsync(
    [Description("the value to search")] string query,
    [Description("Maximum number of online search results to fetch")] int top = 3,
    CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return "Web search failed: the query is empty.";
        }

        IReadOnlyList<WebSearchResult> results;
        try
        {
            results = await _textSearchService.SearchAsync(query, Math.Clamp(top, 1, MaxResults), cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Web search failed.");
            return $"Web search failed: {ex.Message}";
        }

        if (!_textSearchService.ReturnsPageContent)
        {
            results = await Task.WhenAll(results.Select(result => WithPageContentAsync(result, cancellationToken)));
        }

        return JsonSerializer.Serialize(results);
    }

    // Replaces the provider's snippet with the scraped page text, keeping the snippet if the page cannot be read.
    private async Task<WebSearchResult> WithPageContentAsync(WebSearchResult result, CancellationToken cancellationToken)
    {
        try
        {
            var webPage = await _webScraper.GetContentAsync(result.Url, cancellationToken);
            var pageText = webPage.Success ? webPage.Content.ToString().CleanHtml() : string.Empty;
            if (pageText.Length > 0)
            {
                result.Content = pageText;
            }
        }
        // One unreadable page (network error, timeout, open circuit, bad URL or content) must not fail the
        // whole search, so any failure keeps the snippet. Only the caller's cancellation is rethrown.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "Could not read {Url}; keeping the search snippet.", result.Url);
        }

        return result;
    }
}

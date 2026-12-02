using NTG.Agent.AITools.SearchOnlineTool.Dtos;

namespace NTG.Agent.AITools.SearchOnlineTool.Services;

/// <summary>
/// A web search provider, selected by the <c>WebSearch:Provider</c> setting.
/// </summary>
public interface ITextSearchService
{
    /// <summary>
    /// True when <see cref="WebSearchResult.Content"/> already holds the page text relevant to the
    /// query; false when it is only a short snippet and the page has to be scraped.
    /// </summary>
    bool ReturnsPageContent { get; }

    /// <exception cref="InvalidOperationException">The API key is missing or rejected, or the provider failed.</exception>
    Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int top, CancellationToken cancellationToken = default);
}

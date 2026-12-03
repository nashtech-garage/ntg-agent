using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NTG.Agent.AITools.SearchOnlineTool.Dtos;
using NTG.Agent.AITools.SearchOnlineTool.Services;
using NTG.Agent.MCP.Server.McpTools;
using Polly.CircuitBreaker;
using Polly.Timeout;
using System.Text.Json;

namespace NTG.Agent.MCP.Server.Tests.Services;

public sealed class SearchOnlineToolTests
{
    private Mock<ITextSearchService> _search = null!;
    private Mock<IWebScraper> _scraper = null!;
    private SearchOnlineTool _tool = null!;

    [SetUp]
    public void SetUp()
    {
        _search = new Mock<ITextSearchService>();
        _scraper = new Mock<IWebScraper>();
        _tool = new SearchOnlineTool(_search.Object, _scraper.Object, NullLogger<SearchOnlineTool>.Instance);
    }

    [Test]
    public async Task SearchOnline_ProviderReturnsPageContent_DoesNotScrape()
    {
        SetupSearch(returnsPageContent: true, Result("https://a.example", "Relevant text."));

        var results = Parse(await _tool.SearchOnlineAsync("gold"));

        Assert.That(results.Single().Content, Is.EqualTo("Relevant text."));
        _scraper.VerifyNoOtherCalls();
    }

    [Test]
    public async Task SearchOnline_SnippetProvider_ScrapesEachPageAndKeepsOrder()
    {
        SetupSearch(returnsPageContent: false,
            Result("https://a.example", "Snippet A"),
            Result("https://b.example", "Snippet B"));
        SetupPage("https://a.example", "<p>Page <b>A</b></p>");
        SetupPage("https://b.example", "<script>x()</script>Page B");

        var results = Parse(await _tool.SearchOnlineAsync("gold"));

        Assert.That(results.Select(r => r.Url), Is.EqualTo(new List<string> { "https://a.example", "https://b.example" }));
        Assert.That(results.Select(r => r.Content), Is.EqualTo(new List<string> { "Page A", "Page B" }));
    }

    [Test]
    public async Task SearchOnline_PageCannotBeScraped_KeepsSnippet()
    {
        SetupSearch(returnsPageContent: false,
            Result("https://down.example", "Snippet down"),
            Result("https://blocked.example", "Snippet blocked"));
        _scraper.Setup(s => s.GetContentAsync("https://down.example", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused"));
        _scraper.Setup(s => s.GetContentAsync("https://blocked.example", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebScraperResult { Success = false, Error = "HTTP error, status code: Forbidden" });

        var results = Parse(await _tool.SearchOnlineAsync("gold"));

        Assert.That(results.Select(r => r.Content), Is.EqualTo(new List<string> { "Snippet down", "Snippet blocked" }));
    }

    // Includes the Polly exceptions the host's standard resilience handler throws for timeouts and open circuits.
    [Test]
    public async Task SearchOnline_AnyPageFailure_KeepsThatSnippetAndOtherPages()
    {
        var failures = new Exception[]
        {
            new TimeoutRejectedException(),
            new BrokenCircuitException(),
            new TaskCanceledException("HttpClient.Timeout elapsed"),
            new FormatException("Bad content type"),
            new IOException("Connection reset")
        };
        var results = failures.Select((_, i) => Result($"https://fail{i}.example", $"Snippet {i}"))
            .Append(Result("https://ok.example", "Snippet ok"))
            .ToArray();
        SetupSearch(returnsPageContent: false, results);
        for (var i = 0; i < failures.Length; i++)
        {
            _scraper.Setup(s => s.GetContentAsync($"https://fail{i}.example", It.IsAny<CancellationToken>()))
                .ThrowsAsync(failures[i]);
        }
        SetupPage("https://ok.example", "Page OK");

        var parsed = Parse(await _tool.SearchOnlineAsync("gold"));

        Assert.That(parsed.Select(r => r.Content),
            Is.EqualTo(failures.Select((_, i) => $"Snippet {i}").Append("Page OK").ToList()));
    }

    [Test]
    public async Task SearchOnline_CallerCancelsWhileScraping_Throws()
    {
        using var cts = new CancellationTokenSource();
        SetupSearch(returnsPageContent: false, Result("https://a.example", "Snippet A"));
        _scraper.Setup(s => s.GetContentAsync("https://a.example", It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken token) =>
            {
                await cts.CancelAsync();
                token.ThrowIfCancellationRequested();
                return new WebScraperResult();
            });

        await Assert.CatchAsync<OperationCanceledException>(() => _tool.SearchOnlineAsync("gold", cancellationToken: cts.Token));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public async Task SearchOnline_EmptyQuery_ReturnsReasonWithoutCallingProvider(string? query)
    {
        var result = await _tool.SearchOnlineAsync(query!);

        Assert.That(result, Is.EqualTo("Web search failed: the query is empty."));
        _search.VerifyNoOtherCalls();
    }

    [Test]
    public async Task SearchOnline_SearchFails_ReturnsReasonToTheModel()
    {
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The web search API key is not configured on the server (WebSearch:ApiKey)."));

        var result = await _tool.SearchOnlineAsync("gold");

        Assert.That(result, Is.EqualTo("Web search failed: The web search API key is not configured on the server (WebSearch:ApiKey)."));
    }

    [TestCase(0, 1)]
    [TestCase(3, 3)]
    [TestCase(50, 10)]
    public async Task SearchOnline_ClampsTopBeforeCallingProvider(int requested, int expected)
    {
        SetupSearch(returnsPageContent: true);

        await _tool.SearchOnlineAsync("gold", requested);

        _search.Verify(s => s.SearchAsync("gold", expected, It.IsAny<CancellationToken>()), Times.Once);
    }

    private void SetupSearch(bool returnsPageContent, params WebSearchResult[] results)
    {
        _search.SetupGet(s => s.ReturnsPageContent).Returns(returnsPageContent);
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(results);
    }

    private void SetupPage(string url, string html) =>
        _scraper.Setup(s => s.GetContentAsync(url, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebScraperResult { Success = true, Content = new BinaryData(html), ContentType = "text/html" });

    private static WebSearchResult Result(string url, string content) =>
        new() { Title = url, Url = url, Content = content };

    private static List<WebSearchResult> Parse(string json) =>
        JsonSerializer.Deserialize<List<WebSearchResult>>(json)!;
}

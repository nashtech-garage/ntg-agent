using Moq;
using NTG.Agent.AITools.SearchOnlineTool.Dtos;
using NTG.Agent.AITools.SearchOnlineTool.Services;
using NTG.Agent.MCP.Server.McpTools;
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
        _tool = new SearchOnlineTool(_search.Object, _scraper.Object);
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

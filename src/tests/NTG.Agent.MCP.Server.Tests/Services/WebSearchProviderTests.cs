using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NTG.Agent.AITools.SearchOnlineTool.Extensions;
using NTG.Agent.AITools.SearchOnlineTool.Services;
using Polly.CircuitBreaker;
using Polly.Timeout;
using System.Net;
using System.Text;
using System.Text.Json;

namespace NTG.Agent.MCP.Server.Tests.Services;

public sealed class WebSearchProviderTests
{
    private const string TestApiKey = "test-api-key";

    // Trimmed Tavily /search response.
    private const string TavilyResponse = """
        {
          "query": "gold price today",
          "results": [
            { "url": "https://gold.example/today", "title": "Gold price today", "content": "Gold is up 0.6% at $3,671 per ounce.", "score": 0.83 },
            { "url": "", "title": "No URL", "content": "Dropped." },
            { "url": "https://news.example/gold", "title": "Gold news", "content": "Prices rose this week.", "score": 0.80 }
          ]
        }
        """;

    // Trimmed SerpApi Google search response.
    private const string SerpApiResponse = """
        {
          "search_metadata": { "status": "Success" },
          "organic_results": [
            { "position": 1, "title": "Gold price today", "link": "https://gold.example/today", "snippet": "Live gold price." },
            { "position": 2, "title": "Gold news", "link": "https://news.example/gold", "snippet": "Prices rose." },
            { "position": 3, "title": "Gold history", "link": "https://history.example/gold", "snippet": "Since 1900." }
          ]
        }
        """;

    // Trimmed Google Custom Search JSON API response.
    private const string GoogleResponse = """
        {
          "kind": "customsearch#search",
          "items": [
            { "title": "Gold price today", "link": "https://gold.example/today", "snippet": "Live gold price." },
            { "title": "Gold news", "link": "https://news.example/gold", "snippet": "Prices rose." }
          ]
        }
        """;

    [Test]
    public async Task Tavily_Search_SendsQueryWithBearerKeyAndMapsResults()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, TavilyResponse);
        var service = new TavilyTextSearchService(new HttpClient(handler), TestApiKey);

        var results = await service.SearchAsync("gold price today", 3);

        Assert.That(handler.Request!.Method, Is.EqualTo(HttpMethod.Post));
        Assert.That(handler.Request.RequestUri, Is.EqualTo(new Uri("https://api.tavily.com/search")));
        Assert.That(handler.Request.Headers.Authorization?.ToString(), Is.EqualTo($"Bearer {TestApiKey}"));
        using var body = JsonDocument.Parse(handler.RequestBody!);
        Assert.That(body.RootElement.GetProperty("query").GetString(), Is.EqualTo("gold price today"));
        Assert.That(body.RootElement.GetProperty("max_results").GetInt32(), Is.EqualTo(3));

        // The result without a URL is dropped.
        Assert.That(results.Select(r => r.Url), Is.EqualTo(new List<string> { "https://gold.example/today", "https://news.example/gold" }));
        Assert.That(results[0].Title, Is.EqualTo("Gold price today"));
        Assert.That(results[0].Content, Is.EqualTo("Gold is up 0.6% at $3,671 per ounce."));
        Assert.That(service.ReturnsPageContent, Is.True);
    }

    [Test]
    public async Task SerpApi_Search_SendsEscapedQueryAndKeepsAtMostTopResults()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, SerpApiResponse);
        var service = new SerpApiTextSearchService(new HttpClient(handler), TestApiKey);

        var results = await service.SearchAsync("giá vàng", 2);

        var query = handler.Request!.RequestUri!.Query;
        Assert.That(handler.Request.RequestUri.GetLeftPart(UriPartial.Path), Is.EqualTo("https://serpapi.com/search.json"));
        Assert.That(query, Does.Contain("engine=google"));
        Assert.That(query, Does.Contain($"q={Uri.EscapeDataString("giá vàng")}"));
        Assert.That(query, Does.Contain("num=2"));
        Assert.That(query, Does.Contain($"api_key={TestApiKey}"));

        Assert.That(results.Select(r => r.Url), Is.EqualTo(new List<string> { "https://gold.example/today", "https://news.example/gold" }));
        Assert.That(results[0].Content, Is.EqualTo("Live gold price."));
        Assert.That(service.ReturnsPageContent, Is.False);
    }

    [Test]
    public async Task Google_Search_SendsKeyAndEngineIdAndMapsItems()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, GoogleResponse);
        var service = new GoogleTextSearchService(new HttpClient(handler), TestApiKey, "engine-id");

        var results = await service.SearchAsync("giá vàng", 20);

        var query = handler.Request!.RequestUri!.Query;
        Assert.That(handler.Request.RequestUri.GetLeftPart(UriPartial.Path), Is.EqualTo("https://www.googleapis.com/customsearch/v1"));
        Assert.That(query, Does.Contain($"key={TestApiKey}"));
        Assert.That(query, Does.Contain("cx=engine-id"));
        Assert.That(query, Does.Contain($"q={Uri.EscapeDataString("giá vàng")}"));
        // Google caps num at 10.
        Assert.That(query, Does.Contain("num=10"));

        Assert.That(results.Select(r => r.Url), Is.EqualTo(new List<string> { "https://gold.example/today", "https://news.example/gold" }));
        Assert.That(results[0].Content, Is.EqualTo("Live gold price."));
        Assert.That(service.ReturnsPageContent, Is.False);
    }

    [TestCase(null, "engine-id")]
    [TestCase(TestApiKey, null)]
    public async Task Google_WithoutKeyOrEngineId_ThrowsWithoutCallingProvider(string? apiKey, string? searchEngineId)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, GoogleResponse);
        var service = new GoogleTextSearchService(new HttpClient(handler), apiKey, searchEngineId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchAsync("gold", 3));

        Assert.That(ex!.Message, Does.Contain("Google:ApiKey"));
        Assert.That(handler.Request, Is.Null);
    }

    [Test]
    public async Task SerpApi_NoOrganicResults_ReturnsEmpty()
    {
        // SerpApi answers a query without hits with 200 and an "error" message.
        var handler = new RecordingHandler(HttpStatusCode.OK, """{ "error": "Google hasn't returned any results for this query." }""");
        var service = new SerpApiTextSearchService(new HttpClient(handler), TestApiKey);

        var results = await service.SearchAsync("zzqqxx", 3);

        Assert.That(results, Is.Empty);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    public async Task Search_WithoutApiKey_ThrowsWithoutCallingProvider(string? apiKey)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, TavilyResponse);
        ITextSearchService[] services =
        [
            new TavilyTextSearchService(new HttpClient(handler), apiKey),
            new SerpApiTextSearchService(new HttpClient(handler), apiKey)
        ];

        foreach (var service in services)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchAsync("gold", 3));
            Assert.That(ex!.Message, Does.Contain("WebSearch:ApiKey"));
        }
        Assert.That(handler.Request, Is.Null);
    }

    [Test]
    public async Task Search_RejectedKey_ThrowsWithStatusAndHint()
    {
        var handler = new RecordingHandler(HttpStatusCode.Unauthorized, """{ "detail": { "error": "Unauthorized" } }""");
        var service = new TavilyTextSearchService(new HttpClient(handler), TestApiKey);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchAsync("gold", 3));

        Assert.That(ex!.Message, Does.Contain("Tavily returned HTTP 401"));
        Assert.That(ex.Message, Does.Contain("Check the configured API key"));
    }

    [Test]
    public async Task Search_MalformedResponse_ThrowsInvalidOperation()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "<html>not json</html>");
        var service = new SerpApiTextSearchService(new HttpClient(handler), TestApiKey);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchAsync("gold", 3));

        Assert.That(ex!.Message, Does.Contain("SerpApi returned an invalid response"));
    }

    // Well-formed JSON in an unexpected shape means no usable results rather than an exception.
    [TestCase("""{ "results": null, "organic_results": {}, "items": "none" }""")]
    [TestCase("""[ { "url": "https://a.example" } ]""")]
    [TestCase("""{ "results": [ 1, null, "x" ], "organic_results": [ [] ], "items": [ true ] }""")]
    public async Task Search_UnexpectedJsonShape_ReturnsEmpty(string body)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, body);
        var client = new HttpClient(handler);
        ITextSearchService[] services =
        [
            new TavilyTextSearchService(client, TestApiKey),
            new SerpApiTextSearchService(client, TestApiKey),
            new GoogleTextSearchService(client, TestApiKey, "engine-id")
        ];

        foreach (var service in services)
        {
            Assert.That(await service.SearchAsync("gold", 3), Is.Empty, service.GetType().Name);
        }
    }

    // The host's standard resilience handler throws Polly exceptions for timeouts and open circuits.
    [Test]
    public async Task Search_ResilienceHandlerRejects_ThrowsInvalidOperation()
    {
        foreach (Exception rejection in new Exception[] { new TimeoutRejectedException(), new BrokenCircuitException() })
        {
            var service = new TavilyTextSearchService(new HttpClient(new ThrowingHandler(rejection)), TestApiKey);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchAsync("gold", 3));

            Assert.That(ex!.Message, Does.StartWith("Failed to reach Tavily"));
            Assert.That(ex.InnerException, Is.SameAs(rejection));
        }
    }

    [TestCase(null, typeof(TavilyTextSearchService))]
    [TestCase("", typeof(TavilyTextSearchService))]
    [TestCase("Tavily", typeof(TavilyTextSearchService))]
    [TestCase("serpapi", typeof(SerpApiTextSearchService))]
    [TestCase(" SerpApi ", typeof(SerpApiTextSearchService))]
    [TestCase("Google", typeof(GoogleTextSearchService))]
    public void AddAiTool_ResolvesConfiguredProvider(string? provider, Type expected)
    {
        using var serviceProvider = BuildServices(provider, TestApiKey, googleApiKey: "google-key");

        Assert.That(serviceProvider.GetRequiredService<ITextSearchService>(), Is.TypeOf(expected));
    }

    // Setups from before WebSearch:* existed only configure Google and must keep searching with it.
    [TestCase(null, "google-key", typeof(GoogleTextSearchService))]
    [TestCase(TestApiKey, "google-key", typeof(TavilyTextSearchService))]
    [TestCase(null, null, typeof(TavilyTextSearchService))]
    // "placeholder" was the old installer default, not a real key.
    [TestCase(null, "placeholder", typeof(TavilyTextSearchService))]
    public void AddAiTool_ProviderUnset_FallsBackToGoogleOnlyWhenItIsTheOnlyKey(string? apiKey, string? googleApiKey, Type expected)
    {
        using var serviceProvider = BuildServices(provider: null, apiKey, googleApiKey);

        Assert.That(serviceProvider.GetRequiredService<ITextSearchService>(), Is.TypeOf(expected));
    }

    [TestCase(TestApiKey, "google-key", TestApiKey)]
    [TestCase(null, "google-key", "google-key")]
    public async Task AddAiTool_GoogleProvider_PrefersSharedApiKey(string? apiKey, string? googleApiKey, string expectedKey)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, GoogleResponse);
        using var serviceProvider = BuildServices("Google", apiKey, googleApiKey, handler);

        await serviceProvider.GetRequiredService<ITextSearchService>().SearchAsync("gold", 3);

        Assert.That(handler.Request!.RequestUri!.Query, Does.Contain($"key={expectedKey}&"));
    }

    [Test]
    public void AddAiTool_UnknownProvider_Throws()
    {
        using var serviceProvider = BuildServices("Bing", TestApiKey, googleApiKey: null);

        var ex = Assert.Throws<InvalidOperationException>(() => serviceProvider.GetRequiredService<ITextSearchService>());

        Assert.That(ex!.Message, Does.Contain("Unsupported WebSearch:Provider 'Bing'"));
    }

    private static ServiceProvider BuildServices(
        string? provider, string? apiKey, string? googleApiKey, HttpMessageHandler? handler = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WebSearch:Provider"] = provider,
                ["WebSearch:ApiKey"] = apiKey,
                ["Google:ApiKey"] = googleApiKey,
                ["Google:SearchEngineId"] = "engine-id"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddMcpServer().AddAiTool();
        if (handler is not null)
        {
            services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => handler));
        }
        return services.BuildServiceProvider();
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }

    // Returns a fixed response and records the request, so tests never hit the network.
    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}

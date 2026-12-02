using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NTG.Agent.AITools.SearchOnlineTool.Services;

namespace NTG.Agent.AITools.SearchOnlineTool.Extensions;
public static class AiToolRegistrationExtensions
{
    public static IMcpServerBuilder AddAiTool(this IMcpServerBuilder mcpServerBuilder)
    {
        mcpServerBuilder
            .WithToolsFromAssembly(typeof(AiToolRegistrationExtensions).Assembly);

        var services = mcpServerBuilder.Services;
        services.AddHttpClient();
        services.AddSingleton<IWebScraper, WebScraper>();

        services.AddSingleton<ITextSearchService>(serviceProvider =>
        {
            var configuration = serviceProvider.GetRequiredService<IConfiguration>();
            var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient();
            var apiKey = configuration["WebSearch:ApiKey"];
            var googleApiKey = configuration["Google:ApiKey"];

            // WebSearch:Provider picks the provider. When it is unset, a setup that only has the
            // older Google settings keeps using Google; anything else defaults to Tavily.
            var provider = configuration["WebSearch:Provider"]?.Trim();
            if (string.IsNullOrEmpty(provider))
            {
                provider = string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(googleApiKey) ? "google" : "tavily";
            }

            return provider.ToLowerInvariant() switch
            {
                "tavily" => new TavilyTextSearchService(httpClient, apiKey),
                "serpapi" => new SerpApiTextSearchService(httpClient, apiKey),
                "google" => new GoogleTextSearchService(httpClient, googleApiKey, configuration["Google:SearchEngineId"]),
                _ => throw new InvalidOperationException(
                    $"Unsupported WebSearch:Provider '{provider}'. Supported providers: Tavily, SerpApi, Google.")
            };
        });

        return mcpServerBuilder;
    }
}

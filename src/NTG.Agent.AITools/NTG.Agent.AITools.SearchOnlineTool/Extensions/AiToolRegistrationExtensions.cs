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
            var googleApiKey = ConfiguredValue(configuration["Google:ApiKey"]);
            var googleSearchEngineId = ConfiguredValue(configuration["Google:SearchEngineId"]);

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
                // The shared key wins; Google:ApiKey keeps older setups working.
                "google" => new GoogleTextSearchService(
                    httpClient, string.IsNullOrWhiteSpace(apiKey) ? googleApiKey : apiKey, googleSearchEngineId),
                _ => throw new InvalidOperationException(
                    $"Unsupported WebSearch:Provider '{provider}'. Supported providers: Tavily, SerpApi, Google.")
            };
        });

        return mcpServerBuilder;
    }

    // Older .env files set the Google values to "placeholder"; treat that as not configured.
    private static string? ConfiguredValue(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().Equals("placeholder", StringComparison.OrdinalIgnoreCase)
            ? null
            : value;
}

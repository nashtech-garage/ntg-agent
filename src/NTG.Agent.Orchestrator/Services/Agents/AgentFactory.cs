using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using NTG.Agent.AITools.SimpleTools;
using NTG.Agent.Common.Dtos.Agents;
using NTG.Agent.Common.Dtos.Constants;
using NTG.Agent.Orchestrator.Data;
using NTG.Agent.Orchestrator.Exceptions;
using NTG.Agent.Orchestrator.Plugins;
using NTG.Agent.Orchestrator.Services.Skills;
using NTG.Agent.Common.Knowledge;
using OpenAI;
using OpenAI.Responses;
using System.ClientModel;
using OpenAI.Chat;

namespace NTG.Agent.Orchestrator.Services.Agents;

public class AgentFactory : IAgentFactory
{
    private readonly IConfiguration _configuration;
    private readonly AgentDbContext _agentDbContext;
    private readonly IKnowledgeService _knowledgeService;
    private readonly AgentAccessService _agentAccessService;
    private readonly RenderableToolCapture _renderableToolCapture;
    public string ToolContext { get; set; } = string.Empty;

    private Guid DefaultAgentId = new Guid("31CF1546-E9C9-4D95-A8E5-3C7C7570FEC5");

    // Tools that are not baked in here but join the same request later: AgentService attaches
    // the knowledge and skill tools per request, and the AG-UI client declares the A2UI tools.
    // Sub-agent tool names must not take these, or the model receives duplicate tool names.
    private static readonly string[] RuntimeToolNames =
    [
        KnowledgePlugin.ToolName,
        SkillPrompt.LoadToolName,
        SkillPrompt.RenderToolName,
        A2uiPrompt.RenderToolName,
        A2uiPrompt.EventToolName,
    ];

    public AgentFactory(IConfiguration configuration, AgentDbContext agentDbContext, IKnowledgeService knowledgeService, AgentAccessService agentAccessService, RenderableToolCapture renderableToolCapture)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _agentDbContext = agentDbContext ?? throw new ArgumentNullException(nameof(agentDbContext));
        _knowledgeService = knowledgeService ?? throw new ArgumentNullException(nameof(knowledgeService));
        _agentAccessService = agentAccessService ?? throw new ArgumentNullException(nameof(agentAccessService));
        _renderableToolCapture = renderableToolCapture ?? throw new ArgumentNullException(nameof(renderableToolCapture));
    }

    public async Task<AIAgent> CreateAgent(Guid agentId)
    {
        var agentConfig = await _agentDbContext.Agents
            .FirstOrDefaultAsync(a => a.Id == agentId && a.IsPublished && a.AgentKind == AgentKind.Agent)
            ?? throw new ArgumentException($"Agent with ID '{agentId}' not found.");

        return await CreateAgentFromConfigAsync(agentConfig);
    }

    /// <summary>
    /// Creates a published <b>Outer</b> agent the caller is allowed to use (owner, admin,
    /// granted via a role in <c>AgentRoles</c>, or granted to anonymous users via the
    /// anonymous role). Exists for the user-facing chat path,
    /// where <paramref name="agentId"/> is user-supplied: sub-agents are tool-only and
    /// must never be directly chattable, so — like the <see cref="CreateAgent(Guid)"/>
    /// overload — this filters to <see cref="AgentKind.Agent"/> and throws
    /// <see cref="AgentAccessDeniedException"/> when the agent is missing, unpublished,
    /// inner, or not accessible to the caller.
    /// </summary>
    public async Task<AIAgent> CreateAgent(Guid agentId, Guid? userId, bool isAdmin)
    {
        var agentConfig = userId.HasValue
            ? await _agentDbContext.Agents.FirstOrDefaultAsync(a =>
                a.Id == agentId
                && a.IsPublished
                && a.AgentKind == AgentKind.Agent // sub-agents are tool-only, never directly chattable
                && (a.OwnerUserId == userId || isAdmin
                    || _agentDbContext.AgentRoles.Any(ar =>
                        ar.AgentId == a.Id
                        && _agentDbContext.UserRoles.Any(ur => ur.UserId == userId && ur.RoleId == ar.RoleId))))
            : await _agentDbContext.Agents.FirstOrDefaultAsync(a =>
                a.Id == agentId
                && a.IsPublished
                && a.AgentKind == AgentKind.Agent
                && _agentDbContext.AgentRoles.Any(ar =>
                    ar.AgentId == a.Id
                    && ar.RoleId == Guid.Parse(Constants.AnonymousRoleId)));

        if (agentConfig is null)
        {
            throw new AgentAccessDeniedException(agentId);
        }

        return await CreateAgentFromConfigAsync(agentConfig, userId, isAdmin);
    }

    // This agent is used for simple tasks, like summarization, naming the conversation, etc.
    // No tools are enabled for this agent
    // For simplicity, we use the sample LLM model with the default agent. You can use smaller model for cost saving.
    public async Task<AIAgent> CreateBasicAgent(string instructions)
    {
        var agentConfig = await _agentDbContext.Agents.FirstOrDefaultAsync(a => a.Id == DefaultAgentId) ?? throw new ArgumentException($"Agent with ID '{DefaultAgentId}' not found.");
        var provider = agentConfig.ProviderId.HasValue
            ? await _agentDbContext.Providers.FindAsync(agentConfig.ProviderId.Value)
            : null;
        if (provider == null)
            throw new InvalidOperationException($"Agent '{agentConfig.Name}' has no provider configured.");
        string modelId = agentConfig.ModelOverride ?? throw new InvalidOperationException($"No model configured for agent '{agentConfig.Name}'.");
        return provider.ProviderType switch
        {
            ProviderType.OpenAI => CreateBasicOpenAIAgent(provider, modelId, instructions),
            ProviderType.GoogleGemini => CreateBasicOpenAIAgent(provider, modelId, instructions),
            ProviderType.OpenAICompatible => CreateBasicOpenAIAgent(provider, modelId, instructions),
            ProviderType.AzureOpenAI => CreateBasicAzureOpenAIAgent(provider, modelId, instructions),
            ProviderType.Anthropic => CreateBasicAnthropicAgent(provider, modelId, instructions),
            _ => throw new NotSupportedException($"Provider type '{provider.ProviderType}' is not supported."),
        };
    }

    private static ChatClientAgent CreateBasicOpenAIAgent(Models.Agents.Provider provider, string modelId, string instructions)
    {
        // Endpoint is optional for standard OpenAI; GitHub Models and Google Gemini require a custom endpoint.
        var clientOptions = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(provider.Endpoint))
        {
            clientOptions.Endpoint = new Uri(provider.Endpoint);
        }

        var openAiClient = new OpenAIClient(new ApiKeyCredential(provider.ApiKey ?? "placeholder"), clientOptions);
        var agent = openAiClient.GetChatClient(modelId).AsAIAgent(instructions: instructions);
        return agent;
    }

    private static ChatClientAgent CreateBasicAnthropicAgent(Models.Agents.Provider provider, string modelId, string instructions)
    {
        // Uses the official Anthropic SDK (Anthropic NuGet package) which includes Microsoft.Extensions.AI
        // integration via the AsIChatClient() extension method defined in the Microsoft.Extensions.AI namespace.
        // The SDK client is intentionally not disposed: its lifetime is owned by the returned agent,
        // which keeps using it for the agent's whole lifetime.
#pragma warning disable CA2000 // Dispose objects before losing scope — owned by the returned agent
        var chatClient = new AnthropicClient(new ClientOptions { ApiKey = provider.ApiKey })
            .AsIChatClient(defaultModelId: modelId);
#pragma warning restore CA2000

        var agent = new ChatClientAgent(chatClient, instructions: instructions);
        return agent;
    }

    private static ChatClientAgent CreateBasicAzureOpenAIAgent(Models.Agents.Provider provider, string modelId, string instructions)
    {
        if (string.IsNullOrWhiteSpace(provider.Endpoint))
            throw new InvalidOperationException($"Provider '{provider.Name}' has no endpoint configured for Azure OpenAI.");

        var agent = new OpenAIClient(
             new ApiKeyCredential(provider.ApiKey ?? "placeholder"),
             new OpenAIClientOptions { Endpoint = AzureOpenAIEndpoint.ToV1(provider.Endpoint) })
               .GetChatClient(modelId)
               .AsAIAgent(instructions: instructions);
        return agent;
    }

    /// <summary>
    /// Builds an <see cref="IChatClient"/> configured exactly like the chat path's Thinking mode:
    /// same provider API surface and same thinking/reasoning parameters, so a request sent through
    /// it has the same payload shape the chat client will use (see <c>ThinkingSupportProbe</c>).
    /// <paramref name="temperature"/> and <paramref name="maxOutputTokens"/> come from the agent
    /// config on the chat path; pass nulls to get the same defaults an unconfigured agent gets.
    /// </summary>
    internal static IChatClient CreateThinkingChatClient(Models.Agents.Provider provider, string modelId, double? temperature, int? maxOutputTokens)
    {
        return provider.ProviderType switch
        {
            ProviderType.OpenAI or ProviderType.GoogleGemini or ProviderType.OpenAICompatible => CreateOpenAIResponsesThinkingChatClient(provider, modelId, temperature, maxOutputTokens),
            ProviderType.AzureOpenAI => CreateAzureOpenAIThinkingChatClient(provider, modelId, temperature, maxOutputTokens),
            ProviderType.Anthropic => CreateAnthropicThinkingChatClient(provider, modelId, temperature, maxOutputTokens),
            _ => throw new NotSupportedException($"Provider type '{provider.ProviderType}' is not supported."),
        };
    }

    private static IChatClient CreateOpenAIResponsesThinkingChatClient(Models.Agents.Provider provider, string modelId, double? temperature, int? maxOutputTokens)
    {
        // o-series reasoning models (o3, o4-mini, etc.) require the Responses API (/v1/responses).
        // o.Reasoning surfaces chain-of-thought tokens as TextReasoningContent in the stream.
        // See: https://github.com/microsoft/agent-framework/blob/main/dotnet/samples/02-agents/AgentWithOpenAI/Agent_OpenAI_Step02_Reasoning/Program.cs
        // OpenAI-compatible providers (DeepSeek, etc.) also expose /v1/responses, so honor a
        // custom endpoint here exactly like the Chat Completions path does.
        var clientOptions = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(provider.Endpoint))
        {
            clientOptions.Endpoint = new Uri(provider.Endpoint);
        }
#pragma warning disable OPENAI001
        return new OpenAIClient(new ApiKeyCredential(provider.ApiKey ?? "placeholder"), clientOptions)
            .GetResponsesClient()
            .AsIChatClient(modelId)
            .AsBuilder()
            .UseFunctionInvocation()
            .UseOpenTelemetry(sourceName: "NTG.Agent.Orchestrator", configure: (cfg) => cfg.EnableSensitiveData = true)
            .ConfigureOptions(o =>
            {
                o.Temperature = temperature.HasValue ? (float?)temperature.Value : null;
                o.MaxOutputTokens = maxOutputTokens;
                o.Reasoning = new()
                {
                    Effort = ReasoningEffort.Medium,
                    Output = ReasoningOutput.Full,
                };
                // The Responses API stores responses server-side by default; the stored response id then
                // surfaces as ChatResponse.ConversationId, which FunctionInvokingChatClient treats as
                // "the service owns the history" — dropping accumulated messages and sending bare tool
                // results via previous_response_id. Endpoints that do not reliably retain those responses
                // fail continuations with HTTP 400 previous_response_not_found. store=false keeps history
                // client-side; reasoning config above still applies. (Fix merged from main's
                // OpenAICompatibleClientFactory.ConfigureResponsesOptions.)
                o.RawRepresentationFactory = _ => new CreateResponseOptions
                {
                    StoredOutputEnabled = false,
                };
            })
            .Build();
#pragma warning restore OPENAI001
    }

    private static IChatClient CreateAzureOpenAIThinkingChatClient(Models.Agents.Provider provider, string modelId, double? temperature, int? maxOutputTokens)
    {
        if (string.IsNullOrWhiteSpace(provider.Endpoint))
            throw new InvalidOperationException($"Provider '{provider.Name}' has no endpoint configured for Azure OpenAI.");

        // See: https://github.com/rwjdk/MicrosoftAgentFrameworkSamples/blob/main/src/OpenAIResponsesApi.ReasoningSummary/Program.cs
        var azureClient = new OpenAIClient(
            new ApiKeyCredential(provider.ApiKey ?? "placeholder"),
            new OpenAIClientOptions { Endpoint = AzureOpenAIEndpoint.ToV1(provider.Endpoint) });
#pragma warning disable OPENAI001
        return azureClient
            .GetResponsesClient()
            .AsIChatClient(modelId)
            .AsBuilder()
            .UseFunctionInvocation()
            .UseOpenTelemetry(sourceName: "NTG.Agent.Orchestrator", configure: (cfg) => cfg.EnableSensitiveData = true)
            .ConfigureOptions(o =>
            {
                o.Temperature = temperature.HasValue ? (float?)temperature.Value : null;
                o.MaxOutputTokens = maxOutputTokens;
                o.RawRepresentationFactory = _ => new CreateResponseOptions
                {
                    // See CreateOpenAIResponsesThinkingChatClient: stateful responses break tool-call
                    // continuations on endpoints that don't retain them.
                    StoredOutputEnabled = false,
                    ReasoningOptions = new ResponseReasoningOptions
                    {
                        ReasoningEffortLevel = ResponseReasoningEffortLevel.High,
                        ReasoningSummaryVerbosity = ResponseReasoningSummaryVerbosity.Detailed,
                    }
                };
            })
            .Build();
#pragma warning restore OPENAI001
    }

    private static IChatClient CreateAnthropicThinkingChatClient(Models.Agents.Provider provider, string modelId, double? temperature, int? maxOutputTokens)
    {
        // Extended thinking surfaces chain-of-thought as ThinkingContent items in the streaming response.
        // Requires a compatible Claude model (e.g. claude-3-7-sonnet or later).
        // The Anthropic MEA adapter reads RawRepresentationFactory to build the raw MessageCreateParams,
        // which is the only supported way to pass the Thinking configuration.
        // budgetTokens controls max reasoning tokens (must be ≥1024 and less than MaxTokens).
        // See: https://github.com/microsoft/agent-framework/blob/main/dotnet/samples/02-agents/AgentWithAnthropic/Agent_Anthropic_Step02_Reasoning/Program.cs
        const int maxTokens = 4096;
        const int thinkingTokens = 2048;
        // The SDK client is intentionally not disposed: its lifetime is owned by the returned
        // agent/chat client pipeline, which keeps using it for its whole lifetime.
#pragma warning disable CA2000 // Dispose objects before losing scope — owned by the returned agent
        return new AnthropicClient(new ClientOptions { ApiKey = provider.ApiKey })
            .AsIChatClient(defaultModelId: modelId)
#pragma warning restore CA2000
            .AsBuilder()
            .UseFunctionInvocation()
            .UseOpenTelemetry(sourceName: "NTG.Agent.Orchestrator", configure: (cfg) => cfg.EnableSensitiveData = true)
            .ConfigureOptions(o =>
            {
                o.Temperature = temperature.HasValue ? (float?)temperature.Value : null;
                o.MaxOutputTokens = maxOutputTokens;
                o.RawRepresentationFactory = _ => new MessageCreateParams
                {
                    Model = modelId,
                    MaxTokens = o.MaxOutputTokens ?? maxTokens,
                    Messages = [],
                    Thinking = new ThinkingConfigParam(new ThinkingConfigEnabled(budgetTokens: thinkingTokens))
                };
            })
            .Build();
    }

    private async Task<AIAgent> CreateOpenAIAgentAsync(Models.Agents.Provider provider, string modelId, Models.Agents.Agent agent, Guid? userId = null, bool isAdmin = false)
    {
        IChatClient chatClient;

        if (agent.Mode == AgentMode.Thinking)
        {
            chatClient = CreateThinkingChatClient(provider, modelId, agent.Temperature, agent.MaxOutputTokens);
        }
        else
        {
            // Standard models use Chat Completions API.
            var clientOptions = new OpenAIClientOptions();
            if (!string.IsNullOrWhiteSpace(provider.Endpoint))
            {
                clientOptions.Endpoint = new Uri(provider.Endpoint);
            }
            chatClient = new OpenAIClient(new ApiKeyCredential(provider.ApiKey ?? "placeholder"), clientOptions)
                .GetChatClient(modelId)
                .AsIChatClient()
                .AsBuilder()
                .UseFunctionInvocation()
                .UseOpenTelemetry(sourceName: "NTG.Agent.Orchestrator", configure: (cfg) => cfg.EnableSensitiveData = true)
                .ConfigureOptions(o =>
                {
                    o.Temperature = agent.Temperature.HasValue ? (float?)agent.Temperature.Value : null;
                    o.MaxOutputTokens = agent.MaxOutputTokens;
                })
                .Build();
        }

        var tools = await GetAgentToolsByAgentId(agent, userId, isAdmin);
        return Create(chatClient, instructions: agent.Instructions, name: agent.Name, description: GetAgentDescription(agent), tools: tools);
    }

    private async Task<AIAgent> CreateAnthropicAgentAsync(Models.Agents.Provider provider, string modelId, Models.Agents.Agent agent, Guid? userId = null, bool isAdmin = false)
    {
        IChatClient chatClient;

        if (agent.Mode == AgentMode.Thinking)
        {
            chatClient = CreateThinkingChatClient(provider, modelId, agent.Temperature, agent.MaxOutputTokens);
        }
        else
        {
            // Intentionally not disposed — see the Thinking branch above.
#pragma warning disable CA2000 // Dispose objects before losing scope — owned by the returned agent
            chatClient = new AnthropicClient(new ClientOptions { ApiKey = provider.ApiKey })
                .AsIChatClient(defaultModelId: modelId)
#pragma warning restore CA2000
                .AsBuilder()
                .UseFunctionInvocation()
                .UseOpenTelemetry(sourceName: "NTG.Agent.Orchestrator", configure: (cfg) => cfg.EnableSensitiveData = true)
                .ConfigureOptions(o =>
                {
                    o.Temperature = agent.Temperature.HasValue ? (float?)agent.Temperature.Value : null;
                    o.MaxOutputTokens = agent.MaxOutputTokens;
                })
                .Build();
        }

        var tools = await GetAgentToolsByAgentId(agent, userId, isAdmin);

        return Create(chatClient, instructions: agent.Instructions, name: agent.Name, description: GetAgentDescription(agent), tools: tools);
    }

    private async Task<AIAgent> CreateAzureOpenAIAgentAsync(Models.Agents.Provider provider, string modelId, Models.Agents.Agent agent, Guid? userId = null, bool isAdmin = false)
    {
        if (string.IsNullOrWhiteSpace(provider.Endpoint))
            throw new InvalidOperationException($"Provider '{provider.Name}' has no endpoint configured for Azure OpenAI.");

        // AzureOpenAIClient appends legacy routes (/openai/deployments/... with a pinned preview
        // api-version) onto the endpoint, which 404s against the modern /openai/v1 surface that
        // Foundry-issued "Target URI" endpoints point at. The plain OpenAIClient against the
        // normalized v1 base serves both chat completions and responses for these endpoints;
        // the deployment name is resolved via the request's model field.
        var azureClient = new OpenAIClient(
            new ApiKeyCredential(provider.ApiKey ?? "placeholder"),
            new OpenAIClientOptions { Endpoint = AzureOpenAIEndpoint.ToV1(provider.Endpoint) });

        IChatClient chatClient;

        if (agent.Mode == AgentMode.Thinking)
        {
            chatClient = CreateThinkingChatClient(provider, modelId, agent.Temperature, agent.MaxOutputTokens);
        }
        else
        {
            chatClient = azureClient
                .GetChatClient(modelId)
                .AsIChatClient()
                .AsBuilder()
                .UseFunctionInvocation()
                .UseOpenTelemetry(sourceName: "NTG.Agent.Orchestrator", configure: (cfg) => cfg.EnableSensitiveData = true)
                .ConfigureOptions(o =>
                {
                    o.Temperature = agent.Temperature.HasValue ? (float?)agent.Temperature.Value : null;
                    o.MaxOutputTokens = agent.MaxOutputTokens;
                })
                .Build();
        }

        var tools = await GetAgentToolsByAgentId(agent, userId, isAdmin);
        return Create(chatClient, instructions: agent.Instructions, name: agent.Name, description: GetAgentDescription(agent), tools: tools);
    }

    private async Task<List<AITool>> GetAgentToolsByAgentId(Models.Agents.Agent agent, Guid? userId = null, bool isAdmin = false)
    {
        var tools = new List<AITool>();
        if (agent != null)
        {
            var allTools = await GetAvailableTools(agent);

            await _agentDbContext.Entry(agent)
                .Collection(a => a.AgentTools)
                .LoadAsync();

            var enabledToolNames = agent.AgentTools
                .Where(t => t.IsEnabled)
                .Select(t => t.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            tools = allTools
                .Where(t => enabledToolNames.Contains(t.Name))
                .ToList();

            if (agent.AgentKind == AgentKind.Agent)
            {
                var subAgentTools = await GetSubAgentToolsAsync(
                    agent, tools.Select(t => t.Name).Concat(RuntimeToolNames), userId, isAdmin);
                tools.AddRange(subAgentTools);
            }
        }

        return tools;
    }

    public async Task<List<AITool>> GetAvailableTools(Models.Agents.Agent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);

        // 1. Define built-in tools (static plugins)
        var allTools = new List<AITool>
        {
            AIFunctionFactory.Create(DateTimeTools.GetCurrentDateTime)
        };

        // 2. Add MCP tools (from remote MCP server). Renderable tools (e.g. get_weather) are wrapped so
        //    their result is captured for the browser to render — works whether this agent is the outer
        //    agent or an sub-agent the outer one delegates to.
        if (!string.IsNullOrEmpty(agent.McpServer?.Trim()))
        {
            var mcpTools = await GetMcpToolsAsync(agent.McpServer);
            foreach (var tool in mcpTools)
            {
                if (tool is AIFunction fn && RenderableToolCapture.IsRenderable(fn.Name))
                {
                    allTools.Add(new CapturingAIFunction(fn, _renderableToolCapture));
                }
                else
                {
                    allTools.Add(tool);
                }
            }
        }

        return allTools;
    }

    private async Task<AIAgent> CreateAgentFromConfigAsync(Models.Agents.Agent agent, Guid? userId = null, bool isAdmin = false)
    {
        var provider = agent.ProviderId.HasValue
            ? await _agentDbContext.Providers.FindAsync(agent.ProviderId.Value)
            : null;
        if (provider == null)
            throw new InvalidOperationException($"Agent '{agent.Name}' has no provider configured.");

        string modelId = agent.ModelOverride
            ?? throw new InvalidOperationException($"No model configured for agent '{agent.Name}'.");

        return provider.ProviderType switch
        {
            ProviderType.OpenAI => await CreateOpenAIAgentAsync(provider, modelId, agent, userId, isAdmin),
            ProviderType.GoogleGemini => await CreateOpenAIAgentAsync(provider, modelId, agent, userId, isAdmin),
            ProviderType.OpenAICompatible => await CreateOpenAIAgentAsync(provider, modelId, agent, userId, isAdmin),
            ProviderType.AzureOpenAI => await CreateAzureOpenAIAgentAsync(provider, modelId, agent, userId, isAdmin),
            ProviderType.Anthropic => await CreateAnthropicAgentAsync(provider, modelId, agent, userId, isAdmin),
            _ => throw new NotSupportedException($"Provider type '{provider.ProviderType}' is not supported."),
        };
    }

    private static string? GetAgentDescription(Models.Agents.Agent agent)
    {
        if (!string.IsNullOrWhiteSpace(agent.Description))
        {
            return agent.Description;
        }

        return string.IsNullOrWhiteSpace(agent.Instructions) ? null : agent.Instructions;
    }

    private async Task<List<AITool>> GetSubAgentToolsAsync(Models.Agents.Agent agent, IEnumerable<string> reservedToolNames, Guid? userId = null, bool isAdmin = false)
    {
        var bindings = await _agentDbContext.AgentSubAgents
            .Where(b => b.AgentId == agent.Id && b.IsEnabled)
            .Select(b => b.SubAgentId)
            .ToListAsync();

        if (bindings.Count == 0)
        {
            return [];
        }

        var subAgents = await _agentDbContext.Agents
            .Where(a => bindings.Contains(a.Id) && a.AgentKind == AgentKind.SubAgent && a.IsPublished)
            // A fixed order decides which of two same-named sub-agents keeps the plain name.
            .OrderBy(a => a.CreatedAt)
            .ThenBy(a => a.Id)
            .ToListAsync();

        var tools = new List<AITool>();
        // Case-insensitive, matching AgentService's check of client-declared tool names.
        var usedToolNames = new HashSet<string>(reservedToolNames, StringComparer.OrdinalIgnoreCase);
        foreach (var subAgent in subAgents)
        {
            // Named before the access check, so a sub-agent's tool name does not depend on
            // which of its siblings the caller is allowed to see.
            var toolName = ToolNameSanitizer.MakeUnique(
                ToolNameSanitizer.FromAgentName(subAgent.Name, subAgent.Id), subAgent.Id, usedToolNames);

            // Per-role access gate: only expose an sub-agent the caller may use.
            // The plugin re-checks access at call time as defense in depth.
            if (!await _agentAccessService.HasAccessAsync(subAgent.Id, userId, isAdmin))
            {
                continue;
            }

            var child = await CreateAgentFromConfigAsync(subAgent, userId, isAdmin);
            var toolDescription = !string.IsNullOrWhiteSpace(subAgent.Description)
                ? subAgent.Description
                : (!string.IsNullOrWhiteSpace(subAgent.Instructions) ? subAgent.Instructions : subAgent.Name);

            // Wrap the child so that (a) access is re-checked at call time and (b) the child's
            // own LightRAG knowledge tool is attached (scoped to its workspace) — the bare
            // AsAIFunction() path would let the child answer only from parametric knowledge.
            var plugin = new AgentToolPlugin(
                child, _agentAccessService, _knowledgeService,
                subAgent.Id, userId, isAdmin, toolName, toolDescription);
            tools.Add(plugin.AsAITool());
        }

        return tools;
    }


    private static AIAgent Create(IChatClient chatClient, string instructions, string name, string? description, List<AITool> tools)
    {
        var agent = new ChatClientAgent(chatClient,
            name: name,
            instructions: instructions,
            description: description,
            tools: tools)
            .AsBuilder()
            .UseOpenTelemetry(sourceName: "NTG.Agent.Orchestrator")
            .Build();
        return agent;
    }

    public async Task<IEnumerable<AITool>> GetMcpToolsAsync(string endpoint)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = "ntgmcpserver",
            Endpoint = new Uri(endpoint),
            ConnectionTimeout = TimeSpan.FromMinutes(2)
        });

        var mcpClient = await McpClient.CreateAsync(transport);

        var tools = await mcpClient.ListToolsAsync().ConfigureAwait(false);

        return tools.Cast<AITool>();
    }
}

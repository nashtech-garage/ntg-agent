using Aspire.Hosting;
using System.Runtime.InteropServices;

var builder = DistributedApplication.CreateBuilder(args);

var saPassword = builder.AddParameter("sql-sa-password", secret: true);
// Web search for the MCP server: Tavily (default) or SerpApi. The Google parameters keep existing setups
// working until Google retires the Custom Search JSON API on 2027-01-01.
var webSearchProvider = builder.AddParameter("web-search-provider").AsOptional();
var webSearchApiKey = builder.AddParameter("web-search-api-key", secret: true).AsOptional();
var googleApiKey = builder.AddParameter("google-api-key", secret: true).AsOptional();
var googleSearchId = builder.AddParameter("google-search-engine-id", secret: true).AsOptional();
var pgPassword = builder.AddParameter("lightrag-pg-password", secret: true);
var lightragApiKey = builder.AddParameter("lightrag-api-key", secret: true, value: "").AsOptional();
var lightragImageTag = builder.AddParameter("lightrag-image-tag", secret: false);
// LightRAG's global LLM and embedding bindings are selected independently during setup.
var lightragLlmBinding = builder.AddParameter("lightrag-llm-binding", secret: true);
var lightragLlmEndpoint = builder.AddParameter("lightrag-llm-endpoint", secret: true);
var lightragLlmApiKey = builder.AddParameter("lightrag-llm-api-key", secret: true);
var lightragLlmModel = builder.AddParameter("lightrag-llm-model", secret: true);
var lightragEmbeddingBinding = builder.AddParameter("lightrag-embedding-binding", secret: true);
var lightragEmbeddingEndpoint = builder.AddParameter("lightrag-embedding-endpoint", secret: true);
var lightragEmbeddingModel = builder.AddParameter("lightrag-embedding-model", secret: true);
var lightragEmbeddingApiKey = builder.AddParameter("lightrag-embedding-api-key", secret: true);
var lightragAzureApiVersion = builder.AddParameter("lightrag-azure-api-version", secret: true);
var lightragAzureEmbeddingApiVersion = builder.AddParameter("lightrag-azure-embedding-api-version", secret: true);
var lightragAwsRegion = builder.AddParameter("lightrag-aws-region", secret: true, value: "").AsOptional();
var lightragAwsBearerToken = builder.AddParameter("lightrag-aws-bearer-token-bedrock", secret: true, value: "").AsOptional();
var lightragAwsAccessKeyId = builder.AddParameter("lightrag-aws-access-key-id", secret: true, value: "").AsOptional();
var lightragAwsSecretAccessKey = builder.AddParameter("lightrag-aws-secret-access-key", secret: true, value: "").AsOptional();
var lightragAwsSessionToken = builder.AddParameter("lightrag-aws-session-token", secret: true, value: "").AsOptional();
var lightragOllamaLlmNumCtx = builder.AddParameter("lightrag-ollama-llm-num-ctx", secret: true);

// LightRAG + its Postgres live on a dedicated Ubuntu server reached directly over TLS.
// All default to empty = plain local run (local Docker socket, localhost:5432); set them
// in user-secrets to target the remote host instead.
var lightragDockerHost = builder.AddParameter("lightrag-docker-host", secret: true).AsOptional();          // e.g. https://4.193.109.6:2376
var lightragCertPath = builder.AddParameter("lightrag-docker-cert-path", secret: true).AsOptional();       // path to client.pfx
var lightragCertPassword = builder.AddParameter("lightrag-docker-cert-password", secret: true).AsOptional();
var lightragServerHost = builder.AddParameter("lightrag-server-host", secret: true).AsOptional();          // e.g. 4.193.109.6
var lightragGatewayUrl = builder.AddParameter("lightrag-gateway-url", secret: true).AsOptional();          // e.g. https://4.193.109.6; empty => http://localhost:8080
var lightragWebUiGatewayUrl = builder.AddParameter("lightrag-webui-gateway-url", secret: true).AsOptional(); // e.g. https://lightrag.example.com; empty => GatewayUrl
var lightragPostgresPort = builder.AddParameter("lightrag-postgres-port", secret: true).AsOptional();      // 5432 direct

var sql = builder.AddSqlServer("sqlserver", password: saPassword)
				 .WithImageTag("2022-latest")
				 .WithEndpoint("tcp", endpoint =>
				 {
					 endpoint.Port = 1433;
					 endpoint.TargetPort = 1433;
				 })
				 .WithDataVolume("ntg-agent-local-dev-sqlserver-data");

if (RuntimeInformation.OSArchitecture == Architecture.Arm64)
	sql.WithContainerRuntimeArgs("--platform", "linux/amd64");

var db = sql.AddDatabase("NTGAgent");

var migrateAdmin = builder.AddExecutable(
		"db-migrate-admin",
		"dotnet",
		workingDirectory: "..",
		"ef", "database", "update",
		"--project", "NTG.Agent.Admin/NTG.Agent.Admin/NTG.Agent.Admin.csproj",
		"--startup-project", "NTG.Agent.Admin/NTG.Agent.Admin/NTG.Agent.Admin.csproj")
	.WithEnvironment("ConnectionStrings__DefaultConnection", db)
	.WaitFor(db);

var migrateOrchestrator = builder.AddExecutable(
		"db-migrate-orchestrator",
		"dotnet",
		workingDirectory: "..",
		"ef", "database", "update",
		"--project", "NTG.Agent.Orchestrator/NTG.Agent.Orchestrator.csproj",
		"--startup-project", "NTG.Agent.Orchestrator/NTG.Agent.Orchestrator.csproj",
		// The Orchestrator has two DbContexts since the AG-UI merge; AppIdentityDbContext
		// owns no migrations (Identity schema belongs to the WebClient), so migrate AgentDbContext.
		"--context", "AgentDbContext")
	.WithEnvironment("ConnectionStrings__DefaultConnection", db)
	.WaitForCompletion(migrateAdmin);

var mcpServer = builder.AddDotnetProject("ntg-agent-mcp-server", "../NTG.Agent.MCP.Server/NTG.Agent.MCP.Server.csproj")
	.WithEnvironment("WebSearch__Provider", webSearchProvider)
	.WithEnvironment("WebSearch__ApiKey", webSearchApiKey)
	.WithEnvironment("Google__ApiKey", googleApiKey)
	.WithEnvironment("Google__SearchEngineId", googleSearchId);

var orchestrator = builder.AddDotnetProject("ntg-agent-orchestrator", "../NTG.Agent.Orchestrator/NTG.Agent.Orchestrator.csproj")
	.WithExternalHttpEndpoints()
	.WithReference(mcpServer)
	.WaitForCompletion(migrateOrchestrator)
	// The Orchestrator spawns per-agent LightRAG containers on the remote Ubuntu
	// Docker daemon (over the SSH tunnel) against the standalone Postgres there. That
	// server is provisioned independently, so there is no local resource to wait on.
	.WithEnvironment("ConnectionStrings__DefaultConnection", db)
	// LightRAG per-agent container provisioning config (see LightRagSettings /
	// LightRagContainerManager). These replace the old singleton "lightrag" container
	// env — the Orchestrator now applies them to each spawned lightrag-agent-{id}.
	.WithEnvironment("LightRag__ApiKey", lightragApiKey)
	.WithEnvironment("LightRag__ImageRef", "ghcr.io/hkuds/lightrag")
	.WithEnvironment("LightRag__ImageTag", lightragImageTag)
	.WithEnvironment("LightRag__PostgresHostAlias", "lightrag-postgres")
	.WithEnvironment("LightRag__PostgresPassword", pgPassword)
	.WithEnvironment("LightRag__PostgresDatabase", "uploaded-documents")
	// Remote Ubuntu server, reached directly over TLS: the Docker daemon on :2376 with a
	// client certificate, and the nginx gateway on :443 which routes /agents/{agentId}/* to
	// that agent's container by name over the Docker network (containers publish no host
	// ports). Inbound access is gated by the Azure NSG rules. All default to empty for a
	// plain local run (local Docker socket + the deploy/lightrag-local gateway).
	.WithEnvironment("LightRag__DockerHost", lightragDockerHost)
	.WithEnvironment("LightRag__DockerCertPath", lightragCertPath)
	.WithEnvironment("LightRag__DockerCertPassword", lightragCertPassword)
	.WithEnvironment("LightRag__ServerHost", lightragServerHost)
	.WithEnvironment("LightRag__GatewayUrl", lightragGatewayUrl)
	.WithEnvironment("LightRag__WebUiGatewayUrl", lightragWebUiGatewayUrl)
	.WithEnvironment("LightRag__PostgresPort", lightragPostgresPort)
	.WithEnvironment("LightRag__LlmBinding", lightragLlmBinding)
	.WithEnvironment("LightRag__LlmModel", lightragLlmModel)
	.WithEnvironment("LightRag__LlmEndpoint", lightragLlmEndpoint)
	.WithEnvironment("LightRag__LlmApiKey", lightragLlmApiKey)
	.WithEnvironment("LightRag__EmbeddingBinding", lightragEmbeddingBinding)
	.WithEnvironment("LightRag__EmbeddingModel", lightragEmbeddingModel)
	.WithEnvironment("LightRag__EmbeddingEndpoint", lightragEmbeddingEndpoint)
	.WithEnvironment("LightRag__EmbeddingApiKey", lightragEmbeddingApiKey)
	.WithEnvironment("LightRag__AzureApiVersion", lightragAzureApiVersion)
	.WithEnvironment("LightRag__AzureEmbeddingApiVersion", lightragAzureEmbeddingApiVersion)
	.WithEnvironment("LightRag__AwsRegion", lightragAwsRegion)
	.WithEnvironment("LightRag__AwsBearerTokenBedrock", lightragAwsBearerToken)
	.WithEnvironment("LightRag__AwsAccessKeyId", lightragAwsAccessKeyId)
	.WithEnvironment("LightRag__AwsSecretAccessKey", lightragAwsSecretAccessKey)
	.WithEnvironment("LightRag__AwsSessionToken", lightragAwsSessionToken)
	.WithEnvironment("LightRag__OllamaLlmNumCtx", lightragOllamaLlmNumCtx)
	.WithEnvironment("LightRag__EmbeddingDim", "1536")
	.WithEnvironment("LightRag__ChunkSize", "1500")
	.WithEnvironment("LightRag__ChunkOverlap", "100")
	.WithEnvironment("LightRag__MaxAsync", "8")
	.WithEnvironment("LightRag__MaxParallelInsert", "2")
	.WithEnvironment("LightRag__EmbeddingFuncMaxAsync", "8");

builder.AddDotnetProject("ntg-agent-webclient", "../NTG.Agent.WebClient/NTG.Agent.WebClient/NTG.Agent.WebClient.csproj")
	.WithExternalHttpEndpoints()
	.WithReference(orchestrator)
	.WaitFor(orchestrator)
	.WaitForCompletion(migrateOrchestrator)
	.WithEnvironment("ConnectionStrings__DefaultConnection", db);

builder.AddDotnetProject("ntg-agent-admin", "../NTG.Agent.Admin/NTG.Agent.Admin/NTG.Agent.Admin.csproj")
	.WithExternalHttpEndpoints()
	.WithReference(orchestrator)
	.WaitFor(orchestrator)
	.WaitForCompletion(migrateOrchestrator)
	.WithEnvironment("ConnectionStrings__DefaultConnection", db);

builder.AddNextJsApp("ntg-agent-ag-ui-webclient", "../NTG.Agent.CopilotKitApp")
    .WithReference(orchestrator)
    .WaitFor(orchestrator)
    // route.ts resolves the backend via ORCHESTRATOR_URL (service-discovery env vars contain
    // dashes from the resource name, which the Next.js code does not read).
    .WithEnvironment("ORCHESTRATOR_URL", orchestrator.GetEndpoint("https"))
    .WithExternalHttpEndpoints();

await builder.Build().RunAsync();

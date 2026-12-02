using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Moq;
using NTG.Agent.Common.Dtos.Agents;
using NTG.Agent.Common.Dtos.Constants;
using NTG.Agent.Common.Knowledge;
using NTG.Agent.Orchestrator.Data;
using NTG.Agent.Orchestrator.Exceptions;
using NTG.Agent.Orchestrator.Models.Agents;
using NTG.Agent.Orchestrator.Models.Identity;
using NTG.Agent.Orchestrator.Services.Agents;
using AgentModel = NTG.Agent.Orchestrator.Models.Agents.Agent;

namespace NTG.Agent.Orchestrator.Tests.Services;

[TestFixture]
public class AgentFactoryTests
{
    private AgentDbContext _context;
    private AgentFactory _factory;
    private Guid _userId;
    private Guid _roleId;

    [SetUp]
    public void Setup()
    {
        var options = new DbContextOptionsBuilder<AgentDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _context = new AgentDbContext(options);
        _factory = new AgentFactory(
            new ConfigurationBuilder().Build(),
            _context,
            new Mock<IKnowledgeService>().Object,
            new AgentAccessService(_context),
            new RenderableToolCapture());

        _userId = Guid.NewGuid();
        _roleId = Guid.NewGuid();

        // Seed a user holding a role that will be granted access to the agents under test.
        _context.Roles.Add(new Role { Id = _roleId, Name = "Engineering" });
        _context.Users.Add(new User { Id = _userId, UserName = "user", Email = "user@test.com" });
        _context.UserRoles.Add(new UserRole { UserId = _userId, RoleId = _roleId });
        _context.SaveChanges();
    }

    [TearDown]
    public void TearDown()
    {
        _context.Database.EnsureDeleted();
        _context.Dispose();
    }

    // Seeds a published agent of the given kind with a role grant for _userId's role,
    // so any refusal in CreateAgent stems from the agent's kind, not from access.
    private Guid SeedGrantedAgent(AgentKind kind)
    {
        var agentId = Guid.NewGuid();
        _context.Agents.Add(new AgentModel
        {
            Id = agentId,
            Name = "Test Agent",
            Instructions = "Test",
            IsPublished = true,
            AgentKind = kind,
            // No provider configured — unreachable for Inner; makes Outer fail *after* the access gate
            OwnerUserId = Guid.NewGuid(),
            UpdatedByUserId = Guid.NewGuid()
        });
        _context.AgentRoles.Add(new AgentRole { Id = Guid.NewGuid(), AgentId = agentId, RoleId = _roleId });
        _context.SaveChanges();
        return agentId;
    }

    [Test]
    public async Task CreateAgent_WithUser_SubAgentWithRoleGrant_ThrowsAccessDenied()
    {
        // Sub-agents are tool-only: even with a valid role grant, the user-facing
        // overload must refuse to instantiate one directly (PR #277 review fix).
        var agentId = SeedGrantedAgent(AgentKind.SubAgent);

        await Assert.ThrowsAsync<AgentAccessDeniedException>(() =>
            _factory.CreateAgent(agentId, _userId, isAdmin: false));
    }

    [Test]
    public async Task CreateAgent_WithUser_AgentWithRoleGrant_PassesAccessGate()
    {
        // Control for the test above: an identical Agent gets through the access
        // gate and only fails later at provider creation (no provider configured) — proving
        // the Inner refusal is kind-based, not access-based.
        var agentId = SeedGrantedAgent(AgentKind.Agent);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _factory.CreateAgent(agentId, _userId, isAdmin: false));
    }

    [Test]
    public async Task CreateAgent_AnonymousWithAnonymousRoleGrant_PassesAccessGate()
    {
        var agentId = Guid.NewGuid();
        _context.Agents.Add(new AgentModel
        {
            Id = agentId,
            Name = "Anonymous Agent",
            Instructions = "Test",
            IsPublished = true,
            AgentKind = AgentKind.Agent,
            OwnerUserId = Guid.NewGuid(),
            UpdatedByUserId = Guid.NewGuid()
        });
        _context.AgentRoles.Add(new AgentRole
        {
            Id = Guid.NewGuid(),
            AgentId = agentId,
            RoleId = Guid.Parse(Constants.AnonymousRoleId)
        });
        _context.SaveChanges();

        // No provider is configured, so reaching provider creation proves the anonymous
        // role passed the access gate.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _factory.CreateAgent(agentId, userId: null, isAdmin: false));
    }

    [Test]
    public async Task CreateAgent_AnonymousWithoutAnonymousRoleGrant_ThrowsAccessDenied()
    {
        var agentId = SeedGrantedAgent(AgentKind.Agent);

        await Assert.ThrowsAsync<AgentAccessDeniedException>(() =>
            _factory.CreateAgent(agentId, userId: null, isAdmin: false));
    }

    [Test]
    public async Task CreateAgent_SubAgentNames_BecomeValidUniqueToolNames()
    {
        var providerId = SeedOpenAiProvider();
        var parentId = SeedAgentForTools(AgentKind.Agent, "Concierge", providerId, ageMinutes: 10);
        var finance = SeedAgentForTools(AgentKind.SubAgent, "Tài chính - Kế toán", providerId, ageMinutes: 9);
        SeedAgentForTools(AgentKind.SubAgent, "Tai chinh - Ke toan", providerId, ageMinutes: 8);
        SeedAgentForTools(AgentKind.SubAgent, "Mémory", providerId, ageMinutes: 7);
        SeedAgentForTools(AgentKind.SubAgent, "render_a2ui", providerId, ageMinutes: 6);
        SeedAgentForTools(AgentKind.SubAgent, "财务助理", providerId, ageMinutes: 5);
        BindAllSubAgents(parentId);

        var toolNames = await GetToolNamesAsync(parentId);

        Assert.That(toolNames, Has.Count.EqualTo(5));
        Assert.That(toolNames, Has.All.Match("^[a-zA-Z0-9_-]{1,64}$"));
        Assert.That(toolNames.Distinct(StringComparer.OrdinalIgnoreCase).Count(), Is.EqualTo(toolNames.Count));
        Assert.That(toolNames, Has.None.EqualTo("memory").IgnoreCase);
        Assert.That(toolNames, Has.None.EqualTo("render_a2ui").IgnoreCase);
        // The older of two same-named sub-agents keeps the plain name.
        Assert.That(toolNames, Does.Contain("Tai_chinh_-_Ke_toan"));
        Assert.That(toolNames, Does.Not.Contain($"Tai_chinh_-_Ke_toan_{finance.ToString("N")[..8]}"));
    }

    [Test]
    public async Task CreateAgent_SubAgentToolName_DoesNotDependOnCallerAccess()
    {
        var providerId = SeedOpenAiProvider();
        var parentId = SeedAgentForTools(AgentKind.Agent, "Concierge", providerId, ageMinutes: 10);
        SeedAgentForTools(AgentKind.SubAgent, "Kế toán", providerId, ageMinutes: 9, grantToUser: false);
        var visible = SeedAgentForTools(AgentKind.SubAgent, "Ke toan", providerId, ageMinutes: 8);
        BindAllSubAgents(parentId);

        var toolNames = await GetToolNamesAsync(parentId);

        // The caller cannot see the older "Kế toán", yet the visible one keeps the same
        // suffixed name it gets for callers who see both.
        Assert.That(toolNames, Is.EqualTo(new[] { $"Ke_toan_{visible.ToString("N")[..8]}" }));
    }

    private Guid SeedOpenAiProvider()
    {
        var providerId = Guid.NewGuid();
        // A client is only constructed, never called, so no real key or network is needed.
        _context.Providers.Add(new Provider
        {
            Id = providerId,
            Name = "OpenAI",
            ProviderType = ProviderType.OpenAI,
            ApiKey = "test-key"
        });
        _context.SaveChanges();
        return providerId;
    }

    private Guid SeedAgentForTools(
        AgentKind kind, string name, Guid providerId, int ageMinutes, bool grantToUser = true)
    {
        var agentId = Guid.NewGuid();
        _context.Agents.Add(new AgentModel
        {
            Id = agentId,
            Name = name,
            Instructions = "Test",
            IsPublished = true,
            AgentKind = kind,
            ProviderId = providerId,
            ModelOverride = "gpt-test",
            CreatedAt = DateTime.UtcNow.AddMinutes(-ageMinutes),
            OwnerUserId = Guid.NewGuid(),
            UpdatedByUserId = Guid.NewGuid()
        });
        if (grantToUser)
        {
            _context.AgentRoles.Add(new AgentRole { Id = Guid.NewGuid(), AgentId = agentId, RoleId = _roleId });
        }
        _context.SaveChanges();
        return agentId;
    }

    private void BindAllSubAgents(Guid parentId)
    {
        foreach (var subAgentId in _context.Agents.Where(a => a.AgentKind == AgentKind.SubAgent).Select(a => a.Id).ToList())
        {
            _context.AgentSubAgents.Add(new AgentSubAgent { AgentId = parentId, SubAgentId = subAgentId, IsEnabled = true });
        }
        _context.SaveChanges();
    }

    private async Task<List<string>> GetToolNamesAsync(Guid agentId)
    {
        var agent = await _factory.CreateAgent(agentId, _userId, isAdmin: false);
        // Read the same way AgentService does when filtering client-declared tools.
        var tools = agent.GetService<ChatOptions>()?.Tools ?? [];
        return tools.Select(t => t.Name).ToList();
    }
}

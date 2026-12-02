using NTG.Agent.Orchestrator.Services.Agents;
using System.Text.RegularExpressions;

namespace NTG.Agent.Orchestrator.Tests.Services.Agents;

[TestFixture]
public class ToolNameSanitizerTests
{
    // The function-name rule OpenAI / Azure OpenAI enforce on tool definitions.
    private static readonly Regex OpenAiToolName = new("^[a-zA-Z0-9_-]{1,64}$");
    private static readonly Guid AgentId = Guid.Parse("d95ba6c5-b75d-4df2-934e-2d19b7d72d66");

    [TestCase("Finance Helpdesk", "Finance_Helpdesk")]
    [TestCase("IT-Helpdesk_v2", "IT-Helpdesk_v2")]
    [TestCase("  Research Agent  ", "Research_Agent")]
    public void FromAgentName_AsciiName_KeepsExistingBehaviour(string name, string expected)
    {
        Assert.That(ToolNameSanitizer.FromAgentName(name, AgentId), Is.EqualTo(expected));
    }

    [TestCase("Tài chính - Kế toán", "Tai_chinh_-_Ke_toan")]
    [TestCase("Trợ lý Nhân sự", "Tro_ly_Nhan_su")]
    [TestCase("Đào tạo & Phát triển", "Dao_tao___Phat_trien")]
    [TestCase("Café Müller", "Cafe_Muller")]
    public void FromAgentName_NameWithDiacritics_FoldsToAscii(string name, string expected)
    {
        var result = ToolNameSanitizer.FromAgentName(name, AgentId);

        Assert.That(result, Is.EqualTo(expected));
        Assert.That(result, Does.Match(OpenAiToolName));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("财务助理")]
    [TestCase("🤖✨")]
    public void FromAgentName_NothingUsable_FallsBackToIdBasedName(string? name)
    {
        var result = ToolNameSanitizer.FromAgentName(name, AgentId);

        Assert.That(result, Is.EqualTo("agent_d95ba6c5b75d4df2934e2d19b7d72d66"));
        Assert.That(result, Does.Match(OpenAiToolName));
    }

    [Test]
    public void FromAgentName_LongName_IsCappedAt64Characters()
    {
        var name = "Trợ lý hỗ trợ khách hàng doanh nghiệp khu vực miền Nam và miền Trung Việt Nam";

        var result = ToolNameSanitizer.FromAgentName(name, AgentId);

        Assert.That(result.Length, Is.LessThanOrEqualTo(ToolNameSanitizer.MaxLength));
        Assert.That(result, Does.Match(OpenAiToolName));
        Assert.That(result, Does.Not.EndWith("_"));
    }

    [Test]
    public void MakeUnique_FreshName_ReturnedAsIs()
    {
        var used = new HashSet<string>();

        var result = ToolNameSanitizer.MakeUnique("Finance_Helpdesk", AgentId, used);

        Assert.That(result, Is.EqualTo("Finance_Helpdesk"));
        Assert.That(used, Does.Contain("Finance_Helpdesk"));
    }

    [Test]
    public void MakeUnique_CollidingName_GetsIdSuffix()
    {
        // "Kế toán" and "Ke toan" both sanitize to "Ke_toan".
        var used = new HashSet<string> { "Ke_toan" };

        var result = ToolNameSanitizer.MakeUnique("Ke_toan", AgentId, used);

        Assert.That(result, Is.EqualTo("Ke_toan_d95ba6c5"));
        Assert.That(used, Does.Contain(result));
    }

    [Test]
    public void MakeUnique_CollidingMaxLengthName_StaysWithinLimit()
    {
        var name = new string('a', ToolNameSanitizer.MaxLength);
        var used = new HashSet<string> { name };

        var result = ToolNameSanitizer.MakeUnique(name, AgentId, used);

        Assert.That(result, Does.Match(OpenAiToolName));
        Assert.That(result, Does.EndWith("_d95ba6c5"));
    }

    [Test]
    public void MakeUnique_SuffixedNameAlsoTaken_FallsBackToIdBasedName()
    {
        var used = new HashSet<string> { "Ke_toan", "Ke_toan_d95ba6c5" };

        var result = ToolNameSanitizer.MakeUnique("Ke_toan", AgentId, used);

        Assert.That(result, Is.EqualTo("agent_d95ba6c5b75d4df2934e2d19b7d72d66"));
    }

    [Test]
    public void MakeUnique_IdBasedFallbackAlsoTaken_AppendsCounterUntilFree()
    {
        var used = new HashSet<string>
        {
            "Ke_toan",
            "Ke_toan_d95ba6c5",
            "agent_d95ba6c5b75d4df2934e2d19b7d72d66",
            "agent_d95ba6c5b75d4df2934e2d19b7d72d66_2",
        };
        var countBefore = used.Count;

        var result = ToolNameSanitizer.MakeUnique("Ke_toan", AgentId, used);

        Assert.That(result, Is.EqualTo("agent_d95ba6c5b75d4df2934e2d19b7d72d66_3"));
        Assert.That(result, Does.Match(OpenAiToolName));
        Assert.That(used, Has.Count.EqualTo(countBefore + 1));
    }

    [Test]
    public void MakeUnique_NameOfReservedRuntimeTool_IsNotReused()
    {
        // A sub-agent named "Mémory" sanitizes to "Memory", which must not shadow the
        // per-request "memory" knowledge tool (reserved case-insensitively by AgentFactory).
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "memory" };

        var result = ToolNameSanitizer.MakeUnique(
            ToolNameSanitizer.FromAgentName("Mémory", AgentId), AgentId, used);

        Assert.That(result, Is.EqualTo("Memory_d95ba6c5"));
    }
}

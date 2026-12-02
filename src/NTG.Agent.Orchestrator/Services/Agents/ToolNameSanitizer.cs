using System.Globalization;
using System.Text;

namespace NTG.Agent.Orchestrator.Services.Agents;

/// <summary>
/// Derives the function/tool name a sub-agent is exposed under from its display name.
/// OpenAI and Azure OpenAI reject tool names outside <c>^[a-zA-Z0-9_-]{1,64}$</c>, failing the
/// whole chat request, so the name is folded to ASCII (diacritics stripped, e.g.
/// "Tài chính - Kế toán" → "Tai_chinh_-_Ke_toan"), capped at 64 characters and kept unique
/// among the parent agent's tools. Names that are already plain ASCII come out unchanged.
/// </summary>
public static class ToolNameSanitizer
{
    public const int MaxLength = 64;

    public static string FromAgentName(string? name, Guid agentId)
    {
        var builder = new StringBuilder();
        foreach (var ch in (name ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            // 'đ'/'Đ' are standalone letters in Unicode, not 'd' plus a combining mark.
            var folded = ch switch { 'đ' => 'd', 'Đ' => 'D', _ => ch };
            builder.Append(char.IsAsciiLetterOrDigit(folded) || folded == '_' || folded == '-' ? folded : '_');
        }

        var sanitized = builder.ToString().Trim('_');
        if (sanitized.Length > MaxLength)
        {
            sanitized = sanitized[..MaxLength].TrimEnd('_');
        }

        return sanitized.Length == 0 ? FallbackName(agentId) : sanitized;
    }

    /// <summary>
    /// Returns <paramref name="toolName"/> if it is not yet in <paramref name="usedNames"/>,
    /// otherwise a variant suffixed with part of the agent id, then the id-based name, then the
    /// id-based name with a counter. The result is always added to the set, so it is unique
    /// under the set's comparer.
    /// </summary>
    public static string MakeUnique(string toolName, Guid agentId, ISet<string> usedNames)
    {
        if (usedNames.Add(toolName))
        {
            return toolName;
        }

        var suffix = "_" + agentId.ToString("N")[..8];
        var candidate = toolName[..Math.Min(toolName.Length, MaxLength - suffix.Length)] + suffix;
        if (usedNames.Add(candidate))
        {
            return candidate;
        }

        var fallback = FallbackName(agentId);
        candidate = fallback;
        for (var counter = 2; !usedNames.Add(candidate); counter++)
        {
            candidate = $"{fallback}_{counter}";
        }

        return candidate;
    }

    private static string FallbackName(Guid agentId) => $"agent_{agentId:N}";
}

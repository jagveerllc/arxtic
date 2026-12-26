using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Users;
using Jagveer.Platform.Contracts.Formats;

namespace Arxtic.Application.Agents;

/// <summary>The names an agent's work is shown with. An agent's name is a key's or a connected app's, so somebody typed it.</summary>
public static class AgentNames
{
    /// <summary>What an agent's suggestions are attributed to (C26): "Claude (Alice's agent)".</summary>
    public static string AuthorName(string? agentName, User user) => $"{AgentName(agentName)} ({user.DisplayName}'s agent)";

    /// <summary>The agent's own name, as comments show it ("via Claude"), or "Agent" when it can't be shown.</summary>
    public static string AgentName(string? agentName) => ShownText.Clean(agentName, Comment.MaxViaAgentLength) ?? "Agent";
}

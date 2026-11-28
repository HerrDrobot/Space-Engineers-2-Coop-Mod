namespace SE2CoopMod;

internal sealed record LobbyPlayerEntry(string DisplayName, bool IsHost, bool IsSelf, PeerNetworkMetrics? Metrics);

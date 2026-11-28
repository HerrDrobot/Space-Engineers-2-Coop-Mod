namespace SE2CoopMod;

internal sealed record PeerNetworkMetrics(int PingMs, float QualityLocal, float QualityRemote, int PendingReliableBytes, string ConnectionState);

using System.Collections.Generic;
using Keen.VRage.Core.Services.GameSessions;
using Steamworks;

namespace SE2CoopMod;

internal sealed record LobbySnapshot(
    bool HasSession,
    bool IsHost,
    bool IsLobby,
    string JoinCode,
    JoinableSessionType Visibility,
    int CurrentPlayers,
    int MaxPlayers,
    IReadOnlyList<LobbyPlayerEntry> Players,
    CSteamID LobbyId,
    bool AutoPauseEnabled,
    bool FriendMarkersEnabled,
    string LastNetworkEvent);

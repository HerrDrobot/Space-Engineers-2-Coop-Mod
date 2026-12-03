using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Keen.Game2.Game.Networking;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.VRage.Core.Game.GameSystems.OWT;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Services.Data;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.Core.Services.Networking;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Steamworks;

namespace SE2CoopMod;

internal sealed class CoopSessionBridge : IDisposable
{
	private readonly CoopConfig _config;

	private readonly CoopNetworkTuner _tuner;

	private readonly CoopFriendMarkers _friendMarkers;

	private readonly Action<string> _log;

	private IGameSessionsService? _sessionsService;

	private GameCoreScene? _coreScene;

	private IGameSession? _hookedSession;

	private IPeerToPeerSession? _hookedComms;

	private IHostedGameSession? _lastConfiguredHostedSession;

	private JoinableSessionType _currentVisibility;

	private bool _autoPauseInitializedForSession;

	private bool _userManuallyEnabledAutoPause;

	private readonly object _eventsLock = new object();

	private readonly Queue<string> _recentEvents = new Queue<string>();

	private string _lastNetworkEvent = string.Empty;

	private Timer? _maintenanceTimer;

	private int _maintenanceDisposed;

	private int _clientReconcileInFlight;

	private int _clientReconcileCounter;

	private int _watchdogPostPending;

	private int _watchdogCounter;

	private readonly Dictionary<GameServiceUser, long> _stalePeerFirstSeenMs = new Dictionary<GameServiceUser, long>();

	public CoopNetworkTuner Tuner => _tuner;

	public CoopSessionBridge(CoopConfig config, CoopNetworkTuner tuner, CoopFriendMarkers friendMarkers, Action<string> log)
	{
		_config = config;
		_tuner = tuner;
		_friendMarkers = friendMarkers;
		_log = log;
		_currentVisibility = config.ParsedDefaultVisibility;
	}

	public bool ToggleFriendMarkers()
	{
		bool flag = !_friendMarkers.Enabled;
		_friendMarkers.Enabled = flag;
		RecordEvent(flag ? "Freunde-Marker (Welt/Karte) aktiviert" : "Freunde-Marker (Welt/Karte) deaktiviert");
		return flag;
	}

	public void AttachCoreScene(object? userObject)
	{
		if (userObject is GameCoreScene coreScene)
		{
			_coreScene = coreScene;
			_friendMarkers.AttachCoreScene(coreScene);
			_log("Attached to GameCoreScene.");
		}
	}

	public void AttachEngine(Entity engine)
	{
		try
		{
			_friendMarkers.AttachEngine(engine);
			ImmutableArray<Component>.Enumerator enumerator = engine.Components.GetEnumerator();
			while (enumerator.MoveNext())
			{
				if (enumerator.Current is IGameSessionsService gameSessionsService)
				{
					_sessionsService = gameSessionsService;
					_log("Attached to IGameSessionsService (" + gameSessionsService.GetType().Name + ").");
					break;
				}
			}
			if (_sessionsService == null)
			{
				_log("Warning: IGameSessionsService not found on engine entity.");
			}
			StartMaintenanceTimer();
		}
		catch (Exception value)
		{
			_log($"Error attaching engine services: {value}");
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _maintenanceDisposed, 1) == 0)
		{
			try { _maintenanceTimer?.Dispose(); } catch { }
			_maintenanceTimer = null;
			UnhookComms();
		}
	}

	private void StartMaintenanceTimer()
	{
		if (_maintenanceTimer == null && Volatile.Read(in _maintenanceDisposed) == 0)
		{
			_maintenanceTimer = new Timer(_ => OnMaintenanceTick(), null, TimeSpan.FromSeconds(2L), TimeSpan.FromMilliseconds(350L));
		}
	}

	private void OnMaintenanceTick()
	{
		if (Volatile.Read(in _maintenanceDisposed) != 0)
			return;

		GameCoreScene? coreScene = _coreScene;
		if (coreScene == null)
			return;

		// 1. Client-side Hand Drill Ore Detection, ColonizationMap, and Toolbar reconciler (~1s cadence on Client DCS)
		try
		{
			Entity? gameClient = coreScene.GameClient;
			if (gameClient != null)
			{
				if ((Interlocked.Increment(ref _clientReconcileCounter) % 3) == 0)
				{
					WorldSessionComponent? clientWorld = gameClient.TryGet<WorldSessionComponent>();
					Session? clientSession = clientWorld?.OwnedSession;
					Scene? clientScene = clientWorld?.Scene;
					if (clientSession != null && clientScene != null && !clientSession.IsUnloading &&
						Interlocked.CompareExchange(ref _clientReconcileInFlight, 1, 0) == 0)
					{
						long sessionGen = CoopStabilityPatches.CurrentSessionGeneration;
						long dcsReqStart = Stopwatch.GetTimestamp();
						clientScene.MoveToDCS<TransformsFinalized>().OnCompleted(() =>
						{
							long cbStart = Stopwatch.GetTimestamp();
							CoopPerfDiagnostics.RecordDurationTicks(PerfMetricKind.MoveToDcsWaitMs, dcsReqStart);
							try
							{
								if (Volatile.Read(in _maintenanceDisposed) == 0 &&
									!clientSession.IsUnloading &&
									sessionGen == CoopStabilityPatches.CurrentSessionGeneration)
								{
									CoopStabilityPatches.ReconcileClientOreDetectorsAndMap(clientSession, _log);
									CoopStabilityPatches.EnsureClientToolbarSynced(clientSession, _log);
									CoopPerfDiagnostics.MaybeLogSummaryThrottled(_log);
								}
							}
							catch
							{
							}
							finally
							{
								CoopPerfDiagnostics.RecordDurationTicks(PerfMetricKind.MoveToDcsCallbackMs, cbStart, "MoveToDCS_Reconcile");
								Interlocked.Exchange(ref _clientReconcileInFlight, 0);
							}
						});
					}
				}
			}
			else
			{
				Interlocked.Exchange(ref _clientReconcileInFlight, 0);
			}
		}
		catch
		{
			Interlocked.Exchange(ref _clientReconcileInFlight, 0);
		}

		// 2. Host Zombie Peer Watchdog & Tier1 detour guard (every ~1.4s)
		if ((Interlocked.Increment(ref _watchdogCounter) & 3) == 0)
		{
			try
			{
				CoopDetour.ReapplyIfTierPromoted(_log);
			}
			catch
			{
			}
		}

		if ((_watchdogCounter & 3) == 0 &&
			coreScene.GameServer != null &&
			Interlocked.CompareExchange(ref _watchdogPostPending, 1, 0) == 0)
		{
			long watchdogGen = CoopStabilityPatches.CurrentSessionGeneration;
			_ = Task.Run(() =>
			{
				try
				{
					if (Volatile.Read(in _maintenanceDisposed) == 0 &&
						watchdogGen == CoopStabilityPatches.CurrentSessionGeneration)
					{
						CheckHostZombiePeers(coreScene, watchdogGen);
					}
				}
				catch
				{
				}
				finally
				{
					Interlocked.Exchange(ref _watchdogPostPending, 0);
				}
			});
		}
	}

	private void CheckHostZombiePeers(GameCoreScene coreScene, long sessionGen)
	{
		Entity? gameServer = coreScene.GameServer;
		IGameSession? activeSession = GetActiveSession();
		if (gameServer == null || activeSession is not IHostedGameSession || sessionGen != CoopStabilityPatches.CurrentSessionGeneration)
		{
			lock (_stalePeerFirstSeenMs) { _stalePeerFirstSeenMs.Clear(); }
			return;
		}

		GameServerNetworkingComponent? gns = gameServer.TryGet<GameServerNetworkingComponent>();
		if (gns == null)
			return;

		HashSet<GameServiceUser> validated = CoopStabilityPatches.GetValidatedServerPeersSnapshot(gns);
		if (validated.Count == 0)
		{
			lock (_stalePeerFirstSeenMs) { _stalePeerFirstSeenMs.Clear(); }
			return;
		}

		// Collect Steam lobby members & keep lobby joinable
		CSteamID lobbyId = TryGetLobbyId(activeSession);
		HashSet<ulong>? lobbyMembers = null;
		if (lobbyId != CSteamID.Nil && lobbyId.IsValid())
		{
			try
			{
				int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
				if (count > 0)
				{
					lobbyMembers = new HashSet<ulong>();
					for (int i = 0; i < count; i++)
					{
						lobbyMembers.Add(SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i).m_SteamID);
					}
				}
			}
			catch
			{
			}
		}

		long now = Environment.TickCount64;
		var toEvict = new List<(GameServiceUser Peer, string Reason)>();

		lock (_stalePeerFirstSeenMs)
		{
			var toRemoveTracking = new List<GameServiceUser>();
			foreach (GameServiceUser tracked in _stalePeerFirstSeenMs.Keys)
			{
				if (!validated.Contains(tracked))
					toRemoveTracking.Add(tracked);
			}
			foreach (GameServiceUser r in toRemoveTracking)
				_stalePeerFirstSeenMs.Remove(r);

			foreach (GameServiceUser peer in validated)
			{
				bool stale = false;
				string reason = string.Empty;

				try
				{
					SteamNetworkingIdentity netId = default;
					bool haveSteamId = activeSession.Communication is { } comms && TryGetPeerSteamIdentity(comms, peer, out netId);
					ulong steam64 = haveSteamId ? netId.GetSteamID64() : 0UL;

					if (haveSteamId && steam64 != 0 && lobbyMembers != null && !lobbyMembers.Contains(steam64))
					{
						stale = true;
						reason = "left Steam lobby";
					}
					else if (haveSteamId)
					{
						ESteamNetworkingConnectionState state = SteamNetworkingMessages.GetSessionConnectionInfo(ref netId, out _, out _);
						if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_None ||
							state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer ||
							state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally)
						{
							stale = true;
							reason = $"Steam state={state}";
						}
					}
				}
				catch
				{
				}

				if (!stale)
				{
					_stalePeerFirstSeenMs.Remove(peer);
					continue;
				}

				if (!_stalePeerFirstSeenMs.TryGetValue(peer, out long firstSeen))
				{
					_stalePeerFirstSeenMs[peer] = now;
				}
				else if (now - firstSeen >= 6000L)
				{
					_stalePeerFirstSeenMs.Remove(peer);
					toEvict.Add((peer, reason));
				}
			}
		}

		if (toEvict.Count == 0 || sessionGen != CoopStabilityPatches.CurrentSessionGeneration)
			return;

		WorldSessionComponent? serverWorld = gameServer.TryGet<WorldSessionComponent>();
		Scene? serverScene = serverWorld?.Scene;
		Session? serverSession = serverWorld?.OwnedSession;

		if (serverScene != null && serverSession != null && !serverSession.IsUnloading)
		{
			serverScene.MoveToDCS<TransformsFinalized>().OnCompleted(() =>
			{
				if (Volatile.Read(in _maintenanceDisposed) != 0 ||
					serverSession.IsUnloading ||
					sessionGen != CoopStabilityPatches.CurrentSessionGeneration)
				{
					return;
				}
				foreach (var (peer, reason) in toEvict)
				{
					if (CoopStabilityPatches.EvictStaleServerPeer(gns, peer, reason))
					{
						RecordEvent($"Abgestürzter/getrennter Spieler bereinigt ({reason}) – Rejoin bereit");
						_friendMarkers.TriggerSyncNow();
					}
				}
			});
		}
		else
		{
			foreach (var (peer, reason) in toEvict)
			{
				if (sessionGen != CoopStabilityPatches.CurrentSessionGeneration)
					break;
				if (CoopStabilityPatches.EvictStaleServerPeer(gns, peer, reason))
				{
					RecordEvent($"Abgestürzter/getrennter Spieler bereinigt ({reason}) – Rejoin bereit");
					_friendMarkers.TriggerSyncNow();
				}
			}
		}
	}

	internal static bool TryGetPeerSteamIdentity(IPeerToPeerSession? comms, GameServiceUser user, out SteamNetworkingIdentity identity)
	{
		identity = default;
		if (comms == null)
			return false;
		try
		{
			object? cur = comms;
			for (int depth = 0; cur != null && depth < 5; depth++)
			{
				MethodInfo? m = cur.GetType().GetMethod("TryGetIdentity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
				if (m != null)
				{
					object?[] args = new object?[] { user, default(SteamNetworkingIdentity) };
					if (m.Invoke(cur, args) is true && args[1] is SteamNetworkingIdentity sni)
					{
						identity = sni;
						return true;
					}
					return false;
				}

				FieldInfo? implField = cur.GetType().GetField("_impl", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
				cur = implField?.GetValue(cur);
			}
		}
		catch
		{
		}
		return false;
	}

	public IGameSession? GetActiveSession()
	{
		if (_sessionsService == null)
		{
			return null;
		}
		try
		{
			return _sessionsService.GetType().GetProperty("Session", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(_sessionsService) as IGameSession;
		}
		catch
		{
			return null;
		}
	}

	public IReadOnlyList<string> GetRecentEvents()
	{
		lock (_eventsLock)
		{
			return _recentEvents.ToList();
		}
	}

	public void RecordEvent(string message)
	{
		string text = $"[{DateTime.Now:HH:mm:ss}] {message}";
		lock (_eventsLock)
		{
			_recentEvents.Enqueue(text);
			while (_recentEvents.Count > 30)
			{
				_recentEvents.Dequeue();
			}
			_lastNetworkEvent = text;
		}
		_log("[NET-EVENT] " + message);
	}

	public void EnsureCoopDefaultsApplied()
	{
		GameFeatureConfig.MultiplayerEnabled = true;
		IGameSession activeSession = GetActiveSession();
		if (activeSession != _hookedSession)
		{
			if (_hookedSession != null)
			{
				SweepActiveSessions();
			}
			UnhookComms();
			_hookedSession = activeSession;
			if (activeSession != null)
			{
				CoopStabilityPatches.OnMetadataReady();
				_tuner.ApplySteamNetworkingTuning();
				HookComms(activeSession);
			}
		}
		if (activeSession is IHostedGameSession hostedGameSession)
		{
			if (hostedGameSession != _lastConfiguredHostedSession)
			{
				_lastConfiguredHostedSession = hostedGameSession;
				_autoPauseInitializedForSession = false;
				_userManuallyEnabledAutoPause = false;
				try
				{
					hostedGameSession.SetJoinableMaxPlayers(_config.MaxPlayers);
					JoinableSessionType parsedDefaultVisibility = _config.ParsedDefaultVisibility;
					if (parsedDefaultVisibility != JoinableSessionType.Private)
					{
						hostedGameSession.SetJoinableType(parsedDefaultVisibility);
						_currentVisibility = parsedDefaultVisibility;
					}
					else
					{
						_currentVisibility = ReadVisibility(hostedGameSession);
					}
					RecordEvent($"Host-Session aktiv (Max {_config.MaxPlayers}, Modus {_currentVisibility}, Timeout {_config.NetworkTimeoutSeconds}s)");
				}
				catch (Exception ex)
				{
					_log("Warning configuring hosted session: " + ex.Message);
				}
			}
			if (_config.DisableAutoPauseInCoop && !_userManuallyEnabledAutoPause && TryGetAutoPauseWhenInMenu() != false && TrySetAutoPauseWhenInMenu(enabled: false) && !_autoPauseInitializedForSession)
			{
				_autoPauseInitializedForSession = true;
				_log("Disabled PauseWhenInMenu for hosted co-op session (prevents Steam timeouts).");
			}
		}
		else if (activeSession == null)
		{
			_lastConfiguredHostedSession = null;
			_autoPauseInitializedForSession = false;
			_userManuallyEnabledAutoPause = false;
		}
	}

	private void HookComms(IGameSession session)
	{
		try
		{
			IPeerToPeerSession communication = session.Communication;
			if (communication != null)
			{
				_hookedComms = communication;
				communication.ConnectionRequested += OnConnectionRequested;
				communication.PeerConnectionFailed += OnPeerConnectionFailed;
				_log("Subscribed to IPeerToPeerSession events (" + communication.GetType().Name + ").");
			}
		}
		catch (Exception ex)
		{
			_log("Warning hooking IPeerToPeerSession events: " + ex.Message);
		}
	}

	private void UnhookComms()
	{
		if (_hookedComms == null)
		{
			return;
		}
		try
		{
			_hookedComms.ConnectionRequested -= OnConnectionRequested;
			_hookedComms.PeerConnectionFailed -= OnPeerConnectionFailed;
		}
		catch
		{
		}
		finally
		{
			_hookedComms = null;
		}
	}

	private void OnConnectionRequested(GameServiceUser peer)
	{
		RecordEvent($"Verbindungsanfrage von {peer}");
		_friendMarkers.TriggerSyncNow();
	}

	private void OnPeerConnectionFailed(GameServiceUser peer, ConnectionFailureReason reason)
	{
		string value = ((reason == ConnectionFailureReason.TimedOut) ? " (Timeout! Host-Pause oder Netzwerk-Hänger)" : string.Empty);
		RecordEvent($"Verbindung getrennt ({peer}): {reason}{value}");
	}

	public LobbySnapshot CaptureSnapshot()
	{
		EnsureCoopDefaultsApplied();
		IGameSession activeSession = GetActiveSession();
		if (activeSession == null)
		{
			return new LobbySnapshot(HasSession: false, IsHost: false, IsLobby: false, string.Empty, _currentVisibility, 0, _config.MaxPlayers, Array.Empty<LobbyPlayerEntry>(), CSteamID.Nil, TryGetAutoPauseWhenInMenu() ?? true, _friendMarkers.Enabled, _lastNetworkEvent);
		}
		bool isHost = activeSession is IHostedGameSession;
		string joinCode = string.Empty;
		try
		{
			SessionJoinCode? joinCode2 = activeSession.JoinCode;
			if (joinCode2.HasValue)
			{
				joinCode = joinCode2.Value.ToDisplayString();
			}
		}
		catch
		{
		}
		if (activeSession is IHostedGameSession hosted)
		{
			_currentVisibility = ReadVisibility(hosted);
		}
		CSteamID cSteamID = TryGetLobbyId(activeSession);
		int currentPlayers = 1;
		int maxPlayers = _config.MaxPlayers;
		List<LobbyPlayerEntry> list = new List<LobbyPlayerEntry>();
		if (cSteamID != CSteamID.Nil && cSteamID.IsValid())
		{
			try
			{
				int lobbyMemberLimit = SteamMatchmaking.GetLobbyMemberLimit(cSteamID);
				if (lobbyMemberLimit > 0)
				{
					maxPlayers = lobbyMemberLimit;
				}
				int numLobbyMembers = SteamMatchmaking.GetNumLobbyMembers(cSteamID);
				if (numLobbyMembers > 0)
				{
					currentPlayers = numLobbyMembers;
					CSteamID steamID = SteamUser.GetSteamID();
					CSteamID lobbyOwner = SteamMatchmaking.GetLobbyOwner(cSteamID);
					for (int i = 0; i < numLobbyMembers; i++)
					{
						CSteamID lobbyMemberByIndex = SteamMatchmaking.GetLobbyMemberByIndex(cSteamID, i);
						bool flag = lobbyMemberByIndex == steamID;
						bool flag2 = lobbyMemberByIndex == lobbyOwner;
						string text = (flag ? SteamFriends.GetPersonaName() : SteamFriends.GetFriendPersonaName(lobbyMemberByIndex));
						if (string.IsNullOrWhiteSpace(text))
						{
							text = $"Steam#{lobbyMemberByIndex.m_SteamID % 10000}";
						}
						PeerNetworkMetrics peerNetworkMetrics = (flag ? null : CoopNetworkTuner.TryReadPeerMetrics(lobbyMemberByIndex));
						string text2 = (flag2 ? " (Host)" : string.Empty);
						if (peerNetworkMetrics != null)
						{
							int value = (int)Math.Round(peerNetworkMetrics.QualityLocal * 100f);
							text2 += $"  [{peerNetworkMetrics.PingMs} ms, {value}%]";
						}
						list.Add(new LobbyPlayerEntry(text + text2, flag2, flag, peerNetworkMetrics));
					}
				}
			}
			catch (Exception ex)
			{
				_log("Warning reading Steam lobby members: " + ex.Message);
			}
		}
		return new LobbySnapshot(HasSession: true, isHost, activeSession.IsLobby, joinCode, _currentVisibility, currentPlayers, maxPlayers, list, cSteamID, TryGetAutoPauseWhenInMenu() ?? true, _friendMarkers.Enabled, _lastNetworkEvent);
	}

	public JoinableSessionType CycleVisibility()
	{
		if (!(GetActiveSession() is IHostedGameSession hostedGameSession))
		{
			return _currentVisibility;
		}
		JoinableSessionType joinableSessionType = _currentVisibility switch
		{
			JoinableSessionType.Hidden => JoinableSessionType.FriendsOnly, 
			JoinableSessionType.FriendsOnly => JoinableSessionType.Public, 
			_ => JoinableSessionType.Hidden, 
		};
		try
		{
			hostedGameSession.SetJoinableType(joinableSessionType);
			_currentVisibility = joinableSessionType;
			RecordEvent($"Lobby-Sichtbarkeit geändert: {joinableSessionType}");
		}
		catch (Exception ex)
		{
			_log($"Failed to set lobby visibility {joinableSessionType}: {ex.Message}");
		}
		return _currentVisibility;
	}

	public bool TryOpenSteamInviteDialog()
	{
		IGameSession activeSession = GetActiveSession();
		if (activeSession == null)
		{
			return false;
		}
		CSteamID cSteamID = TryGetLobbyId(activeSession);
		if (cSteamID == CSteamID.Nil || !cSteamID.IsValid())
		{
			return false;
		}
		try
		{
			SteamFriends.ActivateGameOverlayInviteDialog(cSteamID);
			_log($"Opened Steam invite overlay for lobby {cSteamID}.");
			return true;
		}
		catch (Exception ex)
		{
			_log("Failed to open Steam invite dialog: " + ex.Message);
			return false;
		}
	}

	public bool ToggleAutoPause()
	{
		bool flag = (_userManuallyEnabledAutoPause = TryGetAutoPauseWhenInMenu() != true);
		TrySetAutoPauseWhenInMenu(flag);
		RecordEvent(flag ? "ESC-Pause MANUELL aktiviert (Achtung: kann Freunde nach Timeout trennen!)" : "ESC-Pause deaktiviert (Empfohlen für Co-op)");
		return flag;
	}

	public string ExportDiagnosticReport()
	{
		LobbySnapshot snapshot = CaptureSnapshot();
		return _tuner.ExportDiagnosticReport(snapshot, GetRecentEvents());
	}

	public void SweepActiveSessions()
	{
		if (_coreScene == null)
			return;
		try
		{
			var sessions = new List<Keen.VRage.Core.Game.Systems.Session>();
			_coreScene.ForEach(delegate(Keen.VRage.Core.Game.Systems.Session s)
			{
				sessions.Add(s);
			});
			foreach (var s in sessions)
			{
				CoopStabilityPatches.SweepSessionCleanup(s, s);
			}
		}
		catch
		{
		}
	}

	public bool? TryGetAutoPauseWhenInMenu()
	{
		object obj = FindTickManagementComponent();
		if (obj == null)
		{
			return null;
		}
		try
		{
			FieldInfo field = obj.GetType().GetField("PauseWhenInMenu", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (field != null)
			{
				object value = field.GetValue(obj);
				if (value is bool)
				{
					return (bool)value;
				}
			}
		}
		catch
		{
		}
		return null;
	}

	public bool TrySetAutoPauseWhenInMenu(bool enabled)
	{
		object obj = FindTickManagementComponent();
		if (obj == null)
		{
			return false;
		}
		try
		{
			FieldInfo field = obj.GetType().GetField("PauseWhenInMenu", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (field != null)
			{
				field.SetValue(obj, enabled);
				if (!enabled)
				{
					obj.GetType().GetProperty("Pause", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(obj, false);
				}
				return true;
			}
		}
		catch (Exception ex)
		{
			_log("Warning setting PauseWhenInMenu: " + ex.Message);
		}
		return false;
	}

	private object? FindTickManagementComponent()
	{
		if (_coreScene == null)
		{
			return null;
		}
		try
		{
			IPause found = null;
			_coreScene.ForEach(delegate(IPause pause)
			{
				if (found == null)
				{
					found = pause;
				}
			});
			return found;
		}
		catch
		{
		}
		return null;
	}

	private JoinableSessionType ReadVisibility(IHostedGameSession hosted)
	{
		try
		{
			object obj = hosted.GetType().GetField("_joinableSessionType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(hosted);
			if (obj is JoinableSessionType)
			{
				return (JoinableSessionType)obj;
			}
		}
		catch
		{
		}
		return _currentVisibility;
	}

	private static CSteamID TryGetLobbyId(IGameSession session)
	{
		try
		{
			Type type = session.GetType();
			while (type != null)
			{
				PropertyInfo property = type.GetProperty("LobbyId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property != null)
				{
					object value = property.GetValue(session);
					if (value is CSteamID)
					{
						return (CSteamID)value;
					}
				}
				type = type.BaseType;
			}
		}
		catch
		{
		}
		return CSteamID.Nil;
	}
}

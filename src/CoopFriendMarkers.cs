using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation.GameSystems.ConnectedUsers;
using Keen.Game2.Simulation.GameSystems.Control;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.OWT;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Render;
using Keen.VRage.Core.Services;
using Keen.VRage.Core.Services.Data;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Steamworks;

namespace SE2CoopMod;

internal sealed class CoopFriendMarkers : IDisposable
{
	private const string MarkerIdentifierPrefix = "SE2Coop_Friend_";

	private const double MinMoveDistanceMeters = 0.75;

	private const double MinMoveDistanceMetersSq = MinMoveDistanceMeters * MinMoveDistanceMeters;

	private const double HeadOffsetMeters = 2.15;

	private static readonly ColorSRGB[] PlayerPalette = new ColorSRGB[6]
	{
		new ColorSRGB(76, 230, 255),
		new ColorSRGB(92, 255, 138),
		new ColorSRGB(255, 209, 92),
		new ColorSRGB(255, 122, 217),
		new ColorSRGB(148, 175, 255),
		new ColorSRGB(255, 152, 92)
	};

	private readonly CoopConfig _config;

	private readonly Action<string> _log;

	private GameCoreScene? _coreScene;

	private ISocialInteractionService? _socialService;

	private Timer? _pollTimer;

	private object? _lastServerScene;

	private int _syncInFlight;

	private int _disposed;

	private bool _enabled;

	private bool _loggedStartup;

	private int _lastTrackedCount = -1;

	private int _errorCount;

	public bool Enabled
	{
		get
		{
			return _enabled;
		}
		set
		{
			if (_enabled != value)
			{
				_enabled = value;
				_log("Friend HUD markers toggled: " + (_enabled ? "ON" : "OFF"));
				TriggerSyncNow();
			}
		}
	}

	public int TrackedFriendCount => Math.Max(0, _lastTrackedCount);

	public CoopFriendMarkers(CoopConfig config, Action<string> log)
	{
		_config = config;
		_log = log;
		_enabled = config.ShowFriendMarkers;
	}

	public void AttachCoreScene(GameCoreScene coreScene)
	{
		_coreScene = coreScene;
		StartTimerIfNeeded();
	}

	public void AttachEngine(Entity engine)
	{
		try
		{
			ImmutableArray<Component>.Enumerator enumerator = engine.Components.GetEnumerator();
			while (enumerator.MoveNext())
			{
				if (enumerator.Current is ISocialInteractionService socialInteractionService)
				{
					_socialService = socialInteractionService;
					_log("FriendMarkers attached to ISocialInteractionService (" + socialInteractionService.GetType().Name + ").");
					break;
				}
			}
		}
		catch (Exception ex)
		{
			_log("Warning attaching ISocialInteractionService: " + ex.Message);
		}
		StartTimerIfNeeded();
	}

	private void StartTimerIfNeeded()
	{
		if (_pollTimer == null && Volatile.Read(in _disposed) == 0)
		{
			int intervalMs = Math.Max(500, _config.FriendMarkerIntervalMs);
			_pollTimer = new Timer(delegate
			{
				TriggerSyncNow();
			}, null, TimeSpan.FromSeconds(2L), TimeSpan.FromMilliseconds(intervalMs));
		}
	}

	public void TriggerSyncNow()
	{
		if (Volatile.Read(in _disposed) != 0)
		{
			return;
		}
		GameCoreScene coreScene = _coreScene;
		if (coreScene == null)
		{
			return;
		}
		Entity gameServer = coreScene.GameServer;
		if (gameServer == null)
		{
			_lastTrackedCount = -1;
			_loggedStartup = false;
			_lastServerScene = null;
			Interlocked.Exchange(ref _syncInFlight, 0);
			return;
		}
		try
		{
			WorldSessionComponent worldSessionComponent = gameServer.TryGet<WorldSessionComponent>();
			Session session = worldSessionComponent?.OwnedSession;
			Scene serverScene = worldSessionComponent?.Scene;
			if (session == null || serverScene == null || session.IsUnloading)
			{
				return;
			}
			if (serverScene != _lastServerScene)
			{
				_lastServerScene = serverScene;
				_loggedStartup = false;
				_errorCount = 0;
				Interlocked.Exchange(ref _syncInFlight, 0);
			}
			if (Interlocked.CompareExchange(ref _syncInFlight, 1, 0) != 0)
			{
				return;
			}
			long gen = CoopStabilityPatches.CurrentSessionGeneration;
			serverScene.MoveToDCS<TransformsFinalized>().OnCompleted(delegate
			{
				try
				{
					if (Volatile.Read(in _disposed) == 0 &&
						!session.IsUnloading &&
						serverScene == _lastServerScene &&
						gen == CoopStabilityPatches.CurrentSessionGeneration)
					{
						SyncFriendMarkersOnServerThread(session);
					}
				}
				catch (Exception ex)
				{
					if (_errorCount < 5)
					{
						_errorCount++;
						_log($"FriendMarkers server sync error ({_errorCount}): {ex.Message}");
					}
				}
				finally
				{
					if (serverScene == _lastServerScene)
					{
						Interlocked.Exchange(ref _syncInFlight, 0);
					}
				}
			});
		}
		catch
		{
			Interlocked.Exchange(ref _syncInFlight, 0);
		}
	}

	private void SyncFriendMarkersOnServerThread(Session session)
	{
		IdentitiesSessionComponent identitiesSessionComponent = FindSessionComponent<IdentitiesSessionComponent>(session);
		IPerPlayerData perPlayerData = FindSessionComponent<IPerPlayerData>(session);
		if (identitiesSessionComponent == null || perPlayerData == null)
		{
			return;
		}
		Dictionary<GameServiceUser, string> connectedUserNames = BuildDisplayNameLookup(FindSessionComponent<ConnectedUsersSessionComponent>(session));
		List<IdentityId> list = new List<IdentityId>(4);
		foreach (IdentityId playerIdentityId in identitiesSessionComponent.GetPlayerIdentityIds())
		{
			if (!identitiesSessionComponent.IsNPC(playerIdentityId) && (identitiesSessionComponent.TryGetClientFromIdentity(playerIdentityId).HasValue || (long)playerIdentityId == (long)identitiesSessionComponent.LocalIdentity))
			{
				list.Add(playerIdentityId);
			}
		}
		if (list.Count == 0)
		{
			return;
		}
		if (!_enabled)
		{
			foreach (IdentityId item4 in list)
			{
				GPSMarkersServerData gPSMarkersServerData = TryGetGpsServerData(perPlayerData, item4);
				if (gPSMarkersServerData != null)
				{
					RemoveAllCoopMarkers(gPSMarkersServerData);
				}
			}
			_lastTrackedCount = 0;
			return;
		}
		Dictionary<long, Vector3D> dictionary = new Dictionary<long, Vector3D>();
		foreach (Entity item5 in session.GetEntitiesOfType<CharacterComponent>())
		{
			if (item5 == null)
			{
				continue;
			}
			IdentityId identityId = TryGetEntityOwner(item5);
			if ((long)identityId == 0L || identitiesSessionComponent.IsNPC(identityId))
			{
				continue;
			}
			try
			{
				WorldTransform worldTransform = item5.Data.GetWorldTransform();
				Vector3D vector3D = Quaternion.GetUp(worldTransform.Orientation);
				if (double.IsNaN(vector3D.X) || double.IsNaN(vector3D.Y) || double.IsNaN(vector3D.Z))
				{
					vector3D = Vector3D.Up;
				}
				Vector3D value = worldTransform.Position + vector3D * 2.15;
				if (!double.IsNaN(value.X) && !double.IsNaN(value.Y) && !double.IsNaN(value.Z))
				{
					dictionary[identityId] = value;
				}
			}
			catch
			{
			}
		}
		list.Sort((IdentityId a, IdentityId b) => ((long)a).CompareTo(b));
		List<(IdentityId, string, Vector3D, ColorSRGB, string)> list2 = new List<(IdentityId, string, Vector3D, ColorSRGB, string)>(list.Count);
		for (int num = 0; num < list.Count; num++)
		{
			IdentityId identityId2 = list[num];
			if (!dictionary.TryGetValue(identityId2, out var value2))
			{
				// Fallback/Enhancement: resolve position from ControlPerPlayerData (supports friends piloting cockpits/ships!)
				try
				{
					ControlPerPlayerData controlData = perPlayerData.GetPerPlayerData<ControlPerPlayerData>(identityId2);
					Entity? controlled = controlData?.LastControlledEntity;
					if (controlled != null && controlled.Scene != null)
					{
						WorldTransform ctrlTransform = controlled.Data.GetWorldTransform();
						Vector3D ctrlUp = Quaternion.GetUp(ctrlTransform.Orientation);
						if (double.IsNaN(ctrlUp.X) || double.IsNaN(ctrlUp.Y) || double.IsNaN(ctrlUp.Z))
						{
							ctrlUp = Vector3D.Up;
						}
						double yOff = (controlled.TryGet<CharacterComponent>() != null) ? 2.15 : 3.0;
						Vector3D ctrlPos = ctrlTransform.Position + ctrlUp * yOff;
						if (!double.IsNaN(ctrlPos.X) && !double.IsNaN(ctrlPos.Y) && !double.IsNaN(ctrlPos.Z))
						{
							value2 = ctrlPos;
							dictionary[identityId2] = ctrlPos;
							goto ResolvedPos;
						}
					}
				}
				catch
				{
				}
				continue;
			}
			ResolvedPos:
			string text = ResolvePlayerDisplayName(identityId2, num + 1, identitiesSessionComponent, perPlayerData, connectedUserNames);
			ColorSRGB item = PlayerPalette[num % PlayerPalette.Length];
			string item2 = "SE2Coop_Friend_" + (long)identityId2;
			list2.Add((identityId2, text, value2, item, item2));
			try
			{
				PlayerCharacterData perPlayerData2 = perPlayerData.GetPerPlayerData<PlayerCharacterData>(identityId2);
				if (perPlayerData2 != null && !string.IsNullOrWhiteSpace(text) && !string.Equals(perPlayerData2.PlayerName, text, StringComparison.Ordinal))
				{
					perPlayerData2.PlayerName = text;
				}
			}
			catch
			{
			}
		}
		GPSMarkersConfiguration gPSMarkersConfiguration = null;
		try
		{
			if (Singleton<DefinitionManager>.Instance != null && Singleton<DefinitionManager>.Instance.TryGetConfiguration<GPSMarkersConfiguration>(out var configuration))
			{
				gPSMarkersConfiguration = configuration;
			}
		}
		catch
		{
		}
		if (gPSMarkersConfiguration == null)
		{
			return;
		}
		GPSMarkerTypeDefinition gPSMarkerTypeDefinition = PickFullDisplayMarkerType(gPSMarkersConfiguration);
		if (gPSMarkerTypeDefinition == null)
		{
			return;
		}
		ResourceHandle<TextureAsset> defaultIcon = gPSMarkersConfiguration.DefaultIcon;
		if (!_loggedStartup)
		{
			_loggedStartup = true;
			_log($"FriendMarkers active on server session (MarkerType={gPSMarkerTypeDefinition.Name}, ConnectedPlayers={list.Count}).");
		}
		foreach (IdentityId item6 in list)
		{
			GPSMarkersServerData gPSMarkersServerData2 = TryGetGpsServerData(perPlayerData, item6);
			if (gPSMarkersServerData2 == null)
			{
				continue;
			}
			Dictionary<string, GPSMarker> dictionary2 = new Dictionary<string, GPSMarker>(StringComparer.Ordinal);
			List<GPSMarker> list3 = null;
			foreach (GPSMarker gPSMarker in gPSMarkersServerData2.GPSMarkers)
			{
				string identifier = gPSMarker.Identifier;
				if (identifier != null && identifier.StartsWith("SE2Coop_Friend_", StringComparison.Ordinal) && !dictionary2.TryAdd(identifier, gPSMarker))
				{
					if (list3 == null)
					{
						list3 = new List<GPSMarker>();
					}
					list3.Add(gPSMarker);
				}
			}
			if (list3 != null)
			{
				foreach (GPSMarker item7 in list3)
				{
					gPSMarkersServerData2.GPSMarkers.Remove(item7);
				}
			}
			HashSet<string> hashSet = new HashSet<string>(StringComparer.Ordinal);
			foreach (var item8 in list2)
			{
				if ((long)item8.Item1 == (long)item6)
				{
					continue;
				}
				hashSet.Add(item8.Item5);
				if (dictionary2.TryGetValue(item8.Item5, out var value3))
				{
					if (!string.Equals(value3.Name, item8.Item2, StringComparison.Ordinal))
					{
						value3.Name = item8.Item2;
					}
					Vector3D value4 = value3.Position;
					Vector3D value5 = item8.Item3;
					if (Vector3D.DistanceSquared(in value4, in value5) >= MinMoveDistanceMetersSq)
					{
						value3.Position = value5;
					}
					if (value3.Hidden)
					{
						value3.Hidden = false;
					}
					if (!value3.AlwaysShow)
					{
						value3.AlwaysShow = true;
					}
					if (!value3.ShowOnMap)
					{
						value3.ShowOnMap = true;
					}
				}
				else
				{
					GPSMarker item3 = new GPSMarker(gPSMarkerTypeDefinition, item8.Item2, _config.IsGerman ? "Co-op Mitspieler" : "Co-op Friend", item8.Item3, defaultIcon, item8.Item4, alwaysShow: true, hidden: false, removeWithEntity: false, item8.Item5);
					gPSMarkersServerData2.GPSMarkers.Add(item3);
					_log($"FriendMarkers: Added 3D HUD/Map marker '{item8.Item2}' for viewer Identity={(long)item6}.");
				}
			}
			foreach (KeyValuePair<string, GPSMarker> item9 in dictionary2)
			{
				if (!hashSet.Contains(item9.Key))
				{
					gPSMarkersServerData2.GPSMarkers.Remove(item9.Value);
				}
			}
		}
		int num2 = Math.Max(0, list2.Count - 1);
		if (num2 != _lastTrackedCount)
		{
			_lastTrackedCount = num2;
			_log($"FriendMarkers: Tracking {list2.Count} active players ({num2} friend markers per player).");
		}
	}

	private static GPSMarkerTypeDefinition? PickFullDisplayMarkerType(GPSMarkersConfiguration gpsConfig)
	{
		try
		{
			foreach (GPSMarkerTypeDefinition fullDisplayMarkerType in gpsConfig.FullDisplayMarkerTypes)
			{
				if (fullDisplayMarkerType != null)
				{
					return fullDisplayMarkerType;
				}
			}
		}
		catch
		{
		}
		return gpsConfig.PlayerMadeMarkerType;
	}

	private static Dictionary<GameServiceUser, string> BuildDisplayNameLookup(ConnectedUsersSessionComponent? connectedUsers)
	{
		Dictionary<GameServiceUser, string> dictionary = new Dictionary<GameServiceUser, string>();
		if (connectedUsers == null)
		{
			return dictionary;
		}
		try
		{
			if (connectedUsers.ConnectedUsers.TryGetResult(out ConnectedUsersListModel result) && result?.Users != null)
			{
				foreach (ConnectedUserModel user in result.Users)
				{
					if (user != null && user.GameServiceUser != GameServiceUser.Invalid && !string.IsNullOrWhiteSpace(user.DisplayName))
					{
						dictionary[user.GameServiceUser] = user.DisplayName.Trim();
					}
				}
			}
		}
		catch
		{
		}
		return dictionary;
	}

	private string ResolvePlayerDisplayName(IdentityId identity, int playerNumber, IdentitiesSessionComponent identities, IPerPlayerData perPlayerData, Dictionary<GameServiceUser, string> connectedUserNames)
	{
		GameServiceUser? gameServiceUser = null;
		try
		{
			gameServiceUser = identities.TryGetUserOf(identity);
		}
		catch
		{
		}
		if (gameServiceUser.HasValue && gameServiceUser.Value != GameServiceUser.Invalid)
		{
			if (connectedUserNames.TryGetValue(gameServiceUser.Value, out string value) && !string.IsNullOrWhiteSpace(value))
			{
				return value;
			}
			if (_socialService != null)
			{
				try
				{
					string displayName = _socialService.GetDisplayName(gameServiceUser.Value);
					if (!string.IsNullOrWhiteSpace(displayName))
					{
						return displayName.Trim();
					}
				}
				catch
				{
				}
			}
		}
		if ((long)identity == (long)identities.LocalIdentity)
		{
			try
			{
				string personaName = SteamFriends.GetPersonaName();
				if (!string.IsNullOrWhiteSpace(personaName))
				{
					return personaName.Trim();
				}
			}
			catch
			{
			}
		}
		try
		{
			PlayerCharacterData perPlayerData2 = perPlayerData.GetPerPlayerData<PlayerCharacterData>(identity);
			if (perPlayerData2 != null && !string.IsNullOrWhiteSpace(perPlayerData2.PlayerName) && !string.Equals(perPlayerData2.PlayerName, "Player", StringComparison.OrdinalIgnoreCase))
			{
				return perPlayerData2.PlayerName.Trim();
			}
		}
		catch
		{
		}
		if (_config.IsGerman)
		{
			return $"Spieler {playerNumber}";
		}
		return $"Player {playerNumber}";
	}

	private static IdentityId TryGetEntityOwner(Entity entity)
	{
		try
		{
			OwnershipComponent ownershipComponent = entity.TryGet<OwnershipComponent>();
			if (ownershipComponent != null)
			{
				return ownershipComponent.Owner;
			}
			ImmutableArray<Component>.Enumerator enumerator = entity.Components.GetEnumerator();
			while (enumerator.MoveNext())
			{
				if (enumerator.Current is IOwnerProvider { Owner: var owner })
				{
					return owner;
				}
			}
		}
		catch
		{
		}
		return default(IdentityId);
	}

	private static GPSMarkersServerData? TryGetGpsServerData(IPerPlayerData perPlayerData, IdentityId identity)
	{
		try
		{
			return perPlayerData.GetPerPlayerData<GPSMarkersServerData>(identity);
		}
		catch
		{
			return null;
		}
	}

	private static void RemoveAllCoopMarkers(GPSMarkersServerData viewerGps)
	{
		List<GPSMarker> list = null;
		foreach (GPSMarker gPSMarker in viewerGps.GPSMarkers)
		{
			if (gPSMarker.Identifier != null && gPSMarker.Identifier.StartsWith("SE2Coop_Friend_", StringComparison.Ordinal))
			{
				if (list == null)
				{
					list = new List<GPSMarker>();
				}
				list.Add(gPSMarker);
			}
		}
		if (list == null)
		{
			return;
		}
		foreach (GPSMarker item in list)
		{
			viewerGps.GPSMarkers.Remove(item);
		}
	}

	private static T? FindSessionComponent<T>(Session session) where T : class
	{
		try
		{
			Entity sessionComponents = session.SessionComponents;
			if (sessionComponents != null)
			{
				ImmutableArray<Component>.Enumerator enumerator = sessionComponents.Components.GetEnumerator();
				while (enumerator.MoveNext())
				{
					if (enumerator.Current is T result)
					{
						return result;
					}
				}
			}
		}
		catch
		{
		}
		return null;
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}
		try
		{
			_pollTimer?.Dispose();
			_pollTimer = null;
		}
		catch
		{
		}
	}
}

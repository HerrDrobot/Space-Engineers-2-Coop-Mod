using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.RuntimeSystems.CoreConfigurations;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Core.Project;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Diagnostics;
using Keen.VRage.UI.EngineComponents;
using Keen.VRage.UI.Screens;

namespace SE2CoopMod;

public sealed class CoopModPlugin : IPlugin, IDisposable
{
	private readonly PluginHost _host;

	private readonly string _pluginDirectory;

	private readonly string _logFilePath;

	private readonly CoopConfig _config;

	private readonly CoopNetworkTuner _tuner;

	private readonly CoopFriendMarkers _friendMarkers;

	private readonly CoopSessionBridge _bridge;

	private readonly CoopUpdater _updater;

	private readonly CoopUiOverlay _uiOverlay;

	private UIEngineComponent? _uiEngine;

	private Action<System.Collections.Generic.List<VRageProject>>? _beforeProjectsLoadedHandler;

	private readonly ConcurrentQueue<string> _logQueue = new();

	private readonly object _logFlushLock = new();

	private Timer? _logFlushTimer;

	private int _disposed;

	private const int MaxPendingLogLines = 4096;

	public CoopModPlugin(PluginHost host)
	{
		_host = host;
		_pluginDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
		_logFilePath = Path.Combine(_pluginDirectory, "SE2CoopMod.log");
		WriteLog($"=== SE2 Co-op Mod v{ModInfo.Version} initializing ===");
		_config = CoopConfig.LoadOrCreate(_pluginDirectory, WriteLog);
		GameFeatureConfig.MultiplayerEnabled = true;
		WriteLog($"GameFeatureConfig.MultiplayerEnabled = true (MaxPlayers={_config.MaxPlayers}, Role={_config.Role}, FriendMarkers={_config.ShowFriendMarkers}, CrashShield={_config.EnableCrashShield}, FixExitCrashes={_config.FixExitCrashes}, AutoCheckUpdates={_config.AutoCheckUpdates})");
		CoopStabilityPatches.Initialize(_config, WriteLog);
		_tuner = new CoopNetworkTuner(_config, _logFilePath, WriteLog);
		_friendMarkers = new CoopFriendMarkers(_config, WriteLog);
		_bridge = new CoopSessionBridge(_config, _tuner, _friendMarkers, WriteLog);
		_updater = new CoopUpdater(_config, _pluginDirectory, WriteLog);
		_uiOverlay = new CoopUiOverlay(_config, _bridge, _updater, WriteLog);
		FixedChildRefSerializer.Register(WriteLog);
		_beforeProjectsLoadedHandler = _ => CoopStabilityPatches.OnMetadataReady();
		_host.OnBeforeEngineInstantiated += OnBeforeEngineInstantiated;
		_host.OnBeforeProjectsLoaded += _beforeProjectsLoadedHandler;
		_logFlushTimer = new Timer(_ => FlushLogQueue(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
		_updater.StartBackgroundCheck();
	}

	private void OnBeforeEngineInstantiated(EngineBuilder engineBuilder)
	{
		try
		{
			CoopStabilityPatches.OnMetadataReady();
			GameFeatureConfig.MultiplayerEnabled = true;
			engineBuilder.Configure<GameCoreConfigurationObjectBuilder>().MaxPlayers = _config.MaxPlayers;
			WriteLog($"Configured GameCoreConfigurationObjectBuilder.MaxPlayers = {_config.MaxPlayers}");
			ConfigureReconnectTimeouts(engineBuilder);
			_bridge.AttachCoreScene(engineBuilder.SceneBuilder.UserObject);
			engineBuilder.EntityBuilder.OnEntityAllocatedCallback += OnEngineAllocated;
		}
		catch (Exception value)
		{
			WriteLog($"Error in OnBeforeEngineInstantiated: {value}");
		}
	}

	private void ConfigureReconnectTimeouts(EngineBuilder engineBuilder)
	{
		try
		{
			Type type = Type.GetType("Keen.Game2.CoreConfigurations.ReconnectCoreConfigurationObjectBuilder, SpaceEngineers2");
			if (type == null)
			{
				return;
			}
			MethodInfo methodInfo = typeof(EngineBuilder).GetMethods(BindingFlags.Instance | BindingFlags.Public).FirstOrDefault((MethodInfo m) => m.Name == "Configure" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
			if (!(methodInfo == null))
			{
				object obj = methodInfo.MakeGenericMethod(type).Invoke(engineBuilder, null);
				if (obj != null)
				{
					type.GetField("MaxAttempts")?.SetValue(obj, _config.ReconnectMaxAttempts);
					type.GetField("RetryDelaySeconds")?.SetValue(obj, TimeSpan.FromSeconds(3L));
					type.GetField("AttemptTimeoutSeconds")?.SetValue(obj, TimeSpan.FromSeconds((long)_config.ReconnectAttemptTimeoutSeconds));
					WriteLog($"Configured ReconnectCoreConfiguration: MaxAttempts={_config.ReconnectMaxAttempts}, RetryDelay=3s, AttemptTimeout={_config.ReconnectAttemptTimeoutSeconds}s");
				}
			}
		}
		catch (Exception ex)
		{
			WriteLog("Warning configuring ReconnectCoreConfiguration: " + ex.Message);
		}
	}

	private void OnEngineAllocated(Entity engine)
	{
		try
		{
			CoopStabilityPatches.OnMetadataReady();
			_tuner.ApplySteamNetworkingTuning();
			_bridge.AttachEngine(engine);
			ImmutableArray<Component>.Enumerator enumerator = engine.Components.GetEnumerator();
			while (enumerator.MoveNext())
			{
				if (enumerator.Current is UIEngineComponent uiEngine)
				{
					_uiEngine = uiEngine;
					_uiEngine.ScreenManager.OnScreenOpened += _uiOverlay.OnScreenOpened;
					_uiEngine.ScreenManager.OnScreenOpened += OnAnyScreenOpenedReserveLateMetadata;
					WriteLog("Subscribed to UIEngineComponent.ScreenManager.OnScreenOpened.");
					break;
				}
			}
			if (_uiEngine == null)
			{
				WriteLog("Warning: UIEngineComponent not found on engine entity; UI overlay inactive, core multiplayer still enabled.");
			}
		}
		catch (Exception value)
		{
			WriteLog($"Error in OnEngineAllocated: {value}");
		}
	}

	private void OnAnyScreenOpenedReserveLateMetadata(ScreenView _)
	{
		try
		{
			CoopStabilityPatches.EnsureFloraPhysicsDataTypesReserved();
			if (_uiEngine != null)
			{
				_uiEngine.ScreenManager.OnScreenOpened -= OnAnyScreenOpenedReserveLateMetadata;
			}
		}
		catch
		{
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}
		try
		{
			_host.OnBeforeEngineInstantiated -= OnBeforeEngineInstantiated;
			if (_beforeProjectsLoadedHandler != null)
			{
				_host.OnBeforeProjectsLoaded -= _beforeProjectsLoadedHandler;
				_beforeProjectsLoadedHandler = null;
			}
			if (_uiEngine != null)
			{
				_uiEngine.ScreenManager.OnScreenOpened -= _uiOverlay.OnScreenOpened;
				_uiEngine.ScreenManager.OnScreenOpened -= OnAnyScreenOpenedReserveLateMetadata;
				_uiEngine = null;
			}
			_bridge.SweepActiveSessions();
			_bridge.Dispose();
			_friendMarkers.Dispose();
			_updater.Dispose();
			CoopClientOreSync.ClearAll();
			if (_config.AutoExportDesktopReportOnExit || CoopStabilityPatches.CrashShieldCaughtCount > 0)
			{
				try
				{
					string reportPath = _bridge.ExportDiagnosticReport();
					WriteLog("Exported diagnostic report on exit: " + reportPath);
				}
				catch
				{
				}
			}
			WriteLog($"SE2 Co-op Mod v{ModInfo.Version} disposed cleanly (RuntimePatches={CoopStabilityPatches.RuntimePatchesApplied}, CrashShieldCaught={CoopStabilityPatches.CrashShieldCaughtCount}).");
			try
			{
				_logFlushTimer?.Dispose();
				_logFlushTimer = null;
			}
			catch
			{
			}
			FlushLogQueue();
		}
		catch
		{
		}
	}

	private void WriteLog(string message)
	{
		string text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [SE2CoopMod] {message}";
		try
		{
			Log.Default?.WriteLine(text);
		}
		catch
		{
		}
		if (_logQueue.Count < MaxPendingLogLines)
		{
			_logQueue.Enqueue(text);
		}
	}

	private void FlushLogQueue()
	{
		if (_logQueue.IsEmpty)
		{
			return;
		}
		lock (_logFlushLock)
		{
			if (_logQueue.IsEmpty)
			{
				return;
			}
			var sb = new StringBuilder(4096);
			int drained = 0;
			while (drained < 512 && _logQueue.TryDequeue(out string? line))
			{
				sb.AppendLine(line);
				drained++;
			}
			if (sb.Length > 0)
			{
				try
				{
					File.AppendAllText(_logFilePath, sb.ToString());
				}
				catch
				{
				}
			}
		}
	}
}

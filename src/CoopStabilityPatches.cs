using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Keen.Game2.Client.GameSystems.Colonization;
using Keen.Game2.Client.GameSystems.OreDetection;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.RuntimeSystems;
using Keen.Game2.Client.RuntimeSystems.Analytics.SessionComponents;
using Keen.Game2.Client.RuntimeSystems.Analytics.SessionComponents.Events;
using Keen.Game2.Client.UI.HUD.Toolbar.ToolbarState;
using Keen.Game2.Client.WorldObjects.Character;
using Keen.Game2.Client.WorldObjects.ColonizationMap;
using Keen.Game2.Client.WorldObjects.Tools.Voxels;
using Keen.Game2.Game.Networking;
using Keen.Game2.Simulation.GameSystems.Colonization;
using Keen.Game2.Simulation.GameSystems.Discoveries;
using Keen.Game2.Simulation.GameSystems.FastTravel;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.GameSystems.Toolbars;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Analytics;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.OWT;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Platform.CrashReporting;
using Keen.VRage.Core.Services.Data;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.Core.Services.Networking;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Collections;
using Keen.VRage.Library.Diagnostics;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Reflection;
using Keen.VRage.Library.Serialization;
using Keen.VRage.Library.Serialization.Binary;
using Keen.VRage.Library.Serialization.Binary.TypeModel;
using Keen.VRage.Library.Threading;
using Keen.VRage.Library.UI;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer;
using Keen.VRage.Multiplayer.Replications;
using Keen.VRage.Multiplayer.Sessions;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Components;
using Keen.VRage.Voxels.Components;
using Steamworks;

namespace SE2CoopMod;

/// <summary>
/// Runtime stability patches for Space Engineers 2 Co-op (up to 4 players):
/// 1) Fixes exit crashes (OutOfProcessReplicationTracker leak, [NoSerialize] ObservableObject type name errors,
///    InProcessCommunicationBatch pool leaks, benign LogDiagnosticWatcher shutdown assertions).
/// 2) CrashShield for remote clients (ProcessReplicationDestruction, CollectPairedSubtree, RemovePendingPairings,
///    ReplayContext.RemoveObjectPairing).
/// </summary>
public static class CoopStabilityPatches
{
    private static Action<string> _log = _ => { };
    private static CoopConfig _config = new();
    private static bool _corePatchesInstalled;
    private static bool _mpPatchesInstalled;
    private static bool _steamSendPatched;
    private static bool _gnsPatchesInstalled;
    private static bool _mapPatchesInstalled;
    private static bool _analyticsPatchesInstalled;
    private static bool _physicsPatchesInstalled;
    private static bool _havokPatchesInstalled;
    private static bool _floraSyncPatchInstalled;
    private static bool _mainMenuJoinCodePatchesInstalled;
    private static bool _toolbarAndTransportPatchesInstalled;
    private static bool _typeRegistryPatched;
    private static bool _internNamePatched;
    private static bool _logFilterInstalled;

    private static long _crashShieldCaughtCount;
    private static long _lastShieldLogTicks;

    // RuntimeTypeModel.InternTypeName caches
    private static Func<RuntimeTypeModel, Type, (bool Found, NameIndex Index)>? _rtmTryGetNameIndexFunc;
    private static FieldInfo? _rtmTypeNamesField;
    private static FieldInfo? _rtmTypeNameIndexField;
    private static FieldInfo? _rtmMaxGenericField;

    // GameServerNetworkingComponent & SteamPeerToPeerSession caches (for crash-rejoin fix)
    private static FieldInfo? _gnsValidatedPeersField;
    private static FieldInfo? _gnsPendingPeersField;
    private static FieldInfo? _gnsPendingCloseField;
    private static FieldInfo? _gnsCommsField;
    private static FieldInfo? _gnsVersionField;
    private static FieldInfo? _gnsOnConnectedField;
    private static MethodInfo? _gnsForgetPeerMethod;
    private static MethodInfo? _gnsRejectPeerMethod;
    private static MethodInfo? _gnsSendServerHelloMethod;

    private static FieldInfo? _steamP2PIsDisposedField;
    private static FieldInfo? _steamP2PIsServerField;
    private static FieldInfo? _steamP2PPeersField;
    private static FieldInfo? _steamP2PNetCompField;
    private static Func<object, GameServiceUser, (bool Ok, SteamNetworkingIdentity Id)>? _steamTryGetIdFunc;
    private static Action<object, GameServiceUser, int>? _steamNotifyDroppedFunc;
    private delegate EResult NativeSteamSendDelegate(IntPtr instancePtr, ref SteamNetworkingIdentity identityRemote, IntPtr pubData, uint cubData, int nSendFlags, int nRemoteChannel);
    private static NativeSteamSendDelegate? _nativeSteamSend;
    private static Func<IntPtr>? _getSteamNetworkingMessagesPtr;

    // Colonization / Discoveries / PerPlayerData caches (for M-Map crash fix)
    private static FieldInfo? _colProgModelField;
    private static FieldInfo? _colProgModelLoadedField;
    private static FieldInfo? _colProgSectorsField;
    private static long _lastProgressRetryTicks;
    private static readonly Dictionary<Type, object> _fallbackPerPlayerData = new();
    private static ColonizationProgressModel? _fallbackProgressModel;
    private static readonly SectorStageDefinition _fallbackStageDef = new();
    private static PropertyInfo? _sectorModelIdProp;
    private static int _syncProgressInFlight;

    // AnalyticsSessionComponent CrashShield caches
    private static FieldInfo? _analyticsWorldStartField;
    private static FieldInfo? _analyticsManagerField;
    private static FieldInfo? _analyticsSectorsField;
    private static FieldInfo? _analyticsColProgField;
    private static FieldInfo? _analyticsFastTravelField;
    private static FieldInfo? _analyticsPlayersField;
    private static FieldInfo? _analyticsCharLifeField;
    private static MethodInfo? _analyticsGenMetaMethod;

    // RigidBodyComponent.Destroy & CharacterPhysicsComponent.Destroy CrashShield caches (prevents Disconnect/Quit DestroyBody NRE)
    private static FieldInfo? _rbInitializedField;
    private static FieldInfo? _rbPhysicsField;
    private static FieldInfo? _charConstraintField;
    private static FieldInfo? _charStateMachineField;

    // MainMenuComponent.JoinViaCode safe wrapper caches (fixes uncaught async void exceptions & stale duplicate Steam lobbies)
    private static FieldInfo? _mainMenuGameSessionsField;
    private static FieldInfo? _mainMenuGameAppField;
    private static FieldInfo? _mainMenuDestroyedField;
    private static ConstructorInfo? _steamLobbyIdCtor;
    private static int _joinViaCodeInFlight;

    private static FieldInfo? _ppdDataField;
    private static FieldInfo? _ppdWhenRepField;
    private static PropertyInfo? _ppdDataListProp;
    private static FieldInfo? _ppdDataListField;
    private static PropertyInfo? _ppdEntryIdProp;
    private static FieldInfo? _ppdEntryIdField;
    private static PropertyInfo? _ppdEntryMapProp;
    private static FieldInfo? _ppdEntryMapField;
    private static PropertyInfo? _ppdEntryDataProp;
    private static FieldInfo? _ppdEntryDataField;
    private static readonly Dictionary<Type, Func<object, IdentityId, object?>> _typedPerPlayerDispatch = new();

    // Server & Client PlayerToolbar caches (first-join toolbar population + resync)
    private static Action<object, Type, IdentityId>? _ppdSrvGetPerIdentityData;
    private static PropertyInfo? _sessionCompSessionProp;
    private static FieldInfo? _tbSrvConfigField;
    private static FieldInfo? _tbSrvPpdField;
    private static MethodInfo? _tbSrvRemoveLockedMethod;
    private static FieldInfo? _tbCliDataField;
    private static FieldInfo? _tbCliTilesField;
    private static MethodInfo? _tbCliSyncTilesMethod;
    private static readonly ConditionalWeakTable<object, object> _hookedToolbarDataObjs = new();

    // OutOfProcessPeerTransport pairing-spam suppression & unreplicated-signal pre-filter caches
    private static Type? _oopServerTransportType;
    private static Func<object, object, bool>? _oopServerIsReplicatedFunc;
    private static PropertyInfo? _oopSessionCompProp;
    private static FieldInfo? _oopSessionCompField;
    private static FieldInfo? _oopNetIdMapperField;
    private static Func<object, object, bool>? _mapperHasIdOrRetiredFunc;
    private static FieldInfo? _oopPipelineField;
    private static MethodInfo? _oopGetOutboundFrameMethod;
    private static FieldInfo? _oopFrameSignalsField;
    private static FieldInfo? _recSignalArgsField;
    private static FieldInfo? _recArgObjField;
    private static FieldInfo? _recArgEntityWrapField;
    private static FieldInfo? _entityWrapEntityField;
    private static Action<object, object>? _oopEnqueueSignalAction;
    private static Func<object, IPeerToPeerSession?>? _oopCompGetCommFunc;
    private static Action<object>? _oopCompOverrideReplayAction;
    private static Func<object, GameServiceUser, object?>? _oopCompTryGetTransportFunc;
    private static Func<object, Stream, SerializationContext>? _oopCreateDeserializeCtxFunc;
    private static Action<object, object>? _oopDispatchChunkAction;
    private static long _suppressedPairingErrorsCount;
    private static long _lastPairingSummaryTicks;
    private static long _filteredServerSignalsCount;
    private static long _lastFilteredSignalSummaryTicks;
    [ThreadStatic]
    private static List<object>? _oopDecodedChunksScratch;

    // OreDetection & MapClient caches
    private static FieldInfo? _oreDetLocalCharField;
    private static FieldInfo? _colMapDiscDataField;
    private static FieldInfo? _colMapGpsDataField;
    private static readonly HashSet<string> _loggedOnceKeys = new();

    public static int CrashShieldCaughtCount => (int)Interlocked.Read(ref _crashShieldCaughtCount);
    public static int RuntimePatchesApplied { get; private set; }

    // Cached delegates for TypeSerializer.CanTypeNameBeSerialized fix (resolved lazily, never touches MetadataManager prematurely!)
    private static Type? _iObservedCollectionType;
    private static Func<Type, bool>? _hasSerializableMetadataFunc;
    private static PropertyInfo? _csiInstProp;
    private static object? _customSerializerIndexerInst;
    private static Func<object, Type, bool>? _csiIsSerializableFunc;

    // Cached reflection handles for OutOfProcessServerPeerTransport
    private static FieldInfo? _srvTrackerField;
    private static FieldInfo? _srvBatchesField;

    // Cached reflection handles for OutOfProcessClientPeerTransport
    private static PropertyInfo? _cliProp;
    private static MethodInfo? _deferConfirmMethod;
    private static MethodInfo? _skipWaitMethod;
    private static PropertyInfo? _cliNetMapperProp;
    private static MethodInfo? _mapperTryGetObjMethod;
    private static MethodInfo? _mapperRemoveObjMethod;
    private static MethodInfo? _cliGetHandlerOpenMethod;
    private static Type? _iReplicationHandlerOpenType;
    private static readonly Dictionary<(Type HandlerType, Type ObjType), Func<object, Array, Keen.VRage.Library.Threading.Task>> _destroyHandlerCallers = new();
    private static readonly Dictionary<Type, Action<object, object>> _typedDestructionDispatch = new();
    private static PropertyInfo? _hierarchyChildrenProp;

    // Cached reflection handles for LegacyClientSessionComponent & ReplayContext
    private static FieldInfo? _inProcRepContextField; // InProcessReplicationSessionComponent._context
    private static PropertyInfo? _repCtxReplayProp;
    private static MethodInfo? _replayHasLocalMethod;
    private static MethodInfo? _replayTranslateMethod;
    private static MethodInfo? _replayRemovePairingMethod;
    private static FieldInfo? _legacyPairingsToRemoveField;
    private static FieldInfo? _replayLocalToRemoteField;
    private static FieldInfo? _replayRemoteToLocalField;
    private static PropertyInfo? _remoteRefObjProp;
    private static FieldInfo? _remoteRefObjField;
    private static PropertyInfo? _localRefObjProp;
    private static FieldInfo? _localRefObjField;

    // Cached reflection handles for InProcessPeerTransportSessionComponent & InProcessClientPeerTransportSessionComponent
    private static FieldInfo? _inProcStoriesInFlightField;
    private static FieldInfo? _inProcPendingRemoteBatchesField;
    private static FieldInfo? _inProcLockField;
    private static FieldInfo? _inProcPendingBatchField;
    private static MethodInfo? _inProcBatchReturnMethod;
    private static FieldInfo? _inProcClientBufferedDispatcherField;
    private static FieldInfo? _bufferedDispatcherMapField;

    // Cached reflection handles for LogDiagnosticWatcher
    private static FieldInfo? _diagLogWatcherField;
    private static FieldInfo? _watcherFirstReportedField;
    private static FieldInfo? _reportedMsgTextField;

    [ThreadStatic]
    private static HashSet<Entity>? _subtreeVisited;

    public static void Initialize(CoopConfig config, Action<string> log)
    {
        _config = config;
        _log = log;

        TryInstallLogWatcherFilter();
        TryRegisterNonSerializedReplicationTypes();
        InstallMultiplayerDetours();
        InstallGameplayAndRejoinDetours();
    }

    public static void OnMetadataReady()
    {
        TryInstallLogWatcherFilter();
        TryRegisterNonSerializedReplicationTypes();
        InstallMultiplayerDetours();
        InstallGameplayAndRejoinDetours();
    }

    public static void TryRegisterNonSerializedReplicationTypes()
    {
        if (!_config.FixExitCrashes || _typeRegistryPatched)
            return;

        try
        {
            Assembly libAsm = typeof(SerializationHelper).Assembly;
            Assembly mpAsm = typeof(ObservableObjectReplicationClientSessionComponent).Assembly;

            Type? typeSerializerType = libAsm.GetType("Keen.VRage.Library.Serialization.Serializers.TypeSerializer", false);
            Type? csiType = libAsm.GetType("Keen.VRage.Library.Serialization.CustomSerializerIndexer", false);
            if (typeSerializerType == null || csiType == null)
                return;

            _iObservedCollectionType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.IObservedCollection", false);

            MethodInfo? hasMetaMethod = typeof(SerializationHelper).GetMethod("HasSerializableMetadata", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
            if (hasMetaMethod != null)
            {
                _hasSerializableMetadataFunc = hasMetaMethod.CreateDelegate<Func<Type, bool>>();
            }

            MethodInfo? isSerMethod = csiType.GetMethod("IsSerializable", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Type) }, null);
            Type baseIndexerType = typeof(MetadataIndexerBase<>).MakeGenericType(csiType);
            _csiInstProp = baseIndexerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            if (isSerMethod != null)
            {
                var dm = new DynamicMethod(
                    "SE2Coop_CsiIsSerializable",
                    typeof(bool),
                    new[] { typeof(object), typeof(Type) },
                    typeof(CoopStabilityPatches).Module,
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, csiType);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, isSerMethod);
                il.Emit(OpCodes.Ret);
                _csiIsSerializableFunc = dm.CreateDelegate<Func<object, Type, bool>>();
            }

            MethodInfo? canSerMethod = typeSerializerType.GetMethod("CanTypeNameBeSerialized", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
            MethodInfo? canSerRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourCanTypeNameBeSerialized), BindingFlags.NonPublic | BindingFlags.Static);
            if (canSerMethod != null && canSerRepl != null &&
                CoopDetour.PatchMethod(canSerMethod, canSerRepl, "TypeSerializer.CanTypeNameBeSerialized", _log))
            {
                _typeRegistryPatched = true;
                RuntimePatchesApplied++;
                _log("[PATCH-OK] Patched TypeSerializer.CanTypeNameBeSerialized for ObservableObject & IObservedCollection.");
            }

            if (!_internNamePatched)
            {
                Type rtmType = typeof(RuntimeTypeModel);
                _rtmTypeNamesField = rtmType.GetField("_typeNames", BindingFlags.NonPublic | BindingFlags.Instance);
                _rtmTypeNameIndexField = rtmType.GetField("_typeNameIndex", BindingFlags.NonPublic | BindingFlags.Instance);
                _rtmMaxGenericField = rtmType.GetField("_maxGenericTypeParameters", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? tryGetMethod = rtmType.GetMethod("TryGetNameIndex", BindingFlags.NonPublic | BindingFlags.Instance);
                if (tryGetMethod != null)
                {
                    _rtmTryGetNameIndexFunc = (modelObj, t) =>
                    {
                        object?[] args = new object?[] { t, default(NameIndex) };
                        bool ok = tryGetMethod.Invoke(modelObj, args) is true;
                        NameIndex idx = ok && args[1] is NameIndex ni ? ni : default;
                        return (ok, idx);
                    };
                }
                MethodInfo? internMethod = rtmType.GetMethod("InternTypeName", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Type) }, null);
                MethodInfo? internRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourRuntimeTypeModelInternTypeName), BindingFlags.NonPublic | BindingFlags.Static);
                if (_rtmTryGetNameIndexFunc != null && _rtmTypeNamesField != null && _rtmTypeNameIndexField != null && internMethod != null && internRepl != null &&
                    CoopDetour.PatchMethod(internMethod, internRepl, "RuntimeTypeModel.InternTypeName", _log))
                {
                    _internNamePatched = true;
                    RuntimePatchesApplied++;
                }
            }
        }
        catch (Exception ex)
        {
            _log("[PATCH-DEFER] TypeSerializer patch not ready yet: " + ex.Message);
        }
    }

    private static NameIndex DetourRuntimeTypeModelInternTypeName(object self, Type type)
    {
        RuntimeTypeModel model = (RuntimeTypeModel)self;
        if (_rtmTryGetNameIndexFunc != null)
        {
            var (found, existing) = _rtmTryGetNameIndexFunc(model, type);
            if (found)
                return existing;
        }

        var typeNameIndex = (Dictionary<Type, NameIndex>?)_rtmTypeNameIndexField?.GetValue(self);
        var typeNames = (List<Type>?)_rtmTypeNamesField?.GetValue(self);

        if (!DetourCanTypeNameBeSerialized(type))
        {
            Log.Default?.Error($"Type {type}  is not serializable");
        }

        if (typeNames == null || typeNameIndex == null)
            return default;

        NameIndex nameIndex = new NameIndex(typeNames.Count + 512);
        typeNames.Add(type);
        typeNameIndex[type] = nameIndex;

        if (type.IsArray)
        {
            Type? elemType = type.GetElementType();
            if (elemType != null)
                DetourRuntimeTypeModelInternTypeName(self, elemType);
        }
        else if (type.IsConstructedGenericType)
        {
            DetourRuntimeTypeModelInternTypeName(self, type.GetGenericTypeDefinition());
            Type[] genArgs = type.GetGenericArguments();
            for (int i = 0; i < genArgs.Length; i++)
            {
                DetourRuntimeTypeModelInternTypeName(self, genArgs[i]);
            }
            if (_rtmMaxGenericField != null)
            {
                int curMax = (int)(_rtmMaxGenericField.GetValue(self) ?? 0);
                if (genArgs.Length > curMax)
                    _rtmMaxGenericField.SetValue(self, genArgs.Length);
            }
        }

        return nameIndex;
    }

    private static object? GetCustomSerializerIndexer()
    {
        if (_customSerializerIndexerInst != null)
            return _customSerializerIndexerInst;
        try
        {
            _customSerializerIndexerInst = _csiInstProp?.GetValue(null);
        }
        catch
        {
        }
        return _customSerializerIndexerInst;
    }

    private static bool DetourCanTypeNameBeSerialized(Type? type)
    {
        if (type == null)
            return false;

        if (type == typeof(ObservableObject) || (_iObservedCollectionType != null && type == _iObservedCollectionType))
            return true;

        try
        {
            if (_hasSerializableMetadataFunc != null && _hasSerializableMetadataFunc(type))
                return true;

            if (typeof(ISerializable).IsAssignableFrom(type))
                return true;

            object? csi = GetCustomSerializerIndexer();
            if (csi != null && _csiIsSerializableFunc != null && _csiIsSerializableFunc(csi, type))
                return true;

            if (type.IsConstructedGenericType)
            {
                Type genericDef = type.GetGenericTypeDefinition();
                bool defOk = (_hasSerializableMetadataFunc != null && _hasSerializableMetadataFunc(genericDef))
                             || typeof(ISerializable).IsAssignableFrom(genericDef)
                             || (csi != null && _csiIsSerializableFunc != null && _csiIsSerializableFunc(csi, genericDef));
                if (defOk)
                {
                    foreach (Type arg in type.GetGenericArguments())
                    {
                        if (!DetourCanTypeNameBeSerialized(arg))
                            return false;
                    }
                    return true;
                }
            }

            if (type.IsArray)
            {
                return DetourCanTypeNameBeSerialized(type.GetElementType());
            }
        }
        catch
        {
        }

        return false;
    }

    public static void TryInstallLogWatcherFilter()
    {
        if (!_config.FixExitCrashes || _logFilterInstalled)
            return;

        try
        {
            DiagnosticReporter? reporter = Singleton<DiagnosticReporter>.Instance;
            if (reporter == null)
                return;

            _diagLogWatcherField ??= typeof(DiagnosticReporter).GetField("_logWatcher", BindingFlags.NonPublic | BindingFlags.Instance);
            object? watcher = _diagLogWatcherField?.GetValue(reporter);
            if (watcher == null)
                return; // DiagnosticReporter.Activate() hasn't run yet; avoid Assert.NotNull(_logWatcher)

            _watcherFirstReportedField ??= watcher.GetType().GetField("_firstReportedLogMessage", BindingFlags.NonPublic | BindingFlags.Instance);

            LogWatcherFilter? prevFilter = reporter.Filter;
            reporter.Filter = (severity, message) =>
            {
                if (IsBenignKnownWarning(severity, message))
                    return false;

                return prevFilter == null || prevFilter(severity, message);
            };

            _logFilterInstalled = true;
            RuntimePatchesApplied++;
            _log("[PATCH-OK] Installed DiagnosticReporter LogWatcherFilter for benign transport warnings.");
        }
        catch (Exception ex)
        {
            _log("[PATCH-DEFER] DiagnosticReporter filter not ready yet: " + ex.Message);
        }
    }

    private static bool IsBenignKnownWarning(LogSeverity severity, string? message)
    {
        if (string.IsNullOrEmpty(message))
            return false;

        if (message.Contains("Transport unit failed network pairing", StringComparison.Ordinal))
            return true;

        if (message.Contains("is not serializable", StringComparison.Ordinal) &&
            (message.Contains("ObservableObject", StringComparison.Ordinal) ||
             message.Contains("IObservedCollection", StringComparison.Ordinal)))
            return true;

        if (severity == LogSeverity.Warning &&
            (message.Contains("SteamNetworking", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("SendMessageToConnection", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("k_EResult", StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    public static void ScrubBenignDiagnosticReportOnExit()
    {
        if (!_config.FixExitCrashes)
            return;

        try
        {
            DiagnosticReporter? reporter = Singleton<DiagnosticReporter>.Instance;
            if (reporter == null)
                return;

            _diagLogWatcherField ??= typeof(DiagnosticReporter).GetField("_logWatcher", BindingFlags.NonPublic | BindingFlags.Instance);
            object? watcher = _diagLogWatcherField?.GetValue(reporter);
            if (watcher == null)
                return;

            _watcherFirstReportedField ??= watcher.GetType().GetField("_firstReportedLogMessage", BindingFlags.NonPublic | BindingFlags.Instance);
            object? firstMsg = _watcherFirstReportedField?.GetValue(watcher);
            if (firstMsg == null)
                return;

            _reportedMsgTextField ??= firstMsg.GetType().GetField("<Message>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
            string? text = _reportedMsgTextField?.GetValue(firstMsg) as string;

            if (text != null && IsBenignKnownWarning(LogSeverity.Error, text))
            {
                _watcherFirstReportedField?.SetValue(watcher, null);
                _log("[PATCH-OK] Scrubbed benign diagnostic report message before shutdown: " + text);
            }
        }
        catch
        {
        }
    }

    public static void InstallMultiplayerDetours()
    {
        if (_mpPatchesInstalled)
            return;

        try
        {
            Assembly mpAsm = typeof(ObservableObjectReplicationClientSessionComponent).Assembly;

            // 1. OutOfProcessServerPeerTransport.AbortPendingObjectReplications (fix _tracker leak on disconnect/exit)
            if (_config.FixExitCrashes && !_corePatchesInstalled)
            {
                Type? srvTransportType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Server.OutOfProcessServerPeerTransport", false);
                if (srvTransportType != null)
                {
                    _srvTrackerField = srvTransportType.GetField("_tracker", BindingFlags.NonPublic | BindingFlags.Instance);
                    _srvBatchesField = srvTransportType.GetField("_batchesInProgress", BindingFlags.NonPublic | BindingFlags.Instance);

                    MethodInfo? abortMethod = srvTransportType.GetMethod("AbortPendingObjectReplications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    MethodInfo? repl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourServerAbortPendingObjectReplications), BindingFlags.NonPublic | BindingFlags.Static);
                    if (abortMethod != null && repl != null && CoopDetour.PatchMethod(abortMethod, repl, "OutOfProcessServerPeerTransport.AbortPendingObjectReplications", _log))
                    {
                        RuntimePatchesApplied++;
                    }
                }

                // 2. InProcessPeerTransportSessionComponent.AbortPendingObjectReplications (drain _bufferedCommsDispatcher to fix 14 lost InProcessCommunicationBatch leak)
                Type? inProcBase = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.InProcess.InProcessPeerTransportSessionComponent", false);
                Type? inProcCli = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.InProcess.InProcessClientPeerTransportSessionComponent", false);
                Type? inProcBatchType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.InProcess.InProcessCommunicationBatch", false);
                if (inProcBase != null && inProcCli != null && inProcBatchType != null)
                {
                    _inProcStoriesInFlightField = inProcBase.GetField("_storiesInFlight", BindingFlags.NonPublic | BindingFlags.Instance);
                    _inProcPendingRemoteBatchesField = inProcBase.GetField("_pendingRemoteBatches", BindingFlags.NonPublic | BindingFlags.Instance);
                    _inProcLockField = inProcBase.GetField("_queueLock", BindingFlags.NonPublic | BindingFlags.Instance);
                    _inProcPendingBatchField = inProcBase.GetField("_pendingBatch", BindingFlags.NonPublic | BindingFlags.Instance);
                    _inProcBatchReturnMethod = inProcBatchType.GetMethod("Return", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _inProcClientBufferedDispatcherField = inProcCli.GetField("_bufferedCommsDispatcher", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_inProcClientBufferedDispatcherField != null)
                    {
                        _bufferedDispatcherMapField = _inProcClientBufferedDispatcherField.FieldType
                            .GetField("_objectToBuffers", BindingFlags.NonPublic | BindingFlags.Instance);
                    }

                    MethodInfo? abortInProc = inProcBase.GetMethod("AbortPendingObjectReplications", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    MethodInfo? replInProc = typeof(CoopStabilityPatches).GetMethod(nameof(DetourInProcessAbortPendingObjectReplications), BindingFlags.NonPublic | BindingFlags.Static);
                    if (abortInProc != null && replInProc != null && CoopDetour.PatchMethod(abortInProc, replInProc, "InProcessPeerTransportSessionComponent.AbortPendingObjectReplications", _log))
                    {
                        RuntimePatchesApplied++;
                    }
                }

                _corePatchesInstalled = true;
            }

            // 3. Client CrashShield detours
            if (_config.EnableCrashShield)
            {
                Type? cliTransportType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Client.OutOfProcessClientPeerTransport", false);
                Type? cliSessionCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Client.OutOfProcessClientPeerTransportSessionComponent", false);
                Type? mapperType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.NetworkIdMapper", false);
                Type? taskExtType = typeof(Keen.VRage.Library.Threading.Task).Assembly.GetType("Keen.VRage.Library.Threading.TaskExtensions", false);

                if (cliTransportType != null && cliSessionCompType != null && mapperType != null)
                {
                    _iReplicationHandlerOpenType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.IReplicationHandler`1", false);
                    _cliProp = cliTransportType.GetProperty("Client", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _deferConfirmMethod = cliTransportType.GetMethod("DeferObjectBatchConfirmationAsync", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    _cliNetMapperProp = cliSessionCompType.GetProperty("NetworkIdMapper", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _cliGetHandlerOpenMethod = cliSessionCompType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(m => m.Name == "GetHandler" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1);
                    _mapperTryGetObjMethod = mapperType.GetMethod("TryGetObject", BindingFlags.Public | BindingFlags.Instance, null, new[] { mpAsm.GetType("Keen.VRage.Multiplayer.Transport.NetworkId")! }, null);
                    _mapperRemoveObjMethod = mapperType.GetMethod("Remove", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(object) }, null);

                    if (taskExtType != null)
                    {
                        _skipWaitMethod = taskExtType.GetMethod("SkipWait", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Keen.VRage.Library.Threading.Task) }, null);
                    }

                    MethodInfo? prdOpen = cliTransportType.GetMethod("ProcessReplicationDestruction", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo? prdRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourProcessReplicationDestructionCanon), BindingFlags.NonPublic | BindingFlags.Static);
                    if (prdOpen != null && prdRepl != null)
                    {
                        MethodInfo closedSample = prdOpen.MakeGenericMethod(typeof(Entity));
                        if (CoopDetour.PatchGenericCanon(closedSample, prdRepl, "OutOfProcessClientPeerTransport.ProcessReplicationDestruction<TObject>", _log))
                        {
                            RuntimePatchesApplied++;
                        }
                    }
                }

                Type? legacyCliType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.LegacyClientSessionComponent", false);
                Type? inProcRepBase = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.InProcessReplicationSessionComponent", false);
                Type? repCtxType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ClientSceneContext", false)
                                   ?? mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ReplicationContext", false);
                Type? replayCtxType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ReplayContext", false);

                if (legacyCliType != null && inProcRepBase != null && replayCtxType != null)
                {
                    _inProcRepContextField = inProcRepBase.GetField("_context", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_inProcRepContextField != null)
                    {
                        _repCtxReplayProp = _inProcRepContextField.FieldType.GetProperty("ReplayContext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                    _legacyPairingsToRemoveField = legacyCliType.GetField("_pairingsToRemove", BindingFlags.NonPublic | BindingFlags.Instance);
                    _replayHasLocalMethod = replayCtxType.GetMethod("HasPairingLocal", BindingFlags.Public | BindingFlags.Instance);
                    _replayTranslateMethod = replayCtxType.GetMethod("TranslateLocalToRemote", BindingFlags.Public | BindingFlags.Instance);
                    _replayRemovePairingMethod = replayCtxType.GetMethod("RemoveObjectPairing", BindingFlags.Public | BindingFlags.Instance);
                    _replayLocalToRemoteField = replayCtxType.GetField("_localToRemoteObjects", BindingFlags.NonPublic | BindingFlags.Instance);
                    _replayRemoteToLocalField = replayCtxType.GetField("_remoteToLocalObjects", BindingFlags.NonPublic | BindingFlags.Instance);

                    MethodInfo? collectMethod = legacyCliType.GetMethod("CollectPairedSubtree", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    MethodInfo? collectRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourCollectPairedSubtree), BindingFlags.NonPublic | BindingFlags.Static);
                    if (collectMethod != null && collectRepl != null && CoopDetour.PatchMethod(collectMethod, collectRepl, "LegacyClientSessionComponent.CollectPairedSubtree", _log))
                    {
                        RuntimePatchesApplied++;
                    }

                    MethodInfo? remPendingMethod = legacyCliType.GetMethod("RemovePendingPairings", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    MethodInfo? remPendingRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourRemovePendingPairings), BindingFlags.NonPublic | BindingFlags.Static);
                    if (remPendingMethod != null && remPendingRepl != null && CoopDetour.PatchMethod(remPendingMethod, remPendingRepl, "LegacyClientSessionComponent.RemovePendingPairings", _log))
                    {
                        RuntimePatchesApplied++;
                    }

                    MethodInfo? remObjMethod = replayCtxType.GetMethod("RemoveObjectPairing", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo? remObjRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourRemoveObjectPairing), BindingFlags.NonPublic | BindingFlags.Static);
                    if (remObjMethod != null && remObjRepl != null && CoopDetour.PatchMethod(remObjMethod, remObjRepl, "ReplayContext.RemoveObjectPairing", _log))
                    {
                        RuntimePatchesApplied++;
                    }
                }
            }

            _mpPatchesInstalled = true;
        }
        catch (Exception ex)
        {
            _log("[PATCH-ERR] InstallMultiplayerDetours failed: " + ex);
        }
    }

    public static void SweepSessionCleanup(Session? serverSession, Session? clientSession)
    {
        if (!_config.FixExitCrashes)
            return;

        if (serverSession != null)
        {
            try
            {
                object? repSrv = null;
                Entity? sc = serverSession.SessionComponents;
                if (sc != null)
                {
                    foreach (Component comp in sc.Components)
                    {
                        if (comp != null && comp.GetType().Name == "ReplicationServerSessionComponent")
                        {
                            repSrv = comp;
                            break;
                        }
                    }
                }
                if (repSrv != null)
                {
                    FieldInfo? peersField = repSrv.GetType().GetField("_peers", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (peersField?.GetValue(repSrv) is IDictionary peersDict)
                    {
                        foreach (System.Collections.DictionaryEntry entry in peersDict)
                        {
                            object? transport = entry.Value;
                            if (transport != null && transport.GetType().Name == "OutOfProcessServerPeerTransport")
                            {
                                object? tracker = _srvTrackerField?.GetValue(transport);
                                (tracker as IDisposable)?.Dispose();
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        if (clientSession != null)
        {
            try
            {
                Entity? sc = clientSession.SessionComponents;
                if (sc != null)
                {
                    foreach (Component comp in sc.Components)
                    {
                        if (comp != null && comp.GetType().Name == "InProcessClientPeerTransportSessionComponent")
                        {
                            DrainClientBufferedComms(comp);
                        }
                    }
                }
            }
            catch
            {
            }
        }
    }

    // ==================== DETOUR REPLACEMENTS ====================

    private static void DetourServerAbortPendingObjectReplications(object self)
    {
        try
        {
            if (_srvBatchesField?.GetValue(self) is IDictionary batches)
            {
                foreach (System.Collections.DictionaryEntry kv in batches)
                {
                    try
                    {
                        (kv.Value as IDisposable)?.Dispose();
                    }
                    catch
                    {
                    }
                }
                batches.Clear();
            }

            if (_srvTrackerField?.GetValue(self) is IDisposable tracker)
            {
                tracker.Dispose();
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("OutOfProcessServerPeerTransport.AbortPendingObjectReplications", ex);
        }
    }

    private static void DetourInProcessAbortPendingObjectReplications(object self)
    {
        try
        {
            // Abort stories in flight
            if (_inProcStoriesInFlightField?.GetValue(self) is IDictionary stories)
            {
                foreach (System.Collections.DictionaryEntry kv in stories)
                {
                    (kv.Value as IDisposable)?.Dispose();
                }
                stories.Clear();
            }

            // Return queued remote batches
            object? lockObj = _inProcLockField?.GetValue(self);
            object? queueObj = _inProcPendingRemoteBatchesField?.GetValue(self);
            if (queueObj != null)
            {
                MethodInfo? tryDequeue = queueObj.GetType().GetMethod("TryDequeue");
                if (lockObj != null) Monitor.Enter(lockObj);
                try
                {
                    if (tryDequeue != null)
                    {
                        object?[] args = { null };
                        while (tryDequeue.Invoke(queueObj, args) is true && args[0] != null)
                        {
                            FieldInfo? item2 = args[0]!.GetType().GetField("Item2");
                            object? batch = item2?.GetValue(args[0]);
                            if (batch != null)
                            {
                                _inProcBatchReturnMethod?.Invoke(batch, new object[] { false });
                            }
                            args[0] = null;
                        }
                    }
                }
                finally
                {
                    if (lockObj != null && Monitor.IsEntered(lockObj)) Monitor.Exit(lockObj);
                }
            }

            // Return pending batch
            object? pendingBatch = _inProcPendingBatchField?.GetValue(self);
            if (pendingBatch != null)
            {
                _inProcBatchReturnMethod?.Invoke(pendingBatch, new object[] { false });
                _inProcPendingBatchField?.SetValue(self, null);
            }

            // CRITICAL FIX: Drain _bufferedCommsDispatcher on InProcessClientPeerTransportSessionComponent
            if (self.GetType().Name == "InProcessClientPeerTransportSessionComponent")
            {
                DrainClientBufferedComms(self);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("InProcessPeerTransportSessionComponent.AbortPendingObjectReplications", ex);
        }
    }

    private static void DrainClientBufferedComms(object inProcClientComp)
    {
        try
        {
            object? dispatcher = _inProcClientBufferedDispatcherField?.GetValue(inProcClientComp);
            if (dispatcher == null || _bufferedDispatcherMapField == null)
                return;

            object? mapObj = _bufferedDispatcherMapField.GetValue(dispatcher);
            if (mapObj is not IEnumerable entries)
                return;

            var seenPending = new HashSet<object>(ReferenceEqualityComparer.Instance);
            PropertyInfo? kvValueProp = null;
            FieldInfo? bufField = null;

            foreach (object entry in entries)
            {
                kvValueProp ??= entry.GetType().GetProperty("Value");
                if (kvValueProp?.GetValue(entry) is IEnumerable list)
                {
                    foreach (object pendingBuf in list)
                    {
                        if (pendingBuf == null || !seenPending.Add(pendingBuf))
                            continue;

                        bufField ??= pendingBuf.GetType().GetField("Buffer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        object? batch = bufField?.GetValue(pendingBuf);
                        if (batch != null)
                        {
                            _inProcBatchReturnMethod?.Invoke(batch, new object[] { false });
                            bufField?.SetValue(pendingBuf, null);
                        }
                    }
                }
            }

            MethodInfo? clearMethod = mapObj.GetType().GetMethod("Clear");
            clearMethod?.Invoke(mapObj, null);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("DrainClientBufferedComms", ex);
        }
    }

    private static void DetourProcessReplicationDestructionCanon(object self, IntPtr _canonTypeToken, object? message)
    {
        if (self == null || message == null)
            return;

        try
        {
            Type msgType = message.GetType();
            if (!msgType.IsGenericType)
                return;

            Type objType = msgType.GetGenericArguments()[0];
            Action<object, object> dispatcher;
            lock (_typedDestructionDispatch)
            {
                if (!_typedDestructionDispatch.TryGetValue(objType, out dispatcher!))
                {
                    MethodInfo openHelper = typeof(CoopStabilityPatches).GetMethod(nameof(ProcessReplicationDestructionTyped), BindingFlags.NonPublic | BindingFlags.Static)!;
                    MethodInfo closedHelper = openHelper.MakeGenericMethod(objType);
                    dispatcher = closedHelper.CreateDelegate<Action<object, object>>();
                    _typedDestructionDispatch[objType] = dispatcher;
                }
            }
            dispatcher(self, message);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("OutOfProcessClientPeerTransport.ProcessReplicationDestruction", ex);
        }
    }

    private static void ProcessReplicationDestructionTyped<TObject>(object self, object message) where TObject : class
    {
        ulong batchNumber = 0;
        object? client = null;
        try
        {
            Type msgType = message.GetType();
            PropertyInfo? idsProp = msgType.GetProperty("ObjectsToDestroy", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo? batchProp = msgType.GetProperty("BatchNumber", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (batchProp?.GetValue(message) is ulong b) batchNumber = b;

            client = _cliProp?.GetValue(self);
            if (client == null)
                return;

            object? mapper = _cliNetMapperProp?.GetValue(client);
            Array? idsArray = idsProp?.GetValue(message) as Array;

            var validObjects = new List<TObject>(idsArray?.Length ?? 0);
            if (idsArray != null && mapper != null && _mapperTryGetObjMethod != null)
            {
                object?[] tryArgs = new object?[1];
                object?[] remArgs = new object?[1];
                foreach (object? idBox in idsArray)
                {
                    if (idBox == null) continue;
                    tryArgs[0] = idBox;
                    object? resolved = _mapperTryGetObjMethod.Invoke(mapper, tryArgs);
                    if (resolved is TObject typed)
                    {
                        validObjects.Add(typed);
                        remArgs[0] = typed;
                        try
                        {
                            _mapperRemoveObjMethod?.Invoke(mapper, remArgs);
                        }
                        catch
                        {
                        }
                    }
                    else
                    {
                        RecordShieldCatch($"ProcessReplicationDestruction<{typeof(TObject).Name}> (missing pairing skipped)", null);
                    }
                }
            }

            Keen.VRage.Library.Threading.Task destroyTask = default;
            if (validObjects.Count > 0 && _cliGetHandlerOpenMethod != null)
            {
                try
                {
                    MethodInfo closedGetHandler = _cliGetHandlerOpenMethod.MakeGenericMethod(typeof(TObject));
                    object? handlerObj = closedGetHandler.Invoke(client, null);
                    if (handlerObj != null)
                    {
                        TObject[] arr = validObjects.ToArray();
                        destroyTask = InvokeDestroyObjectsAsync(handlerObj, typeof(TObject), arr);
                    }
                }
                catch (Exception ex)
                {
                    RecordShieldCatch($"DestroyObjectsAsync<{typeof(TObject).Name}>", ex);
                    destroyTask = default;
                }
            }

            if (_deferConfirmMethod != null)
            {
                object? pendingTask = _deferConfirmMethod.Invoke(self, new object[] { destroyTask, typeof(TObject), batchNumber });
                if (pendingTask is Keen.VRage.Library.Threading.Task t)
                {
                    if (_skipWaitMethod != null)
                    {
                        _skipWaitMethod.Invoke(null, new object[] { t });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch($"ProcessReplicationDestructionTyped<{typeof(TObject).Name}>", ex);
            if (client != null && batchNumber != 0 && _deferConfirmMethod != null)
            {
                try
                {
                    _deferConfirmMethod.Invoke(self, new object[] { default(Keen.VRage.Library.Threading.Task), typeof(TObject), batchNumber });
                }
                catch
                {
                }
            }
        }
    }

    private static void DetourCollectPairedSubtree(object self, Entity? entity)
    {
        if (entity == null || self == null)
        {
            RecordShieldCatch("CollectPairedSubtree(null entity)", null);
            return;
        }

        HashSet<Entity> visited = _subtreeVisited ??= new HashSet<Entity>(ReferenceEqualityComparer.Instance);
        visited.Clear();

        try
        {
            object? ctx = _inProcRepContextField?.GetValue(self);
            object? replayCtx = ctx != null ? _repCtxReplayProp?.GetValue(ctx) : null;
            HashSet<Entity>? pairingsToRemove = _legacyPairingsToRemoveField?.GetValue(self) as HashSet<Entity>;

            CollectSubtreeRecursive(entity, replayCtx, pairingsToRemove, visited);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("LegacyClientSessionComponent.CollectPairedSubtree", ex);
        }
        finally
        {
            visited.Clear();
        }
    }

    private static void CollectSubtreeRecursive(Entity entity, object? replayCtx, HashSet<Entity>? pairingsToRemove, HashSet<Entity> visited)
    {
        if (entity == null || !visited.Add(entity))
            return;

        if (replayCtx != null && pairingsToRemove != null && _replayHasLocalMethod != null)
        {
            try
            {
                if (_replayHasLocalMethod.Invoke(replayCtx, new object[] { entity }) is true)
                {
                    pairingsToRemove.Add(entity);
                }
            }
            catch (Exception ex)
            {
                RecordShieldCatch("CollectPairedSubtree.HasPairingLocal", ex);
            }
        }

        try
        {
            object? hierarchy = null;
            foreach (Component c in entity.Components)
            {
                if (c != null && c.GetType().Name == "HierarchyComponent")
                {
                    hierarchy = c;
                    break;
                }
            }
            if (hierarchy == null)
                return;

            _hierarchyChildrenProp ??= hierarchy.GetType().GetProperty("Children", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_hierarchyChildrenProp?.GetValue(hierarchy) is not IEnumerable children)
                return;

            foreach (object? childObj in children)
            {
                if (childObj is Entity child)
                {
                    CollectSubtreeRecursive(child, replayCtx, pairingsToRemove, visited);
                }
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("CollectPairedSubtree.Hierarchy", ex);
        }
    }

    private static Keen.VRage.Library.Threading.Task InvokeDestroyObjectsAsync(object handlerObj, Type objectType, Array validObjectsArray)
    {
        Type handlerType = handlerObj.GetType();
        var key = (handlerType, objectType);
        Func<object, Array, Keen.VRage.Library.Threading.Task> invoker;
        lock (_destroyHandlerCallers)
        {
            if (!_destroyHandlerCallers.TryGetValue(key, out invoker!))
            {
                invoker = BuildDestroyInvoker(handlerType, objectType);
                _destroyHandlerCallers[key] = invoker;
            }
        }
        return invoker(handlerObj, validObjectsArray);
    }

    private static Func<object, Array, Keen.VRage.Library.Threading.Task> BuildDestroyInvoker(Type handlerType, Type objectType)
    {
        Type spanType = typeof(ReadOnlySpan<>).MakeGenericType(objectType);
        Type arrType = objectType.MakeArrayType();

        MethodInfo? destroyMethod = null;
        if (_iReplicationHandlerOpenType != null)
        {
            Type closedInterface = _iReplicationHandlerOpenType.MakeGenericType(objectType);
            destroyMethod = closedInterface.GetMethod("DestroyObjectsAsync", new[] { spanType });
        }
        destroyMethod ??= handlerType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "DestroyObjectsAsync" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == spanType);

        if (destroyMethod == null)
            throw new MissingMethodException(handlerType.FullName, "DestroyObjectsAsync(ReadOnlySpan<T>)");

        MethodInfo opImplicit = spanType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "op_Implicit" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == arrType);

        var dm = new DynamicMethod(
            "SE2Coop_DestroyInvoker_" + objectType.Name,
            typeof(Keen.VRage.Library.Threading.Task),
            new[] { typeof(object), typeof(Array) },
            typeof(CoopStabilityPatches).Module,
            skipVisibility: true);

        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, destroyMethod.DeclaringType ?? handlerType);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, arrType);
        il.Emit(OpCodes.Call, opImplicit);
        il.Emit(OpCodes.Callvirt, destroyMethod);
        il.Emit(OpCodes.Ret);

        return dm.CreateDelegate<Func<object, Array, Keen.VRage.Library.Threading.Task>>();
    }

    private static void DetourRemovePendingPairings(object self)
    {
        if (self == null)
            return;

        try
        {
            HashSet<Entity>? pairings = _legacyPairingsToRemoveField?.GetValue(self) as HashSet<Entity>;
            if (pairings == null || pairings.Count == 0)
                return;

            object? ctx = _inProcRepContextField?.GetValue(self);
            object? replayCtx = ctx != null ? _repCtxReplayProp?.GetValue(ctx) : null;

            if (replayCtx != null && _replayHasLocalMethod != null && _replayTranslateMethod != null && _replayRemovePairingMethod != null)
            {
                object?[] arg1 = new object?[1];
                foreach (Entity? item in pairings)
                {
                    if (item == null) continue;
                    try
                    {
                        arg1[0] = item;
                        if (_replayHasLocalMethod.Invoke(replayCtx, arg1) is true)
                        {
                            object? remote = _replayTranslateMethod.Invoke(replayCtx, arg1);
                            if (remote != null)
                            {
                                arg1[0] = remote;
                                _replayRemovePairingMethod.Invoke(replayCtx, arg1);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordShieldCatch("LegacyClientSessionComponent.RemovePendingPairings", ex);
                    }
                }
            }

            pairings.Clear();
        }
        catch (Exception ex)
        {
            RecordShieldCatch("RemovePendingPairings outer", ex);
        }
    }

    private static void DetourRemoveObjectPairing(object self, object? targetObj)
    {
        if (self == null || targetObj == null)
            return;

        try
        {
            var localToRemote = _replayLocalToRemoteField?.GetValue(self) as IDictionary;
            var remoteToLocal = _replayRemoteToLocalField?.GetValue(self) as IDictionary;

            if (remoteToLocal != null && remoteToLocal.Contains(targetObj))
            {
                object? localRef = remoteToLocal[targetObj];
                object? localObj = ExtractRefObject(localRef, ref _localRefObjProp, ref _localRefObjField);
                remoteToLocal.Remove(targetObj);
                if (localObj != null && localToRemote != null && localToRemote.Contains(localObj))
                {
                    localToRemote.Remove(localObj);
                }
                return;
            }

            if (localToRemote != null && localToRemote.Contains(targetObj))
            {
                object? remoteRef = localToRemote[targetObj];
                object? remoteObj = ExtractRefObject(remoteRef, ref _remoteRefObjProp, ref _remoteRefObjField);
                localToRemote.Remove(targetObj);
                if (remoteObj != null && remoteToLocal != null && remoteToLocal.Contains(remoteObj))
                {
                    remoteToLocal.Remove(remoteObj);
                }
                return;
            }

            RecordShieldCatch("ReplayContext.RemoveObjectPairing (already unpaired)", null);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ReplayContext.RemoveObjectPairing", ex);
        }
    }

    private static object? ExtractRefObject(object? refBox, ref PropertyInfo? propCache, ref FieldInfo? fieldCache)
    {
        if (refBox == null) return null;
        Type t = refBox.GetType();
        // Read _obj field FIRST because LocalReference.Object property throws Assert.True(IsPaired) on unpairing/exit.
        fieldCache ??= t.GetField("_obj", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                   ?? t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault(f => f.FieldType == typeof(object));
        if (fieldCache != null) return fieldCache.GetValue(refBox);
        propCache ??= t.GetProperty("Object", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return propCache?.GetValue(refBox);
    }

    private static void RecordShieldCatch(string area, Exception? ex)
    {
        long count = Interlocked.Increment(ref _crashShieldCaughtCount);
        long nowTicks = DateTime.UtcNow.Ticks;
        long prev = Interlocked.Read(ref _lastShieldLogTicks);
        if (nowTicks - prev > TimeSpan.FromSeconds(10).Ticks &&
            Interlocked.CompareExchange(ref _lastShieldLogTicks, nowTicks, prev) == prev)
        {
            string msg = ex != null ? $"{ex.GetType().Name}: {ex.Message}" : "guarded invalid state";
            _log($"[CrashShield #{count}] Caught in {area}: {msg}");
        }
    }

    private static void LogOnce(string key, string message)
    {
        lock (_loggedOnceKeys)
        {
            if (!_loggedOnceKeys.Add(key))
                return;
        }
        _log(message);
    }

    // ==================== GAMEPLAY, MAP (M) & REJOIN PATCHES (v2.1.0) ====================

    public static void InstallGameplayAndRejoinDetours()
    {
        try
        {
            // 1. SteamPeerToPeerSession.SendMessage: set AutoRestartBrokenSession (32) on channel 0 handshake packets
            if (!_steamSendPatched)
            {
                Assembly? steamAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => string.Equals(a.GetName().Name, "VRage.Steam", StringComparison.OrdinalIgnoreCase));
                Type? p2pType = steamAsm?.GetType("Keen.VRage.Steam.Networking.SteamPeerToPeerSession", false);
                if (p2pType != null)
                {
                    _steamP2PIsDisposedField = p2pType.GetField("_isDisposed", BindingFlags.NonPublic | BindingFlags.Instance);
                    _steamP2PIsServerField = p2pType.GetField("_isServer", BindingFlags.NonPublic | BindingFlags.Instance);
                    _steamP2PPeersField = p2pType.GetField("_peers", BindingFlags.NonPublic | BindingFlags.Instance);
                    _steamP2PNetCompField = p2pType.GetField("_networkingComponent", BindingFlags.NonPublic | BindingFlags.Instance);

                    MethodInfo? tryGetIdMethod = p2pType.GetMethod("TryGetIdentity", BindingFlags.Public | BindingFlags.Instance);
                    if (tryGetIdMethod != null)
                    {
                        _steamTryGetIdFunc = (inst, user) =>
                        {
                            object?[] args = new object?[] { user, default(SteamNetworkingIdentity) };
                            bool ok = tryGetIdMethod.Invoke(inst, args) is true;
                            SteamNetworkingIdentity id = ok && args[1] is SteamNetworkingIdentity sni ? sni : default;
                            return (ok, id);
                        };
                    }

                    Type? netCompType = steamAsm!.GetType("Keen.VRage.Steam.Networking.SteamNetworkingEngineComponent", false);
                    MethodInfo? notifyDropMethod = netCompType?.GetMethod("NotifyMessageDropped", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (notifyDropMethod != null)
                    {
                        _steamNotifyDroppedFunc = (nc, user, len) => notifyDropMethod.Invoke(nc, new object[] { user, len });
                    }

                    MethodInfo? sendMethod = p2pType.GetMethod("SendMessage", BindingFlags.Public | BindingFlags.Instance);
                    MethodInfo? sendRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourSteamSendMessage), BindingFlags.NonPublic | BindingFlags.Static);
                    if (sendMethod != null && sendRepl != null &&
                        CoopDetour.PatchMethod(sendMethod, sendRepl, "SteamPeerToPeerSession.SendMessage", _log))
                    {
                        _steamSendPatched = true;
                        RuntimePatchesApplied++;
                    }
                    else
                    {
                        // Non-R2R IL method may still have an unresolved Tier-0 stub; fallback to SteamNetworkingMessages.SendMessageToUser
                        Assembly swAsm = typeof(SteamNetworkingMessages).Assembly;
                        Type? nmType = swAsm.GetType("Steamworks.NativeMethods", false);
                        Type? ctxType = swAsm.GetType("Steamworks.CSteamAPIContext", false);
                        MethodInfo? nmSend = nmType?.GetMethod("ISteamNetworkingMessages_SendMessageToUser", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        MethodInfo? ctxGet = ctxType?.GetMethod("GetSteamNetworkingMessages", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (nmSend != null && ctxGet != null)
                        {
                            _nativeSteamSend = nmSend.CreateDelegate<NativeSteamSendDelegate>();
                            _getSteamNetworkingMessagesPtr = ctxGet.CreateDelegate<Func<IntPtr>>();
                            MethodInfo? steamMsgSend = typeof(SteamNetworkingMessages).GetMethod("SendMessageToUser", BindingFlags.Public | BindingFlags.Static);
                            MethodInfo? steamMsgRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourSteamNetworkingSendMessageToUser), BindingFlags.NonPublic | BindingFlags.Static);
                            if (steamMsgSend != null && steamMsgRepl != null &&
                                CoopDetour.PatchMethod(steamMsgSend, steamMsgRepl, "SteamNetworkingMessages.SendMessageToUser", _log))
                            {
                                _steamSendPatched = true;
                                RuntimePatchesApplied++;
                            }
                        }
                    }
                }
            }

            // 2. GameServerNetworkingComponent rejoin eviction patches
            if (!_gnsPatchesInstalled)
            {
                Type gnsType = typeof(GameServerNetworkingComponent);
                _gnsValidatedPeersField = gnsType.GetField("_validatedPeers", BindingFlags.NonPublic | BindingFlags.Instance);
                _gnsPendingPeersField = gnsType.GetField("_pendingPeers", BindingFlags.NonPublic | BindingFlags.Instance);
                _gnsPendingCloseField = gnsType.GetField("_pendingCloseDeadlines", BindingFlags.NonPublic | BindingFlags.Instance);
                _gnsCommsField = gnsType.GetField("_comms", BindingFlags.NonPublic | BindingFlags.Instance);
                _gnsVersionField = gnsType.GetField("_gameVersion", BindingFlags.NonPublic | BindingFlags.Instance);
                _gnsOnConnectedField = gnsType.GetField("OnConnected", BindingFlags.NonPublic | BindingFlags.Instance);
                _gnsForgetPeerMethod = gnsType.GetMethod("ForgetPeer", BindingFlags.NonPublic | BindingFlags.Instance);
                _gnsRejectPeerMethod = gnsType.GetMethod("RejectPeer", BindingFlags.NonPublic | BindingFlags.Instance);
                _gnsSendServerHelloMethod = gnsType.GetMethod("SendServerHello", BindingFlags.NonPublic | BindingFlags.Instance);

                MethodInfo? gnsConnReqMethod = gnsType.GetMethod("OnConnectionRequested", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? gnsConnReqRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourServerOnConnectionRequested), BindingFlags.NonPublic | BindingFlags.Static);
                if (gnsConnReqMethod != null && gnsConnReqRepl != null &&
                    CoopDetour.PatchMethod(gnsConnReqMethod, gnsConnReqRepl, "GameServerNetworkingComponent.OnConnectionRequested", _log))
                {
                    RuntimePatchesApplied++;
                }

                MethodInfo? gnsHelloMethod = gnsType.GetMethod("HandleClientHello", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? gnsHelloRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourServerHandleClientHello), BindingFlags.NonPublic | BindingFlags.Static);
                if (gnsHelloMethod != null && gnsHelloRepl != null &&
                    CoopDetour.PatchMethod(gnsHelloMethod, gnsHelloRepl, "GameServerNetworkingComponent.HandleClientHello", _log))
                {
                    RuntimePatchesApplied++;
                }
                _gnsPatchesInstalled = true;
            }

            // 3. Map (M) crash fixes: ColonizationProgressClientSessionComponent, InProcessPerPlayerDataClientSessionComponent
            if (!_mapPatchesInstalled)
            {
                Type colCliType = typeof(ColonizationProgressClientSessionComponent);
                _colProgModelField = colCliType.GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance);
                _colProgModelLoadedField = colCliType.GetField("_modelLoaded", BindingFlags.NonPublic | BindingFlags.Instance);
                _colProgSectorsField = typeof(ColonizationProgressSessionComponent).GetField("_sectors", BindingFlags.NonPublic | BindingFlags.Instance);

                MethodInfo? getProgOwnerMethod = colCliType.GetMethod("GetProgressFor", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(IdentityId) }, null);
                MethodInfo? getProgOwnerRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourGetProgressForOwner), BindingFlags.NonPublic | BindingFlags.Static);
                if (getProgOwnerMethod != null && getProgOwnerRepl != null &&
                    CoopDetour.PatchMethod(getProgOwnerMethod, getProgOwnerRepl, "ColonizationProgressClientSessionComponent.GetProgressFor(IdentityId)", _log))
                {
                    RuntimePatchesApplied++;
                }

                MethodInfo? getProgSectorMethod = colCliType.GetMethod("GetProgressFor", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(IdentityId), typeof(SectorComponent) }, null);
                MethodInfo? getProgSectorRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourGetProgressForSector), BindingFlags.NonPublic | BindingFlags.Static);
                if (getProgSectorMethod != null && getProgSectorRepl != null &&
                    CoopDetour.PatchMethod(getProgSectorMethod, getProgSectorRepl, "ColonizationProgressClientSessionComponent.GetProgressFor(IdentityId,Sector)", _log))
                {
                    RuntimePatchesApplied++;
                }

                MethodInfo? syncProgMethod = colCliType.GetMethod("SyncProgressModel", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? syncProgRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourSyncProgressModel), BindingFlags.NonPublic | BindingFlags.Static);
                if (syncProgMethod != null && syncProgRepl != null &&
                    CoopDetour.PatchMethod(syncProgMethod, syncProgRepl, "ColonizationProgressClientSessionComponent.SyncProgressModel", _log))
                {
                    RuntimePatchesApplied++;
                }

                // 4. InProcessPerPlayerDataClientSessionComponent.GetPerPlayerData<T>(IdentityId)
                // NOTE: ClientVisibleData.Data and ClientVisiblePerPlayerData.{IdentityId,DataByType,Data} are PROPERTIES (not fields)!
                Type ppdCliType = typeof(InProcessPerPlayerDataClientSessionComponent);
                _ppdDataField = ppdCliType.GetField("_data", BindingFlags.NonPublic | BindingFlags.Instance);
                _ppdWhenRepField = ppdCliType.GetField("_whenReplicated", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_ppdDataField != null)
                {
                    Type cvdType = _ppdDataField.FieldType;
                    const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _ppdDataListProp = cvdType.GetProperty("Data", anyInst);
                    _ppdDataListField = cvdType.GetField("Data", anyInst)
                                        ?? cvdType.GetFields(anyInst).FirstOrDefault(f => f.FieldType.IsGenericType);

                    Type? elemType = null;
                    Type? listType = _ppdDataListProp?.PropertyType ?? _ppdDataListField?.FieldType;
                    if (listType != null && listType.IsGenericType)
                    {
                        elemType = listType.GetGenericArguments()[0];
                    }

                    if (elemType != null)
                    {
                        _ppdEntryIdProp = elemType.GetProperty("IdentityId", anyInst);
                        _ppdEntryIdField = elemType.GetField("IdentityId", anyInst);
                        _ppdEntryMapProp = elemType.GetProperty("DataByType", anyInst);
                        _ppdEntryMapField = elemType.GetField("DataByType", anyInst);
                        _ppdEntryDataProp = elemType.GetProperty("Data", anyInst);
                        _ppdEntryDataField = elemType.GetField("Data", anyInst);
                    }
                }

                Type tbCliType = typeof(PlayerToolbarStateSessionComponent);
                _tbCliDataField = tbCliType.GetField("_data", BindingFlags.NonPublic | BindingFlags.Instance);
                _tbCliTilesField = tbCliType.GetField("_tiles", BindingFlags.NonPublic | BindingFlags.Instance);
                _tbCliSyncTilesMethod = tbCliType.GetMethod("SyncTiles", BindingFlags.NonPublic | BindingFlags.Instance);

                MethodInfo? getPpdOpen = ppdCliType.GetMethod("GetPerPlayerData", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(IdentityId) }, null);
                MethodInfo? getPpdRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourGetPerPlayerDataCanon), BindingFlags.NonPublic | BindingFlags.Static);
                if (getPpdOpen != null && getPpdRepl != null && getPpdOpen.IsGenericMethodDefinition)
                {
                    MethodInfo closedSample = getPpdOpen.MakeGenericMethod(typeof(DiscoveriesPlayerData));
                    if (CoopDetour.PatchGenericCanon(closedSample, getPpdRepl, "InProcessPerPlayerDataClientSessionComponent.GetPerPlayerData<T>", _log))
                    {
                        RuntimePatchesApplied++;
                    }
                }

                // 5. Cache OreDetection & ColonizationMap fields for reconciler
                _oreDetLocalCharField = typeof(OreDetectionClientSessionComponent).GetField("_localCharacter", BindingFlags.NonPublic | BindingFlags.Instance);
                _colMapDiscDataField = typeof(ColonizationMapSessionComponent).GetField("_discoveriesPlayerData", BindingFlags.NonPublic | BindingFlags.Instance);
                _colMapGpsDataField = typeof(ColonizationMapSessionComponent).GetField("_gpsMarkersData", BindingFlags.NonPublic | BindingFlags.Instance);

                _mapPatchesInstalled = true;
            }

            // 5. AnalyticsSessionComponent null-safety CrashShield (prevents ReportJetpackMovement / ReportWorldEvent NRE crash)
            if (!_analyticsPatchesInstalled && _config.EnableCrashShield)
            {
                Type anaType = typeof(AnalyticsSessionComponent);
                _analyticsWorldStartField = anaType.GetField("_worldStartEvent", BindingFlags.NonPublic | BindingFlags.Instance);
                _analyticsManagerField = anaType.GetField("_analytics", BindingFlags.NonPublic | BindingFlags.Instance);
                _analyticsSectorsField = anaType.GetField("_sectors", BindingFlags.NonPublic | BindingFlags.Instance);
                _analyticsColProgField = anaType.GetField("_colonizationProgress", BindingFlags.NonPublic | BindingFlags.Instance);
                _analyticsFastTravelField = anaType.GetField("_fastTravel", BindingFlags.NonPublic | BindingFlags.Instance);
                _analyticsPlayersField = anaType.GetField("_players", BindingFlags.NonPublic | BindingFlags.Instance);
                _analyticsCharLifeField = anaType.GetField("_characterLife", BindingFlags.NonPublic | BindingFlags.Instance);
                _analyticsGenMetaMethod = anaType.GetMethod("GenerateGameMetadata", BindingFlags.NonPublic | BindingFlags.Instance);

                MethodInfo? reportWorldMethod = anaType.GetMethod("ReportWorldEvent", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo? reportWorldRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourAnalyticsReportWorldEvent), BindingFlags.NonPublic | BindingFlags.Static);
                if (reportWorldMethod != null && reportWorldRepl != null &&
                    CoopDetour.PatchMethod(reportWorldMethod, reportWorldRepl, "AnalyticsSessionComponent.ReportWorldEvent", _log))
                {
                    RuntimePatchesApplied++;
                }

                _analyticsPatchesInstalled = true;
            }

            // 6. RigidBodyComponent.Destroy null/dead-entity CrashShield (fixes GameAppComponent.Disconnect NRE in HavokLargeWorldManager.DestroyBody)
            if (!_physicsPatchesInstalled && _config.EnableCrashShield)
            {
                Type rbType = typeof(RigidBodyComponent);
                _rbInitializedField = rbType.GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance);
                _rbPhysicsField = rbType.GetField("_physics", BindingFlags.NonPublic | BindingFlags.Instance);

                MethodInfo? rbDestroyMethod = rbType.GetMethod("Destroy", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                MethodInfo? rbDestroyRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourRigidBodyDestroy), BindingFlags.NonPublic | BindingFlags.Static);
                if (rbDestroyMethod != null && rbDestroyRepl != null &&
                    CoopDetour.PatchMethod(rbDestroyMethod, rbDestroyRepl, "RigidBodyComponent.Destroy", _log))
                {
                    RuntimePatchesApplied++;
                }

                _physicsPatchesInstalled = true;
            }

            // 7. GameEntitySerializer.SplitToSyncAndParallelParts: keep Flora entities synchronous like Voxel entities to avoid parallel bundle init crashes
            if (!_floraSyncPatchInstalled && _config.EnableCrashShield)
            {
                MethodInfo? splitMethod = typeof(GameEntitySerializer).GetMethod("SplitToSyncAndParallelParts", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo? splitRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourSplitToSyncAndParallelParts), BindingFlags.NonPublic | BindingFlags.Static);
                if (splitMethod != null && splitRepl != null &&
                    CoopDetour.PatchMethod(splitMethod, splitRepl, "GameEntitySerializer.SplitToSyncAndParallelParts", _log))
                {
                    RuntimePatchesApplied++;
                }

                _floraSyncPatchInstalled = true;
            }

            // 8. CharacterPhysicsComponent.Destroy() CrashShield (catches inlined RigidBodyComponent.Destroy -> HavokLargeWorldManager.DestroyBody NRE on Disconnect)
            if (!_havokPatchesInstalled && _config.EnableCrashShield)
            {
                Type cpType = typeof(CharacterPhysicsComponent);
                _charConstraintField = cpType.GetField("_orientationConstraint", BindingFlags.NonPublic | BindingFlags.Instance);
                _charStateMachineField = cpType.GetField("_stateMachine", BindingFlags.NonPublic | BindingFlags.Instance);

                MethodInfo? cpDestroyMethod = cpType.GetMethod("Destroy", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                MethodInfo? cpDestroyRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourCharacterPhysicsDestroy), BindingFlags.NonPublic | BindingFlags.Static);
                if (cpDestroyMethod != null && cpDestroyRepl != null &&
                    CoopDetour.PatchMethod(cpDestroyMethod, cpDestroyRepl, "CharacterPhysicsComponent.Destroy", _log))
                {
                    RuntimePatchesApplied++;
                }

                _havokPatchesInstalled = true;
            }

            // 9. MainMenuComponent.JoinViaCode(SessionJoinCode) CrashShield + smart live-lobby selection
            if (!_mainMenuJoinCodePatchesInstalled && _config.EnableCrashShield)
            {
                Type mmType = typeof(MainMenuComponent);
                _mainMenuGameSessionsField = mmType.GetField("_gameSessions", BindingFlags.NonPublic | BindingFlags.Instance);
                _mainMenuGameAppField = mmType.GetField("_gameApp", BindingFlags.NonPublic | BindingFlags.Instance);
                _mainMenuDestroyedField = mmType.GetField("_destroyed", BindingFlags.NonPublic | BindingFlags.Instance);

                Type? steamLobbyIdType = Type.GetType("Keen.VRage.Steam.GameSessions.SteamLobbyID, VRage.Steam");
                _steamLobbyIdCtor = steamLobbyIdType?.GetConstructor(new[] { typeof(CSteamID) });

                MethodInfo? joinCodeMethod = mmType.GetMethod("JoinViaCode", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? joinCodeRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourMainMenuJoinViaCode), BindingFlags.NonPublic | BindingFlags.Static);
                if (joinCodeMethod != null && joinCodeRepl != null &&
                    CoopDetour.PatchMethod(joinCodeMethod, joinCodeRepl, "MainMenuComponent.JoinViaCode", _log))
                {
                    RuntimePatchesApplied++;
                }

                _mainMenuJoinCodePatchesInstalled = true;
            }

            // 10-12. First-join DefaultToolbar initialization, smooth motion interpolation & OOP transport pairing-spam / pre-filter
            if (!_toolbarAndTransportPatchesInstalled)
            {
                InstallToolbarMotionAndTransportDetours();
                _toolbarAndTransportPatchesInstalled = true;
            }
        }
        catch (Exception ex)
        {
            _log("[PATCH-ERR] InstallGameplayAndRejoinDetours failed: " + ex);
        }
    }

    // -------------------- STEAM P2P & SERVER REJOIN DETOURS --------------------

    private static unsafe bool DetourSteamSendMessage(object self, GameServiceUser user, ReadOnlySpan<byte> data, byte channel, MessageReliability reliability)
    {
        if (self == null)
            return false;

        try
        {
            if (_steamP2PIsDisposedField?.GetValue(self) is true)
                return false;

            if (_steamP2PPeersField?.GetValue(self) is HashSet<GameServiceUser> peers)
            {
                peers.Add(user);
            }

            if (_steamTryGetIdFunc != null)
            {
                var (ok, identity) = _steamTryGetIdFunc(self, user);
                if (!ok)
                    return false;

                int nSendFlags = (reliability == MessageReliability.Reliable) ? 8 : 0;
                // Add k_nSteamNetworkingSend_AutoRestartBrokenSession (32) on channel 0 handshake packets
                // so a client rejoining after a crash recovers even if the peer's previous Steam session was still alive.
                if (channel == 0 && data.Length > 0 && (data[0] == 1 || data[0] == 3 || data[0] == 4))
                {
                    nSendFlags |= 32;
                }

                bool isServer = _steamP2PIsServerField?.GetValue(self) is true;
                EResult eResult;
                fixed (byte* pubData = data)
                {
                    eResult = isServer
                        ? SteamGameServerNetworkingMessages.SendMessageToUser(ref identity, (nint)pubData, (uint)data.Length, nSendFlags, channel)
                        : SteamNetworkingMessages.SendMessageToUser(ref identity, (nint)pubData, (uint)data.Length, nSendFlags, channel);
                }

                if (eResult == EResult.k_EResultLimitExceeded)
                {
                    object? netComp = _steamP2PNetCompField?.GetValue(self);
                    if (netComp != null)
                        _steamNotifyDroppedFunc?.Invoke(netComp, user, data.Length);
                }
                return eResult == EResult.k_EResultOK;
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("SteamPeerToPeerSession.SendMessage", ex);
        }
        return false;
    }

    private static unsafe EResult DetourSteamNetworkingSendMessageToUser(ref SteamNetworkingIdentity identityRemote, IntPtr pubData, uint cubData, int nSendFlags, int nRemoteChannel)
    {
        try
        {
            InteropHelp.TestIfAvailableClient();
            if (nRemoteChannel == 0 && pubData != IntPtr.Zero && cubData > 0)
            {
                byte tag = *(byte*)pubData;
                if (tag == 1 || tag == 3 || tag == 4)
                {
                    nSendFlags |= 32; // k_nSteamNetworkingSend_AutoRestartBrokenSession
                }
            }
            if (_nativeSteamSend == null || _getSteamNetworkingMessagesPtr == null)
                return EResult.k_EResultFail;
            return _nativeSteamSend(_getSteamNetworkingMessagesPtr(), ref identityRemote, pubData, cubData, nSendFlags, nRemoteChannel);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("SteamNetworkingMessages.SendMessageToUser", ex);
            return EResult.k_EResultFail;
        }
    }

    private static void DetourServerOnConnectionRequested(object self, GameServiceUser peer)
    {
        if (self == null)
            return;

        try
        {
            IPeerToPeerSession? comms = _gnsCommsField?.GetValue(self) as IPeerToPeerSession;
            if (comms == null)
                return;

            var validatedPeers = _gnsValidatedPeersField?.GetValue(self) as HashSet<GameServiceUser>;
            var pendingPeers = _gnsPendingPeersField?.GetValue(self) as Dictionary<GameServiceUser, long>;
            var pendingClose = _gnsPendingCloseField?.GetValue(self) as Dictionary<GameServiceUser, long>;

            if (validatedPeers != null && validatedPeers.Contains(peer))
            {
                _log($"[REJOIN] Connection requested by still-validated peer {peer}; evicting stale session before reconnect.");
                EvictStaleServerPeer(self, peer, "ConnectionRequested while still validated");
            }
            else
            {
                _gnsForgetPeerMethod?.Invoke(self, new object[] { peer });
                pendingClose?.Remove(peer);
            }

            if (comms.AcceptConnection(peer))
            {
                if (pendingPeers != null)
                    pendingPeers[peer] = Environment.TickCount64 + 30000L;
            }
            else
            {
                Log.Default?.WriteLine(LogSeverity.Warning, $"[GameServerNetworkingComponent] Failed to accept connection from {peer}");
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("GameServerNetworkingComponent.OnConnectionRequested", ex);
        }
    }

    private static void DetourServerHandleClientHello(object self, GameServiceUser peer, ReadOnlySpan<byte> content)
    {
        if (self == null)
            return;

        try
        {
            IPeerToPeerSession? comms = _gnsCommsField?.GetValue(self) as IPeerToPeerSession;
            VersionExt? gameVersion = _gnsVersionField?.GetValue(self) as VersionExt;
            var validatedPeers = _gnsValidatedPeersField?.GetValue(self) as HashSet<GameServiceUser>;
            var pendingPeers = _gnsPendingPeersField?.GetValue(self) as Dictionary<GameServiceUser, long>;
            var pendingClose = _gnsPendingCloseField?.GetValue(self) as Dictionary<GameServiceUser, long>;

            if (comms == null || gameVersion is null || validatedPeers == null || pendingPeers == null)
                return;

            if (!GameNetworkingUtils.TryReadHello(content, out int version, out int buildNumber))
            {
                Log.Default?.WriteLine(LogSeverity.Warning, $"[GameServerNetworkingComponent] Rejecting client {peer}: no version in hello payload");
                _gnsRejectPeerMethod?.Invoke(self, new object[] { peer });
                return;
            }

            if (version != gameVersion.Version || buildNumber != gameVersion.BuildNumber)
            {
                Log.Default?.WriteLine(LogSeverity.Warning, $"[GameServerNetworkingComponent] Rejecting client {peer}: version mismatch ({version}.{buildNumber} != {gameVersion.Version}.{gameVersion.BuildNumber})");
                _gnsRejectPeerMethod?.Invoke(self, new object[] { peer });
                return;
            }

            bool wasValidated = validatedPeers.Contains(peer);
            bool wasPendingClose = pendingClose != null && pendingClose.ContainsKey(peer);
            bool wasPending = pendingPeers.ContainsKey(peer);

            if (wasValidated || wasPendingClose)
            {
                _log($"[REJOIN] Received fresh client hello from {(wasValidated ? "still-validated" : "pending-close")} peer {peer}; resetting server peer state for clean rejoin.");
                // Fire OnDisconnected & clear tracker state WITHOUT closing the freshly arrived Steam session!
                _gnsForgetPeerMethod?.Invoke(self, new object[] { peer });
                pendingClose?.Remove(peer);
                try { comms.AcceptConnection(peer); } catch { }
            }
            else if (!wasPending)
            {
                _log($"[REJOIN] Auto-accepting direct client hello from {peer} before SessionRequest callback.");
                try { comms.AcceptConnection(peer); } catch { }
            }

            pendingPeers.Remove(peer);
            validatedPeers.Add(peer);
            Action<IPeerToPeerSession, GameServiceUser>? onConn = _gnsOnConnectedField?.GetValue(self) as Action<IPeerToPeerSession, GameServiceUser>;
            onConn?.Invoke(comms, peer);
            _gnsSendServerHelloMethod?.Invoke(self, new object[] { peer });
        }
        catch (Exception ex)
        {
            RecordShieldCatch("GameServerNetworkingComponent.HandleClientHello", ex);
        }
    }

    public static bool EvictStaleServerPeer(object? serverNetworkingComp, GameServiceUser peer, string reason)
    {
        if (serverNetworkingComp == null)
            return false;

        try
        {
            var validatedPeers = _gnsValidatedPeersField?.GetValue(serverNetworkingComp) as HashSet<GameServiceUser>;
            var pendingPeers = _gnsPendingPeersField?.GetValue(serverNetworkingComp) as Dictionary<GameServiceUser, long>;
            var pendingClose = _gnsPendingCloseField?.GetValue(serverNetworkingComp) as Dictionary<GameServiceUser, long>;
            bool hadPeer = (validatedPeers != null && validatedPeers.Contains(peer))
                        || (pendingPeers != null && pendingPeers.ContainsKey(peer))
                        || (pendingClose != null && pendingClose.ContainsKey(peer));

            _gnsForgetPeerMethod?.Invoke(serverNetworkingComp, new object[] { peer });
            pendingClose?.Remove(peer);

            IPeerToPeerSession? comms = _gnsCommsField?.GetValue(serverNetworkingComp) as IPeerToPeerSession;
            if (comms != null)
            {
                try { comms.CloseConnection(peer); } catch { }
            }

            if (hadPeer)
            {
                _log($"[REJOIN-WATCHDOG] Cleaned up stale peer {peer} ({reason}).");
            }
            return hadPeer;
        }
        catch (Exception ex)
        {
            RecordShieldCatch("EvictStaleServerPeer", ex);
            return false;
        }
    }

    public static HashSet<GameServiceUser> GetValidatedServerPeersSnapshot(object? serverNetworkingComp)
    {
        var result = new HashSet<GameServiceUser>();
        if (serverNetworkingComp == null)
            return result;

        try
        {
            if (_gnsValidatedPeersField?.GetValue(serverNetworkingComp) is HashSet<GameServiceUser> validatedPeers)
            {
                foreach (GameServiceUser u in validatedPeers)
                    result.Add(u);
            }
        }
        catch
        {
        }
        return result;
    }

    // -------------------- MAP (M) CRASH SHIELD DETOURS --------------------

    private static ColonizationProgressModel DetourGetProgressForOwner(object self, IdentityId owner)
    {
        try
        {
            if (self != null && _colProgModelField?.GetValue(self) is ColonizationProgressModel model)
            {
                return model;
            }

            // Trigger throttled retry if _model is null on Client (without overlapping an in-flight sync)
            if (self is ColonizationProgressClientSessionComponent clientProg &&
                Volatile.Read(ref _syncProgressInFlight) == 0)
            {
                long now = Environment.TickCount64;
                long prev = Interlocked.Read(ref _lastProgressRetryTicks);
                if (now - prev > 3000L && Interlocked.CompareExchange(ref _lastProgressRetryTicks, now, prev) == prev)
                {
                    DetourSyncProgressModel(clientProg);
                }
            }

            return GetOrBuildFallbackProgressModel(self);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ColonizationProgressClientSessionComponent.GetProgressFor(IdentityId)", ex);
            return _fallbackProgressModel ??= new ColonizationProgressModel();
        }
    }

    private static SectorColonizationProgressModel BuildFallbackSectorModel(Guid sectorId, SectorStageDefinition? stage)
    {
        var fallback = new SectorColonizationProgressModel
        {
            State = SectorColonizationState.Unlocked,
            Stage = stage ?? _fallbackStageDef,
            ProgressValue = 0,
            ProgressMax = 1
        };
        _sectorModelIdProp ??= typeof(SectorColonizationProgressModel).GetProperty("SectorId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _sectorModelIdProp?.SetValue(fallback, sectorId);
        return fallback;
    }

    private static SectorColonizationProgressModel DetourGetProgressForSector(object self, IdentityId owner, SectorComponent sector)
    {
        ColonizationProgressModel model = DetourGetProgressForOwner(self, owner);
        try
        {
            SectorColonizationProgressModel? sectorModel = sector != null ? model.TryGetSector(sector) : null;
            if (sectorModel != null)
                return sectorModel;

            SectorsSessionComponent? sectors = _colProgSectorsField?.GetValue(self) as SectorsSessionComponent;
            SectorStageDefinition? defaultStage = sectors?.Definition?.Stages.FirstOrDefault();
            var fallback = BuildFallbackSectorModel(sector?.Id ?? Guid.Empty, defaultStage);
            model.Sectors.Add(fallback);
            return fallback;
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ColonizationProgressClientSessionComponent.GetProgressFor(IdentityId,Sector)", ex);
            return BuildFallbackSectorModel(sector?.Id ?? Guid.Empty, null);
        }
    }

    private static ColonizationProgressModel GetOrBuildFallbackProgressModel(object? self)
    {
        SectorsSessionComponent? sectors = self != null ? _colProgSectorsField?.GetValue(self) as SectorsSessionComponent : null;
        var model = _fallbackProgressModel ??= new ColonizationProgressModel();
        if (sectors != null)
        {
            SectorStageDefinition? defaultStage = sectors.Definition?.Stages.FirstOrDefault();
            foreach (SectorComponent s in sectors.Sectors)
            {
                if (model.TryGetSector(s) == null)
                {
                    model.Sectors.Add(BuildFallbackSectorModel(s.Id, defaultStage));
                }
            }
        }
        return model;
    }

    private static async void DetourSyncProgressModel(object self)
    {
        if (self is not ColonizationProgressClientSessionComponent comp)
            return;

        if (Interlocked.CompareExchange(ref _syncProgressInFlight, 1, 0) != 0)
            return;

        Keen.VRage.Library.Threading.TaskCompletionSource tcs;
        try
        {
            tcs = Keen.VRage.Library.Threading.TaskCompletionSource.Create("SE2CoopMod.SyncProgressModel");
            _colProgModelLoadedField?.SetValue(comp, tcs);
        }
        catch
        {
            Interlocked.Exchange(ref _syncProgressInFlight, 0);
            return;
        }

        try
        {
            ColonizationProgressModel? result = await ColonizationProgressServerSessionComponent.SyncProgressModel(comp);
            if (result != null)
            {
                _colProgModelField?.SetValue(comp, result);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ColonizationProgressClientSessionComponent.SyncProgressModel", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _syncProgressInFlight, 0);
            try
            {
                if (!tcs.Task.IsCompleted)
                    tcs.SetResult();
            }
            catch
            {
            }
        }
    }

    private static object? DetourGetPerPlayerDataCanon(object self, IntPtr canonTypeToken, IdentityId identity)
    {
        try
        {
            MethodBase? closedMethod = MethodBase.GetMethodFromHandle(RuntimeMethodHandle.FromIntPtr(canonTypeToken));
            Type? targetType = closedMethod?.IsGenericMethod == true ? closedMethod.GetGenericArguments().FirstOrDefault() : null;
            if (targetType == null)
                return null;

            Func<object, IdentityId, object?>? typedGetter;
            lock (_typedPerPlayerDispatch)
            {
                if (!_typedPerPlayerDispatch.TryGetValue(targetType, out typedGetter))
                {
                    typedGetter = (compObj, id) => LookupOrFallbackPerPlayerData(compObj, targetType, id);
                    _typedPerPlayerDispatch[targetType] = typedGetter;
                }
            }
            return typedGetter(self, identity);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("InProcessPerPlayerDataClientSessionComponent.GetPerPlayerData", ex);
            return null;
        }
    }

    private static object? LookupRealPerPlayerData(object self, Type dataType, IdentityId identity)
    {
        try
        {
            object? dataObj = _ppdDataField?.GetValue(self);
            object? listObj = dataObj == null ? null : (_ppdDataListProp?.GetValue(dataObj) ?? _ppdDataListField?.GetValue(dataObj));
            if (listObj is IEnumerable list)
            {
                foreach (object entry in list)
                {
                    if (entry == null) continue;
                    object? idVal = _ppdEntryIdProp?.GetValue(entry) ?? _ppdEntryIdField?.GetValue(entry);
                    if (idVal is IdentityId entryId && (long)entryId == (long)identity)
                    {
                        object? mapObj = _ppdEntryMapProp?.GetValue(entry) ?? _ppdEntryMapField?.GetValue(entry);
                        if (mapObj is IDictionary map && map.Contains(dataType))
                        {
                            return map[dataType];
                        }

                        object? itemsObj = _ppdEntryDataProp?.GetValue(entry) ?? _ppdEntryDataField?.GetValue(entry);
                        if (itemsObj is IEnumerable items)
                        {
                            foreach (object item in items)
                            {
                                if (item != null && dataType.IsInstanceOfType(item))
                                    return item;
                            }
                        }
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("LookupOrFallbackPerPlayerData", ex);
        }

        return null;
    }

    private static object? LookupOrFallbackPerPlayerData(object self, Type dataType, IdentityId identity)
    {
        object? real = LookupRealPerPlayerData(self, dataType, identity);
        if (real != null)
            return real;

        lock (_fallbackPerPlayerData)
        {
            if (!_fallbackPerPlayerData.TryGetValue(dataType, out object? fallback))
            {
                try
                {
                    fallback = Activator.CreateInstance(dataType, nonPublic: true)!;
                }
                catch
                {
                    fallback = RuntimeHelpers.GetUninitializedObject(dataType);
                }
                _fallbackPerPlayerData[dataType] = fallback;
                LogOnce("ppd_" + dataType.Name, $"[MapShield] Created fallback PerPlayerData<{dataType.Name}> while waiting for client replication (prevents M-map assertion crash).");
            }
            return fallback;
        }
    }

    // -------------------- CLIENT HAND DRILL ORE DETECTION & MAP DATA RECONCILER --------------------

    public static void ReconcileClientOreDetectorsAndMap(Session clientSession, Action<string> log)
    {
        if (clientSession == null || clientSession.IsUnloading)
            return;

        try
        {
            ClientPlayersSessionComponent? players = clientSession.TryGet<ClientPlayersSessionComponent>();
            Entity? localChar = players?.LocalPlayerController?.GetTopControllable<CharacterControllableComponent>()?.Entity;

            // 1. Ensure OreDetectionClientSessionComponent._localCharacter is up to date & activate equipped Hand Drill
            OreDetectionClientSessionComponent? oreDetSys = clientSession.TryGet<OreDetectionClientSessionComponent>();
            if (oreDetSys != null && _oreDetLocalCharField != null)
            {
                DEntity targetDEntity = localChar != null ? localChar.DEntity : DEntity.Empty;
                object? currentVal = _oreDetLocalCharField.GetValue(oreDetSys);
                if (currentVal is DEntity curDEntity && curDEntity != targetDEntity)
                {
                    _oreDetLocalCharField.SetValue(oreDetSys, targetDEntity);
                }
            }

            if (localChar != null)
            {
                var candidateTools = new List<Entity>(4);
                ToolsComponent? toolsComp = localChar.TryGet<ToolsComponent>();
                if (toolsComp != null)
                {
                    if (toolsComp.CurrentTool != null)
                        candidateTools.Add(toolsComp.CurrentTool);
                    if (toolsComp.LocalTool != null && !candidateTools.Contains(toolsComp.LocalTool))
                        candidateTools.Add(toolsComp.LocalTool);
                }

                HierarchyComponent? hierarchy = localChar.TryGet<HierarchyComponent>();
                if (hierarchy?.Children != null)
                {
                    foreach (Entity child in hierarchy.Children)
                    {
                        if (child != null && !candidateTools.Contains(child))
                            candidateTools.Add(child);
                    }
                }

                foreach (Entity toolEntity in candidateTools)
                {
                    OreDetectorToolClientComponent? drillComp = toolEntity.TryGet<OreDetectorToolClientComponent>();
                    OreDetectorComponent? detector = toolEntity.TryGet<OreDetectorComponent>();
                    ToolComponent? toolBase = toolEntity.TryGet<ToolComponent>();
                    if (drillComp == null || detector == null || toolBase == null)
                        continue;

                    bool shouldDetect = toolBase.CanRun;
                    bool hasTag = toolEntity.Data.Has<OreDetectionClientSessionComponent.DetectionEnabledTag>();

                    if (shouldDetect)
                    {
                        if (!hasTag)
                        {
                            toolEntity.Data.GetWritePtr<OreDetectionClientSessionComponent.DetectionEnabledTag>();
                            LogOnce($"drill_fix_{toolEntity.GetHashCode()}", $"[OreDetector-Fix] Enabled DetectionEnabledTag on joined client hand drill ({toolEntity}).");
                        }
                        if (!detector.Enabled)
                        {
                            detector.SetEnabledLocally(true);
                            LogOnce($"drill_on_{toolEntity.GetHashCode()}", $"[OreDetector-Fix] Activated OreDetectorComponent locally on hand drill (Range={detector.Range:F0}m).");
                        }
                    }
                    else
                    {
                        if (hasTag)
                        {
                            toolEntity.Data.TryRemove<OreDetectionClientSessionComponent.DetectionEnabledTag>();
                        }
                        if (detector.Enabled)
                        {
                            detector.SetEnabledLocally(false);
                        }
                    }
                }
            }

            // 2. Ensure ColonizationMapSessionComponent has non-null _discoveriesPlayerData & _gpsMarkersData
            if (players != null && players.LocalPlayerIdentity.IsValid())
            {
                ColonizationMapSessionComponent? colMap = clientSession.TryGet<ColonizationMapSessionComponent>();
                if (colMap != null)
                {
                    if (_colMapDiscDataField?.GetValue(colMap) == null)
                    {
                        IDiscoveries? discoveries = clientSession.TryGet<IDiscoveries>();
                        DiscoveriesPlayerData? dpd = discoveries?.GetDiscoveriesFor(players.LocalPlayerIdentity);
                        if (dpd != null)
                            _colMapDiscDataField?.SetValue(colMap, dpd);
                    }
                    if (_colMapGpsDataField?.GetValue(colMap) == null)
                    {
                        IPerPlayerData? ppd = clientSession.TryGet<IPerPlayerData>();
                        object? gps = ppd?.GetPerPlayerData<Keen.Game2.Simulation.GameSystems.GPS.GPSMarkersData>(players.LocalPlayerIdentity);
                        if (gps != null)
                            _colMapGpsDataField?.SetValue(colMap, gps);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ReconcileClientOreDetectorsAndMap", ex);
        }
    }

    // -------------------- ANALYTICS CRASH SHIELD DETOURS --------------------

    private static Vector3D? SafeGetAnalyticsPlayerPosition(AnalyticsSessionComponent self)
    {
        if (self == null)
            return null;

        try
        {
            var charLife = _analyticsCharLifeField?.GetValue(self) as CharacterLifeComponent;
            if (charLife != null && charLife.IsAlive)
            {
                return charLife.Data.GetWorldTransform().Position;
            }
            _analyticsCharLifeField?.SetValue(self, null);

            var players = _analyticsPlayersField?.GetValue(self) as ClientPlayersSessionComponent;
            var ctrl = players?.LocalPlayerController;
            var camEntity = ctrl?.CameraSystem?.RenderCameraEntity;
            if (camEntity == null)
                return null;

            return camEntity.Data.GetWorldTransform().Position;
        }
        catch (Exception ex)
        {
            RecordShieldCatch("AnalyticsSessionComponent.CurrentPlayerPosition", ex);
            return null;
        }
    }

    private static void DetourAnalyticsReportWorldEvent(
        AnalyticsSessionComponent self,
        WorldEvent analyticsEvent,
        bool updatePositionFromMetadata,
        Vector3D? sectorFieldPosition,
        (string Stage, float Progress)? sectorStageOverride,
        bool synchronous)
    {
        if (self == null || analyticsEvent == null)
            return;

        try
        {
            if (_analyticsWorldStartField?.GetValue(self) is not WorldStartEvent worldStartEvent)
                return;

            Vector3D? curPos = SafeGetAnalyticsPlayerPosition(self);
            if (updatePositionFromMetadata && curPos.HasValue)
            {
                self.UpdatePlayerPosition(curPos.Value);
            }

            EventGameMetadata metadata = (_analyticsGenMetaMethod?.Invoke(self, null) as EventGameMetadata) ?? new EventGameMetadata();
            if (updatePositionFromMetadata)
            {
                analyticsEvent.ArrayPosition = metadata.ArrayPosition;
            }
            worldStartEvent.ArrayPosition = analyticsEvent.ArrayPosition;

            Vector3D? pos = sectorFieldPosition ?? curPos;
            if (!pos.HasValue && analyticsEvent.ArrayPosition is { Length: >= 3 } arr && (arr[0] != 0f || arr[1] != 0f || arr[2] != 0f))
            {
                pos = new Vector3D(arr[0], arr[1], arr[2]);
            }

            if (pos.HasValue)
            {
                var sectors = _analyticsSectorsField?.GetValue(self) as SectorsSessionComponent;
                SectorComponent? sector = sectors?.TryGetSectorAt(pos.Value);
                worldStartEvent.Sector = sector?.Name ?? string.Empty;

                string fieldName = string.Empty;
                var fastTravel = _analyticsFastTravelField?.GetValue(self) as FastTravelSessionComponent;
                if (fastTravel != null)
                {
                    Vector3D p = pos.Value;
                    var box = new OrientedBoundingBoxD(in p, new Vector3D(0.5), Quaternion.Identity);
                    foreach (FastTravelFieldComponent field in fastTravel.Fields)
                    {
                        if (field != null && field.Contains(in box))
                        {
                            fieldName = field.Name ?? string.Empty;
                            break;
                        }
                    }
                }
                worldStartEvent.Field = fieldName;

                bool setStageFromProg = false;
                if (sector != null)
                {
                    var colProg = _analyticsColProgField?.GetValue(self) as IColonizationProgress;
                    if (colProg != null && colProg.IsReplicated)
                    {
                        SectorColonizationProgressModel? progressFor = colProg.GetProgressFor(colProg.GlobalOwner, sector);
                        if (progressFor != null)
                        {
                            worldStartEvent.SectorStage = progressFor.Stage?.DebugNameShort ?? string.Empty;
                            worldStartEvent.SectorProgression = progressFor.ProgressMax > 0
                                ? (float)progressFor.ProgressValue / progressFor.ProgressMax
                                : -1f;
                            setStageFromProg = true;
                        }
                    }
                }
                if (!setStageFromProg)
                {
                    worldStartEvent.SectorStage = string.Empty;
                    worldStartEvent.SectorProgression = -1f;
                }
            }
            else
            {
                worldStartEvent.Sector = string.Empty;
                worldStartEvent.Field = string.Empty;
                worldStartEvent.SectorStage = string.Empty;
                worldStartEvent.SectorProgression = -1f;
            }

            if (sectorStageOverride.HasValue)
            {
                worldStartEvent.SectorStage = sectorStageOverride.Value.Stage ?? string.Empty;
                worldStartEvent.SectorProgression = sectorStageOverride.Value.Progress;
            }

            analyticsEvent.InjectWorldData(worldStartEvent);
            var analyticsMgr = _analyticsManagerField?.GetValue(self) as AnalyticsManagerComponent;
            analyticsMgr?.ReportEvent(analyticsEvent, metadata, null, synchronous);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("AnalyticsSessionComponent.ReportWorldEvent", ex);
        }
    }

    // -------------------- PHYSICS DISCONNECT & FLORA BUNDLE DETOURS --------------------

    private static void DetourRigidBodyDestroy(RigidBodyComponent self)
    {
        if (self == null)
            return;

        try
        {
            if (_rbInitializedField?.GetValue(self) is true &&
                _rbPhysicsField?.GetValue(self) is IPhysics physics)
            {
                Scene? scene = self.Entity?.Scene;
                if (scene != null && !scene.IsEntityAlive(self.DEntity, Scene.EntityAliveStates.Materialized | Scene.EntityAliveStates.Dummy))
                {
                    RecordShieldCatch("RigidBodyComponent.Destroy (entity already removed from Scene)", null);
                    return;
                }
                physics.DestroyBody(self.DEntity);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("RigidBodyComponent.Destroy", ex);
        }
    }

    private static void DetourSplitToSyncAndParallelParts(
        EntityBundle bundle,
        BufferReference<(EntityObjectBuilder, int)> synchronousOut,
        BufferReference<(EntityObjectBuilder, int)> parallelOut)
    {
        if (bundle == null || bundle.RootBuilders.IsEmpty)
            return;

        for (int i = 0; i < bundle.RootBuilders.Length; i++)
        {
            EntityObjectBuilder entityObjectBuilder = bundle.RootBuilders[i];
            if (entityObjectBuilder == null)
                continue;

            if (entityObjectBuilder.Definition?.Types.Any(x => x.Name.Contains("Voxel") || x.Name.Contains("Flora")) == true)
            {
                synchronousOut.Add((entityObjectBuilder, i));
            }
            else
            {
                parallelOut.Add((entityObjectBuilder, i));
            }
        }
    }

    private static void DetourCharacterPhysicsDestroy(CharacterPhysicsComponent self)
    {
        if (self == null)
            return;

        try
        {
            if (_charConstraintField?.GetValue(self) is Keen.VRage.Physics.Constraints.IPhysicsConstraint constraint)
            {
                try
                {
                    if (_rbPhysicsField?.GetValue(self) is IPhysics physicsForConstraint)
                    {
                        physicsForConstraint.DestroyConstraint(constraint);
                    }
                }
                catch (Exception ex)
                {
                    RecordShieldCatch("CharacterPhysicsComponent.Destroy (DestroyConstraint)", ex);
                }
                _charConstraintField.SetValue(self, null);
            }

            DetourRigidBodyDestroy(self);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("CharacterPhysicsComponent.Destroy", ex);
        }
        finally
        {
            try
            {
                if (_charStateMachineField?.GetValue(self) is IDisposable stateMachine)
                {
                    stateMachine.Dispose();
                }
            }
            catch (Exception ex)
            {
                RecordShieldCatch("CharacterPhysicsComponent.Destroy (StateMachine.Dispose)", ex);
            }
        }
    }

    // -------------------- JOIN VIA CODE SAFE WRAPPER --------------------

    private static void DetourMainMenuJoinViaCode(MainMenuComponent self, SessionJoinCode joinCode)
    {
        if (self == null)
            return;

        if (_mainMenuDestroyedField?.GetValue(self) is true)
        {
            _log($"[JoinCodeShield] MainMenuComponent already destroyed, ignoring join code '{joinCode}'.");
            return;
        }

        if (Interlocked.CompareExchange(ref _joinViaCodeInFlight, 1, 0) != 0)
        {
            _log($"[JoinCodeShield] Join via code '{joinCode}' ignored because a join attempt is already in progress.");
            return;
        }

        _ = RunSafeJoinViaCodeAsync(self, joinCode);
    }

    private static async System.Threading.Tasks.Task RunSafeJoinViaCodeAsync(MainMenuComponent self, SessionJoinCode joinCode)
    {
        try
        {
            var gameSessions = _mainMenuGameSessionsField?.GetValue(self) as IGameSessionsService;
            var gameApp = _mainMenuGameAppField?.GetValue(self) as IGameApp;
            if (gameSessions == null || gameApp == null)
            {
                _log($"[JoinCodeShield] Missing _gameSessions or _gameApp for code '{joinCode}'.");
                return;
            }

            string codeStr = joinCode.ToString();
            _log($"[JoinCodeShield] Searching Steam lobby for join code '{codeStr}'...");

            GameSessionID? foundSession = await gameSessions.TryFindSessionByCode(joinCode);
            if ((object?)foundSession == null)
            {
                _log($"[JoinCodeShield] No lobby found matching join code '{codeStr}'.");
                return;
            }

            GameSessionID selectedSession = SelectBestMatchingLobby(foundSession, codeStr);
            if (_mainMenuDestroyedField?.GetValue(self) is true)
            {
                _log($"[JoinCodeShield] MainMenuComponent destroyed while searching for '{codeStr}', aborting join.");
                return;
            }

            _log($"[JoinCodeShield] Connecting to {selectedSession} for code '{codeStr}'...");
            await gameApp.LoadNetworkClientAsync(selectedSession);
        }
        catch (System.Threading.Tasks.TaskCanceledException)
        {
            _log($"[JoinCodeShield] Join via code '{joinCode}' was cancelled or rejected (handled cleanly without crash).");
        }
        catch (Exception ex)
        {
            RecordShieldCatch($"MainMenuComponent.JoinViaCode({joinCode})", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _joinViaCodeInFlight, 0);
        }
    }

    private static GameSessionID SelectBestMatchingLobby(GameSessionID fallbackSession, string codeStr)
    {
        try
        {
            if (_steamLobbyIdCtor == null || !SteamAPI.IsSteamRunning())
                return fallbackSession;

            CSteamID bestLobby = CSteamID.Nil;
            int bestScore = int.MinValue;

            for (int i = 0; i < 16; i++)
            {
                CSteamID lobbyId = SteamMatchmaking.GetLobbyByIndex(i);
                if (!lobbyId.IsValid() || !lobbyId.IsLobby())
                    break;

                string? lobbyCode = SteamMatchmaking.GetLobbyData(lobbyId, "code");
                if (!string.Equals(lobbyCode, codeStr, StringComparison.OrdinalIgnoreCase))
                    continue;

                int members = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
                int limit = SteamMatchmaking.GetLobbyMemberLimit(lobbyId);
                CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyId);

                int score = 0;
                if (owner != CSteamID.Nil)
                    score += 1000;
                if (members > 0)
                    score += 500 + Math.Min(members, 32);
                if (limit <= 0 || members < limit)
                    score += 200;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestLobby = lobbyId;
                }
            }

            if (bestLobby.IsValid() && bestLobby.IsLobby())
            {
                string fallbackStr = fallbackSession.ToString() ?? string.Empty;
                if (!fallbackStr.Contains(bestLobby.m_SteamID.ToString(), StringComparison.Ordinal))
                {
                    _log($"[JoinCodeShield] Replaced stale lobby candidate ({fallbackStr}) with live lobby {bestLobby} (score={bestScore}).");
                    return (GameSessionID)_steamLobbyIdCtor.Invoke(new object[] { bestLobby });
                }
            }
        }
        catch (Exception ex)
        {
            _log($"[JoinCodeShield] Lobby evaluation fallback: {ex.GetType().Name}: {ex.Message}");
        }

        return fallbackSession;
    }

    // -------------------- v2.2.4 TOOLBAR, INTERPOLATION & OOP TRANSPORT DETOURS --------------------

    private static void InstallToolbarMotionAndTransportDetours()
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        // Motion interpolation & 1-frame send cadence (eliminates jerky quantized player movement)
        try
        {
            if (_config.EnableMotionInterpolation)
            {
                if (!MotionInterpolationSettings.Instance.Interpolate)
                {
                    MotionInterpolationSettings.Instance.Interpolate = true;
                }
                _log($"[SyncBoost] MotionInterpolation={MotionInterpolationSettings.Instance.Interpolate}, SendIntervalFrames={ConstantDataSendFrequencyProvider.Instance.IntervalFrames}.");
            }
        }
        catch (Exception ex)
        {
            _log("[SyncBoost] Warning configuring motion interpolation: " + ex.Message);
        }

        // 10. Server-side InProcessPerPlayerDataSessionComponent.CreateData(Type[], IdentityId)
        // Populates DefaultToolbar for newly joined co-op players (vanilla PlayerToolbarServerSessionComponent.Init only runs on session start).
        try
        {
            Type srvPpdType = typeof(InProcessPerPlayerDataSessionComponent);
            _sessionCompSessionProp = typeof(SessionComponent).GetProperty("Session", anyInst);
            MethodInfo? getPerIdMethod = srvPpdType.GetMethod("GetPerIdentityData", anyInst);
            MethodInfo? createDataMethod = srvPpdType.GetMethod("CreateData", anyInst);
            MethodInfo? createDataRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourServerCreateData), anyStatic);

            Type tbSrvType = typeof(PlayerToolbarServerSessionComponent);
            _tbSrvConfigField = tbSrvType.GetField("_config", anyInst);
            _tbSrvPpdField = tbSrvType.GetField("_perPlayerData", anyInst);
            _tbSrvRemoveLockedMethod = tbSrvType.GetMethod("RemoveLockedTilesImpl", anyInst);

            if (getPerIdMethod != null && createDataMethod != null && createDataRepl != null)
            {
                var dm = new DynamicMethod(
                    "SE2Coop_SrvGetPerIdentityData",
                    typeof(void),
                    new[] { typeof(object), typeof(Type), typeof(IdentityId) },
                    srvPpdType.Module,
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, srvPpdType);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Call, getPerIdMethod);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
                _ppdSrvGetPerIdentityData = (Action<object, Type, IdentityId>)dm.CreateDelegate(typeof(Action<object, Type, IdentityId>));

                if (CoopDetour.PatchMethod(createDataMethod, createDataRepl, "InProcessPerPlayerDataSessionComponent.CreateData", _log))
                {
                    RuntimePatchesApplied++;
                }
            }
        }
        catch (Exception ex)
        {
            _log("[PATCH-ERR] Server CreateData toolbar detour setup failed: " + ex.Message);
        }

        // 11 & 12. OutOfProcessPeerTransport signal pre-filter & pairing-exception log suppression
        try
        {
            Assembly mpAsm = typeof(MotionInterpolationSettings).Assembly;
            Type? oopCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.OutOfProcessPeerTransportSessionComponent");
            Type? oopType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.OutOfProcessPeerTransport");
            _oopServerTransportType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Server.OutOfProcessServerPeerTransport");
            Type? mapperType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.NetworkIdMapper");

            if (oopCompType != null && oopType != null && mapperType != null)
            {
                // Pre-filter caches (FilterAndSendCommandBuffer)
                _oopSessionCompProp = oopType.GetProperty("SessionComponent", anyInst);
                _oopSessionCompField = oopType.GetField("SessionComponent", anyInst);
                _oopNetIdMapperField = oopCompType.GetField("NetworkIdMapper", anyInst);
                _oopPipelineField = oopType.GetField("_pipeline", anyInst);
                _oopGetOutboundFrameMethod = _oopPipelineField?.FieldType.GetMethod("GetOutboundFrame", anyInst);
                Type? frameRecType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.OutOfProcessFrameRecording");
                Type? recSigType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.RecordedSignal");
                Type? recArgType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.RecorderArg");
                Type? entityWrapType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.EntityWrapperHack");
                _oopFrameSignalsField = frameRecType?.GetField("Signals", anyInst);
                _recSignalArgsField = recSigType?.GetField("Arguments", anyInst);
                _recArgObjField = recArgType?.GetField("ObjectArg", anyInst);
                _recArgEntityWrapField = recArgType?.GetField("EntityWrapperHack", anyInst);
                _entityWrapEntityField = entityWrapType?.GetField("Entity", anyInst);

                MethodInfo? enqueueSignalMethod = oopType.GetMethod("EnqueueSignal", anyInst);
                if (enqueueSignalMethod != null && recSigType != null)
                {
                    var dm = new DynamicMethod(
                        "SE2Coop_OopEnqueueSignal",
                        typeof(void),
                        new[] { typeof(object), typeof(object) },
                        oopType.Module,
                        skipVisibility: true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, oopType);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Unbox_Any, recSigType);
                    il.Emit(OpCodes.Call, enqueueSignalMethod);
                    il.Emit(OpCodes.Ret);
                    _oopEnqueueSignalAction = (Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>));
                }

                MethodInfo? srvIsRep = _oopServerTransportType?.GetMethod("IsReplicated", anyInst);
                if (srvIsRep != null && _oopServerTransportType != null)
                {
                    var dm = new DynamicMethod(
                        "SE2Coop_SrvIsReplicated",
                        typeof(bool),
                        new[] { typeof(object), typeof(object) },
                        _oopServerTransportType.Module,
                        skipVisibility: true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, _oopServerTransportType);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Call, srvIsRep);
                    il.Emit(OpCodes.Ret);
                    _oopServerIsReplicatedFunc = (Func<object, object, bool>)dm.CreateDelegate(typeof(Func<object, object, bool>));
                }

                MethodInfo? mapperTryGetId = mapperType.GetMethod("TryGetId", anyInst);
                MethodInfo? mapperTryGetRet = mapperType.GetMethod("TryGetRetiredId", anyInst);
                if (mapperTryGetId != null && mapperTryGetRet != null)
                {
                    Type nullableNetId = mapperTryGetId.ReturnType;
                    MethodInfo? hasValGetter = nullableNetId.GetProperty("HasValue")?.GetGetMethod();
                    if (hasValGetter != null)
                    {
                        var dm = new DynamicMethod(
                            "SE2Coop_MapperHasIdOrRetired",
                            typeof(bool),
                            new[] { typeof(object), typeof(object) },
                            mapperType.Module,
                            skipVisibility: true);
                        ILGenerator il = dm.GetILGenerator();
                        LocalBuilder loc = il.DeclareLocal(nullableNetId);
                        Label retTrue = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, mapperType);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Callvirt, mapperTryGetId);
                        il.Emit(OpCodes.Stloc, loc);
                        il.Emit(OpCodes.Ldloca, loc);
                        il.Emit(OpCodes.Call, hasValGetter);
                        il.Emit(OpCodes.Brtrue_S, retTrue);

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, mapperType);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Callvirt, mapperTryGetRet);
                        il.Emit(OpCodes.Stloc, loc);
                        il.Emit(OpCodes.Ldloca, loc);
                        il.Emit(OpCodes.Call, hasValGetter);
                        il.Emit(OpCodes.Ret);

                        il.MarkLabel(retTrue);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Ret);
                        _mapperHasIdOrRetiredFunc = (Func<object, object, bool>)dm.CreateDelegate(typeof(Func<object, object, bool>));
                    }
                }

                MethodInfo? filterMethod = oopType.GetMethod("FilterAndSendCommandBuffer", anyInst);
                MethodInfo? filterRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourFilterAndSendCommandBuffer), anyStatic);
                if (filterMethod != null && filterRepl != null && _oopPipelineField != null && _oopGetOutboundFrameMethod != null &&
                    _oopFrameSignalsField != null && _oopEnqueueSignalAction != null &&
                    CoopDetour.PatchMethod(filterMethod, filterRepl, "OutOfProcessPeerTransport.FilterAndSendCommandBuffer", _log))
                {
                    RuntimePatchesApplied++;
                }

                // Inbound ProcessFromRemote caches (suppresses 23,758 NoMatchingLocalPairingException stack-trace stalls)
                MethodInfo? commGetter = oopCompType.GetProperty("Communication", anyInst)?.GetGetMethod(true);
                FieldInfo? rootReplayField = oopCompType.GetField("_rootReplayContext", anyInst);
                FieldInfo? replayField = oopCompType.GetField("_replayContext", anyInst);
                MethodInfo? overrideMethod = replayField?.FieldType.GetMethod("OverrideHandlers", anyInst);
                FieldInfo? transportsField = oopCompType.GetField("_transports", anyInst);
                FieldInfo? ctxField = oopType.GetField("_context", anyInst);
                MethodInfo? buildCtxMethod = oopType.GetMethod("BuildContexts", anyInst);
                Type? iRepMsgType = oopType.GetNestedType("IReplicationMessage", BindingFlags.NonPublic | BindingFlags.Public);
                Type? dataBatchType = oopType.GetNestedType("OutOfProcessDataBatch", BindingFlags.NonPublic | BindingFlags.Public);
                Type? sampledBatchType = oopType.GetNestedType("SampledDataBatch", BindingFlags.NonPublic | BindingFlags.Public);
                Type? iStoryType = mpAsm.GetType("Keen.VRage.Multiplayer.NetworkStories.IStoryData");
                MethodInfo? procRepMsg = oopType.GetMethod("ProcessReplicationMessage", anyInst);
                MethodInfo? procStory = oopType.GetMethod("ProcessStory", anyInst);
                MethodInfo? procSig = oopType.GetMethod("ProcessRecordedSignal", anyInst);
                MethodInfo? procData = oopType.GetMethod("ProcessIncomingData", anyInst);
                MethodInfo? procSampled = oopType.GetMethod("ProcessIncomingSampledData", anyInst);

                if (commGetter != null && rootReplayField != null && replayField != null && overrideMethod != null && transportsField != null &&
                    ctxField != null && buildCtxMethod != null &&
                    iRepMsgType != null && iStoryType != null && recSigType != null && dataBatchType != null && sampledBatchType != null &&
                    procRepMsg != null && procStory != null && procSig != null && procData != null && procSampled != null)
                {
                    // 1) Communication getter
                    var dmComm = new DynamicMethod("SE2Coop_OopGetComm", typeof(IPeerToPeerSession), new[] { typeof(object) }, oopCompType.Module, true);
                    ILGenerator ilComm = dmComm.GetILGenerator();
                    ilComm.Emit(OpCodes.Ldarg_0);
                    ilComm.Emit(OpCodes.Castclass, oopCompType);
                    ilComm.Emit(OpCodes.Callvirt, commGetter);
                    ilComm.Emit(OpCodes.Ret);
                    _oopCompGetCommFunc = (Func<object, IPeerToPeerSession?>)dmComm.CreateDelegate(typeof(Func<object, IPeerToPeerSession?>));

                    // 2) OverrideHandlers helper
                    var dmOvr = new DynamicMethod("SE2Coop_OopOverrideReplay", typeof(void), new[] { typeof(object) }, oopCompType.Module, true);
                    ILGenerator ilOvr = dmOvr.GetILGenerator();
                    Label doneOvr = ilOvr.DefineLabel();
                    LocalBuilder rootLoc = ilOvr.DeclareLocal(rootReplayField.FieldType);
                    ilOvr.Emit(OpCodes.Ldarg_0);
                    ilOvr.Emit(OpCodes.Castclass, oopCompType);
                    ilOvr.Emit(OpCodes.Ldfld, rootReplayField);
                    ilOvr.Emit(OpCodes.Stloc, rootLoc);
                    ilOvr.Emit(OpCodes.Ldloc, rootLoc);
                    ilOvr.Emit(OpCodes.Brfalse_S, doneOvr);
                    ilOvr.Emit(OpCodes.Ldarg_0);
                    ilOvr.Emit(OpCodes.Castclass, oopCompType);
                    ilOvr.Emit(OpCodes.Ldfld, replayField);
                    ilOvr.Emit(OpCodes.Ldloc, rootLoc);
                    ilOvr.Emit(OpCodes.Callvirt, overrideMethod);
                    ilOvr.MarkLabel(doneOvr);
                    ilOvr.Emit(OpCodes.Ret);
                    _oopCompOverrideReplayAction = (Action<object>)dmOvr.CreateDelegate(typeof(Action<object>));

                    // 3) _transports.TryGetValue helper
                    MethodInfo? tryGetValMethod = transportsField.FieldType.GetMethod("TryGetValue", BindingFlags.Public | BindingFlags.Instance);
                    if (tryGetValMethod != null)
                    {
                        var dmTr = new DynamicMethod("SE2Coop_OopTryGetTransport", typeof(object), new[] { typeof(object), typeof(GameServiceUser) }, oopCompType.Module, true);
                        ILGenerator ilTr = dmTr.GetILGenerator();
                        LocalBuilder outLoc = ilTr.DeclareLocal(oopType);
                        Label miss = ilTr.DefineLabel();
                        ilTr.Emit(OpCodes.Ldarg_0);
                        ilTr.Emit(OpCodes.Castclass, oopCompType);
                        ilTr.Emit(OpCodes.Ldfld, transportsField);
                        ilTr.Emit(OpCodes.Ldarg_1);
                        ilTr.Emit(OpCodes.Ldloca, outLoc);
                        ilTr.Emit(OpCodes.Callvirt, tryGetValMethod);
                        ilTr.Emit(OpCodes.Brfalse_S, miss);
                        ilTr.Emit(OpCodes.Ldloc, outLoc);
                        ilTr.Emit(OpCodes.Ret);
                        ilTr.MarkLabel(miss);
                        ilTr.Emit(OpCodes.Ldnull);
                        ilTr.Emit(OpCodes.Ret);
                        _oopCompTryGetTransportFunc = (Func<object, GameServiceUser, object?>)dmTr.CreateDelegate(typeof(Func<object, GameServiceUser, object?>));
                    }

                    // 4) SerializationContext builder helper
                    ConstructorInfo? serCtxCtor = typeof(SerializationContext).GetConstructor(
                        new[] { typeof(Stream), typeof(string), typeof(ServiceLocatorContext.Builder) });
                    if (serCtxCtor != null)
                    {
                        var dmCtx = new DynamicMethod("SE2Coop_OopCreateSerCtx", typeof(SerializationContext), new[] { typeof(object), typeof(Stream) }, oopType.Module, true);
                        ILGenerator ilCtx = dmCtx.GetILGenerator();
                        ilCtx.Emit(OpCodes.Ldarg_1);
                        ilCtx.Emit(OpCodes.Ldstr, "OOP Peer Transport Deserialize");
                        ilCtx.Emit(OpCodes.Ldarg_0);
                        ilCtx.Emit(OpCodes.Castclass, oopType);
                        ilCtx.Emit(OpCodes.Dup);
                        ilCtx.Emit(OpCodes.Ldfld, ctxField);
                        ilCtx.Emit(OpCodes.Call, buildCtxMethod);
                        ilCtx.Emit(OpCodes.Newobj, serCtxCtor);
                        ilCtx.Emit(OpCodes.Ret);
                        _oopCreateDeserializeCtxFunc = (Func<object, Stream, SerializationContext>)dmCtx.CreateDelegate(typeof(Func<object, Stream, SerializationContext>));
                    }

                    // 5) Chunk dispatcher helper
                    var dmDisp = new DynamicMethod("SE2Coop_OopDispatchChunk", typeof(void), new[] { typeof(object), typeof(object) }, oopType.Module, true);
                    ILGenerator ilD = dmDisp.GetILGenerator();
                    Label checkStory = ilD.DefineLabel();
                    Label checkSig = ilD.DefineLabel();
                    Label checkData = ilD.DefineLabel();
                    Label checkSampled = ilD.DefineLabel();
                    Label retD = ilD.DefineLabel();

                    ilD.Emit(OpCodes.Ldarg_1);
                    ilD.Emit(OpCodes.Isinst, iRepMsgType);
                    ilD.Emit(OpCodes.Dup);
                    ilD.Emit(OpCodes.Brfalse_S, checkStory);
                    LocalBuilder locRep = ilD.DeclareLocal(iRepMsgType);
                    ilD.Emit(OpCodes.Stloc, locRep);
                    ilD.Emit(OpCodes.Ldarg_0);
                    ilD.Emit(OpCodes.Castclass, oopType);
                    ilD.Emit(OpCodes.Ldloc, locRep);
                    ilD.Emit(procRepMsg.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, procRepMsg);
                    ilD.Emit(OpCodes.Ret);

                    ilD.MarkLabel(checkStory);
                    ilD.Emit(OpCodes.Pop);
                    ilD.Emit(OpCodes.Ldarg_1);
                    ilD.Emit(OpCodes.Isinst, iStoryType);
                    ilD.Emit(OpCodes.Dup);
                    ilD.Emit(OpCodes.Brfalse_S, checkSig);
                    LocalBuilder locStory = ilD.DeclareLocal(iStoryType);
                    ilD.Emit(OpCodes.Stloc, locStory);
                    ilD.Emit(OpCodes.Ldarg_0);
                    ilD.Emit(OpCodes.Castclass, oopType);
                    ilD.Emit(OpCodes.Ldloc, locStory);
                    ilD.Emit(procStory.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, procStory);
                    ilD.Emit(OpCodes.Ret);

                    ilD.MarkLabel(checkSig);
                    ilD.Emit(OpCodes.Pop);
                    ilD.Emit(OpCodes.Ldarg_1);
                    ilD.Emit(OpCodes.Isinst, recSigType);
                    ilD.Emit(OpCodes.Brfalse_S, checkData);
                    ilD.Emit(OpCodes.Ldarg_0);
                    ilD.Emit(OpCodes.Castclass, oopType);
                    ilD.Emit(OpCodes.Ldarg_1);
                    ilD.Emit(OpCodes.Unbox_Any, recSigType);
                    ilD.Emit(procSig.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, procSig);
                    ilD.Emit(OpCodes.Ret);

                    ilD.MarkLabel(checkData);
                    ilD.Emit(OpCodes.Ldarg_1);
                    ilD.Emit(OpCodes.Isinst, dataBatchType);
                    ilD.Emit(OpCodes.Dup);
                    ilD.Emit(OpCodes.Brfalse_S, checkSampled);
                    LocalBuilder locData = ilD.DeclareLocal(dataBatchType);
                    ilD.Emit(OpCodes.Stloc, locData);
                    ilD.Emit(OpCodes.Ldarg_0);
                    ilD.Emit(OpCodes.Castclass, oopType);
                    ilD.Emit(OpCodes.Ldloc, locData);
                    ilD.Emit(procData.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, procData);
                    ilD.Emit(OpCodes.Ret);

                    ilD.MarkLabel(checkSampled);
                    ilD.Emit(OpCodes.Pop);
                    ilD.Emit(OpCodes.Ldarg_1);
                    ilD.Emit(OpCodes.Isinst, sampledBatchType);
                    ilD.Emit(OpCodes.Dup);
                    ilD.Emit(OpCodes.Brfalse_S, retD);
                    LocalBuilder locSamp = ilD.DeclareLocal(sampledBatchType);
                    ilD.Emit(OpCodes.Stloc, locSamp);
                    ilD.Emit(OpCodes.Ldarg_0);
                    ilD.Emit(OpCodes.Castclass, oopType);
                    ilD.Emit(OpCodes.Ldloc, locSamp);
                    ilD.Emit(procSampled.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, procSampled);
                    ilD.Emit(OpCodes.Ret);

                    ilD.MarkLabel(retD);
                    ilD.Emit(OpCodes.Pop);
                    ilD.Emit(OpCodes.Ret);
                    _oopDispatchChunkAction = (Action<object, object>)dmDisp.CreateDelegate(typeof(Action<object, object>));

                    MethodInfo? procFromRemMethod = oopCompType.GetMethod("ProcessFromRemote", anyInst);
                    MethodInfo? procFromRemRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourOopProcessFromRemote), anyStatic);
                    if (_oopCompTryGetTransportFunc != null && _oopCreateDeserializeCtxFunc != null &&
                        procFromRemMethod != null && procFromRemRepl != null &&
                        CoopDetour.PatchMethod(procFromRemMethod, procFromRemRepl, "OutOfProcessPeerTransportSessionComponent.ProcessFromRemote", _log))
                    {
                        RuntimePatchesApplied++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log("[PATCH-ERR] OutOfProcess transport detour setup failed: " + ex.Message);
        }
    }

    private static void DetourServerCreateData(object self, Type[]? dataTypes, IdentityId identity)
    {
        if (self == null || dataTypes == null)
            return;

        if (_ppdSrvGetPerIdentityData != null)
        {
            for (int i = 0; i < dataTypes.Length; i++)
            {
                _ppdSrvGetPerIdentityData(self, dataTypes[i], identity);
            }
        }

        if (Array.IndexOf(dataTypes, typeof(ToolbarPerPlayerData)) >= 0 &&
            _sessionCompSessionProp?.GetValue(self) is Session srvSession)
        {
            EnsureServerToolbarForIdentity(srvSession, identity);
        }
    }

    private static void EnsureServerToolbarForIdentity(Session serverSession, IdentityId identity)
    {
        try
        {
            if (serverSession == null || serverSession.IsUnloading || !identity.IsValid())
                return;

            PlayerToolbarServerSessionComponent? tbSrv = serverSession.TryGet<PlayerToolbarServerSessionComponent>();
            if (tbSrv == null)
                return;

            var cfg = _tbSrvConfigField?.GetValue(tbSrv) as PlayerToolbarServerConfiguration;
            var ppd = _tbSrvPpdField?.GetValue(tbSrv) as IPerPlayerData;
            if (cfg?.DefaultToolbar == null || ppd == null)
                return;

            ToolbarPerPlayerData tbData = ppd.GetPerPlayerData<ToolbarPerPlayerData>(identity);
            if (tbData != null && tbData.ToolbarTiles.Count == 0)
            {
                cfg.DefaultToolbar.ResetToolbar(tbData);
                _tbSrvRemoveLockedMethod?.Invoke(tbSrv, new object[] { identity });
                _log($"[ToolbarFix] Initialized default toolbar on server for player {identity} ({tbData.ToolbarTiles.Count} rows).");
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("EnsureServerToolbarForIdentity", ex);
        }
    }

    public static void EnsureClientToolbarSynced(Session clientSession, Action<string> log)
    {
        try
        {
            if (clientSession == null || clientSession.IsUnloading)
                return;

            var tbState = clientSession.TryGet<PlayerToolbarStateSessionComponent>();
            var players = clientSession.TryGet<ClientPlayersSessionComponent>();
            var ppdCli = clientSession.TryGet<InProcessPerPlayerDataClientSessionComponent>();
            if (tbState == null || players == null || ppdCli == null || _tbCliDataField == null || _tbCliSyncTilesMethod == null)
                return;

            IdentityId localId = players.LocalPlayerIdentity;
            if (!localId.IsValid())
                return;

            if (LookupRealPerPlayerData(ppdCli, typeof(ToolbarPerPlayerData), localId) is not ToolbarPerPlayerData realData)
                return;

            object? currentData = _tbCliDataField.GetValue(tbState);
            bool needSwap = !ReferenceEquals(currentData, realData);
            bool emptyUi = tbState.Tiles.Count == 0 && realData.ToolbarTiles.Count > 0;
            if (!needSwap && !emptyUi)
                return;

            if (needSwap)
            {
                _tbCliDataField.SetValue(tbState, realData);
                if (!_hookedToolbarDataObjs.TryGetValue(realData, out _))
                {
                    _hookedToolbarDataObjs.Add(realData, tbState);
                    NotifyCollectionChangedEventHandler handler = (_, _) =>
                    {
                        try
                        {
                            _tbCliSyncTilesMethod.Invoke(tbState, null);
                        }
                        catch
                        {
                        }
                    };
                    realData.ToolbarTiles.CollectionChanged += handler;
                }
            }

            _tbCliSyncTilesMethod.Invoke(tbState, null);
            LogOnce("tb_resync_" + (long)localId, $"[ToolbarFix] Synced replicated ToolbarPerPlayerData to client HUD ({realData.ToolbarTiles.Count} rows).");
        }
        catch (Exception ex)
        {
            RecordShieldCatch("EnsureClientToolbarSynced", ex);
        }
    }

    private static void DetourFilterAndSendCommandBuffer(object self, object localCommandBuffer)
    {
        if (self == null || localCommandBuffer == null)
            return;

        try
        {
            object? pipeline = _oopPipelineField?.GetValue(self);
            if (pipeline == null || _oopGetOutboundFrameMethod == null || _oopFrameSignalsField == null || _oopEnqueueSignalAction == null)
                return;

            object? outboundFrame = _oopGetOutboundFrameMethod.Invoke(pipeline, new[] { localCommandBuffer });
            if (outboundFrame == null || _oopFrameSignalsField.GetValue(outboundFrame) is not IList signals || signals.Count == 0)
                return;

            bool isServer = _oopServerTransportType != null && _oopServerTransportType.IsInstanceOfType(self) && _oopServerIsReplicatedFunc != null;
            object? netMapper = null;
            if (isServer)
            {
                object? sessComp = _oopSessionCompProp?.GetValue(self) ?? _oopSessionCompField?.GetValue(self);
                if (sessComp != null)
                    netMapper = _oopNetIdMapperField?.GetValue(sessComp);
            }

            for (int i = 0; i < signals.Count; i++)
            {
                object? boxedSignal = signals[i];
                if (boxedSignal == null)
                    continue;

                if (isServer && ShouldFilterServerSignal(self, netMapper, boxedSignal))
                {
                    long total = Interlocked.Increment(ref _filteredServerSignalsCount);
                    MaybeLogRateLimited(ref _lastFilteredSignalSummaryTicks,
                        $"[NetPerf] Pre-filtered server signal(s) referencing unreplicated/removing entities (total={total}).");
                    continue;
                }

                _oopEnqueueSignalAction(self, boxedSignal);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("OutOfProcessPeerTransport.FilterAndSendCommandBuffer", ex);
        }
    }

    private static bool ShouldFilterServerSignal(object serverTransport, object? netMapper, object boxedSignal)
    {
        if (_recSignalArgsField?.GetValue(boxedSignal) is not IList args || args.Count == 0)
            return false;

        for (int i = 0; i < args.Count; i++)
        {
            object? arg = args[i];
            if (arg == null)
                continue;

            object? wrap = _recArgEntityWrapField?.GetValue(arg);
            if (wrap != null)
            {
                object? entityObj = _entityWrapEntityField?.GetValue(wrap);
                if (entityObj != null && !_oopServerIsReplicatedFunc!(serverTransport, entityObj))
                    return true;
            }

            object? objArg = _recArgObjField?.GetValue(arg);
            if (objArg != null)
            {
                bool isTracked = objArg is Entity || (netMapper != null && _mapperHasIdOrRetiredFunc != null && _mapperHasIdOrRetiredFunc(netMapper, objArg));
                if (isTracked && !_oopServerIsReplicatedFunc!(serverTransport, objArg))
                    return true;
            }
        }

        return false;
    }

    private static unsafe void DetourOopProcessFromRemote(object self)
    {
        if (self == null)
            return;

        try
        {
            IPeerToPeerSession? communication = _oopCompGetCommFunc?.Invoke(self);
            if (communication == null)
                return;

            _oopCompOverrideReplayAction?.Invoke(self);

            while (communication.TryReadNextMessage(1, out IPeerToPeerSession.Message message))
            {
                using (message)
                {
                    object? transport = _oopCompTryGetTransportFunc?.Invoke(self, message.RemotePeer);
                    if (transport == null)
                        continue;

                    ProcessOopPacket(transport, message.GetContents());
                }
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("OutOfProcessPeerTransportSessionComponent.ProcessFromRemote", ex);
        }
    }

    private static unsafe void ProcessOopPacket(object transport, ReadOnlySpan<byte> data)
    {
        if (_oopCreateDeserializeCtxFunc == null || _oopDispatchChunkAction == null)
            return;

        List<object> chunks = _oopDecodedChunksScratch ??= new List<object>(16);
        chunks.Clear();

        fixed (byte* ptr = data)
        {
            using UnmanagedMemoryStream stream = new UnmanagedMemoryStream(ptr, data.Length);
            using SerializationContext ctx = _oopCreateDeserializeCtxFunc(transport, stream);
            using BinaryArchiveReader reader = new BinaryArchiveReader(ctx);
            int count = reader.GetChunks().Count;
            for (int i = 0; i < count; i++)
            {
                string chunkName = i == 0 ? "[Main]" : i.ToString();
                try
                {
                    object item = reader.ReadChunk<object>(chunkName);
                    if (item != null)
                        chunks.Add(item);
                }
                catch (SerializationException ex) when (IsNoMatchingLocalPairing(ex))
                {
                    if (_config.SuppressPairingLogSpam)
                    {
                        long total = Interlocked.Increment(ref _suppressedPairingErrorsCount);
                        MaybeLogRateLimited(ref _lastPairingSummaryTicks,
                            $"[NetPerf] Suppressed {total} out-of-order network pairing skip(s) (prevents client micro-lags).");
                    }
                    else
                    {
                        Log.Default.Warning($"Transport unit failed network pairing, skipping: {ex}");
                    }
                }
            }
        }

        for (int i = 0; i < chunks.Count; i++)
        {
            _oopDispatchChunkAction(transport, chunks[i]);
        }
        chunks.Clear();
    }

    private static bool IsNoMatchingLocalPairing(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur.GetType().Name == "NoMatchingLocalPairingException")
                return true;
        }
        return false;
    }

    private static void MaybeLogRateLimited(ref long lastTicksField, string message)
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref lastTicksField);
        if (prev == 0 || now - prev >= 30_000)
        {
            if (Interlocked.CompareExchange(ref lastTicksField, now, prev) == prev)
            {
                _log(message);
            }
        }
    }
}

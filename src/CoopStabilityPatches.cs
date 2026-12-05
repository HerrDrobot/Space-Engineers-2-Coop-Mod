using System;
using System.Collections;
using System.Collections.Concurrent;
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
using Keen.Game2.Client.GameSystems.GPS;
using Keen.Game2.Client.GameSystems.OreDetection;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.RuntimeSystems;
using Keen.Game2.Client.RuntimeSystems.Analytics.SessionComponents;
using Keen.Game2.Client.RuntimeSystems.Analytics.SessionComponents.Events;
using Keen.Game2.Client.UI.HUD.Toolbar.ToolbarState;
using Keen.Game2.Client.WorldObjects.Character;
using Keen.Game2.Client.WorldObjects.ColonizationMap;
using Keen.Game2.Client.WorldObjects.Tools.Voxels;
using Keen.Game2.Client.WorldObjects.Voxels;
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
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Internal;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.DCS.Signals;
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
using Keen.VRage.Physics.BreakHandler;
using Keen.VRage.Physics.Colliders;
using Keen.VRage.Physics.Components;
using Keen.VRage.Physics.Data;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Components.Flora;
using Keen.VRage.Voxels.Definitions.Flora;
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
    private static bool _floraPhysicsPatchInstalled;
    private static bool _mainMenuJoinCodePatchesInstalled;
    private static bool _toolbarAndTransportPatchesInstalled;
    private static bool _floraDataTypesReserved;
    private static bool _reconnectPatchesInstalled;
    private static bool _steamClosePatched;
    private static bool _gcnPatchesInstalled;
    private static bool _windTurbinePatchInstalled;
    private static bool _transferItemPatchInstalled;
    private static bool _cocUpdatePatchInstalled;
    private static bool _toolStopHandlingPatchInstalled;
    private static bool _controlDataHookInstalled;
    private static bool _controlPanelSortGridsPatchInstalled;
    private static bool _attachControlPanelPatchInstalled;
    private static bool _planetDiscoverableRawMaterialsPatchInstalled;
    private static bool _toolsRenderShadowPatchInstalled;
    private static bool _detailModelToolbarPatchesInstalled;
    private static bool _buildingAnalyticsOnDeletePatchInstalled;
    private static bool _typeRegistryPatched;
    private static bool _internNamePatched;
    private static long _sessionGeneration = 1;

    private static long _crashShieldCaughtCount;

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
    private static readonly ConditionalWeakTable<object, Dictionary<(long IdentityId, Type DataType), object>> _fallbackPerPlayerData = new();
    private static readonly object _fallbackPerPlayerLock = new();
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

    // ReconnectComponent fast-relog crash shield caches
    private static FieldInfo? _reconnectSubNetCompField;
    private static FieldInfo? _reconnectLastSessionField;
    private static FieldInfo? _reconnectHandlingFlagField;
    private static MethodInfo? _reconnectOnDisconnectMethod;
    private static MethodInfo? _reconnectOnShutdownMethod;
    private static Type? _reconnectDisconnectSigType;
    private static Type? _reconnectShutdownSigType;
    private static Type? _reconnectDisconnectDelType;
    private static Type? _reconnectShutdownDelType;

    // PlanetFloraSectorPhysicsComponent & RigidBodyComponent init/physics-invariant caches
    private static Action<object, object>? _floraBaseRigidBodyInitAction;
    private static FieldInfo? _floraConfigField;
    private static FieldInfo? _floraColliderField;
    private static FieldInfo? _floraMaxSubCollidersField;
    private static FieldInfo? _floraPhysicsField;
    private static FieldInfo? _rbColliderField;
    private static Action<object>? _rbBaseDestroyAction;

    // TerminalInventoryInteraction.TransferItemAsync CrashShield (prevents NetworkStoryRemoteFaultException crash on client)
    private delegate Keen.VRage.Library.Threading.Task<(Keen.Game2.Simulation.WorldObjects.Items.ItemTransferResult Reason, Keen.VRage.Library.Mathematics.FixedPoint Amount, Keen.VRage.Library.Mathematics.FixedPoint Total)?> TransferItemOrigDelegate(
        object instance,
        Keen.Game2.Simulation.StreamedUI.Terminal.Inventories.InventoryModel targetInventory,
        Keen.Game2.Simulation.StreamedUI.Terminal.Inventories.InventoryItemModel movedItem,
        Keen.VRage.Library.Mathematics.FixedPoint? amount,
        int? targetSlot);
    private static TransferItemOrigDelegate? _origTransferItemAsync;

    // WindTurbineIndicatorComponent.UpdateState guard (prevents "Data not found" crash on FunctionalProperty replication)
    private delegate void WindTurbineUpdateState2Delegate(object instance, in Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.WindTurbineComponent.WindTurbineDynamicData dyn, Keen.VRage.DCS.Accessors.Optional<Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.WindTurbineComponent.WindTurbinePlacementData> placement);
    private static WindTurbineUpdateState2Delegate? _windTurbineUpdateState2;

    // ClientObservedCollection.UpdateFromRemote bounds-guard & CrashShield (prevents host/client FirstAssertionException on disconnect/leave)
    private static PropertyInfo? _cocSourceProp;
    private static FieldInfo? _cocReplicatingField;

    // ToolToolbarHandlerComponent.StopHandling deadlock/timeout guard (prevents ToolbarInputHandlerComponent._updatingTool from sticking true on joined clients)
    private static FieldInfo? _tthCurrentTileField;
    private static FieldInfo? _tthToolsField;
    private static FieldInfo? _tthDequipTaskField;

    // Real ControlData hook (CharacterMovementControlComponent.ApplyControlData_InvocationStub)
    private delegate void ApplyControlDataRunnerDelegate(IntPtr controlDataPtr, IntPtr lookOffsetPtr, IntPtr dirtyPtr);
    private static ApplyControlDataRunnerDelegate? _applyControlDataRunner;

    // ControlPanelTreeViewModel.SortGrids bounds-guard & CrashShield (prevents AvaloniaList<T>.Move ArgumentOutOfRangeException)
    private static FieldInfo? _cpTreeGridsField;
    private static PropertyInfo? _cpGridEntityIdProp;
    private static PropertyInfo? _cpGridDisplayNameProp;
    private static MethodInfo? _cpGridsMoveMethod;

    // ControlPanelViewModel.AttachControlPanelModel async NetworkStoryRemoteFaultException CrashShield
    private delegate Keen.VRage.Library.Threading.Task<Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelListModel?> AttachControlPanelOrigDelegate(
        object self,
        Keen.VRage.DCS.Components.Entity entity);
    private static AttachControlPanelOrigDelegate? _origAttachControlPanelModel;

    // PlanetDiscoverable.get_RawMaterials null-biome CrashShield (prevents MapScreen NullReferenceException on joined clients)
    private static FieldInfo? _pdRawMaterialsField;
    private static FieldInfo? _pdBiomeDefinitionField;
    private static PropertyInfo? _biomeMaterialMapProp;
    private static PropertyInfo? _matMapMappingsProp;

    // ToolsRenderAdapterComponent.OnToolCreated shadow-caster double-spawn guard (prevents FirstAssertionException on tool replication)
    private static FieldInfo? _traShadowCasterEnabledField;
    private static FieldInfo? _traShadowCasterRefField;
    private static FieldInfo? _traPerspectiveField;
    private static MethodInfo? _traTrySpawnShadowMethod;
    private static MethodInfo? _traTryDespawnShadowMethod;
    private static FieldInfo? _traHierarchyField;
    private static FieldInfo? _traDefinitionField;
    private static FieldInfo? _traToolsComponentField;
    private static PropertyInfo? _toolsComponentLocalToolProp;
    private static MethodInfo? _hierarchyRemoveChildMethod;
    private static MethodInfo? _dEntityTryRemoveTmtMethod;
    private static Type? _modelRenderBaseType;
    private static MethodInfo? _entityTryGetMethod;
    private static MethodInfo? _mrbSetHighlightOccluderMethod;
    private static MethodInfo? _mrbSetCharPerspectiveMethod;

    // DetailModelToolbarActionBase / BlockToolbarServerComponent.TryGetDetailModelType null-guard
    // Prevents NetworkIdMapper.Add -> ToString() -> Type.GetType(null) from aborting BlockToolbarModel replication packets!
    private static FieldInfo? _dmActionTypeStrField;
    private static PropertyInfo? _dmSetActionPropProp;
    private static PropertyInfo? _dmMethodActionMethodProp;

    // Pairing burst signature tracker (bounded at 128 signatures)
    private sealed class PairingSkipStat
    {
        public long Count;
        public long FirstTickMs;
        public long LastTickMs;
    }
    private static readonly Dictionary<string, PairingSkipStat> _pairingSkipStats = new();
    private static readonly object _pairingSkipLock = new();
    // GameClientNetworkingComponent 30s-hello-timeout & disposal safety caches
    private static FieldInfo? _gcnCommsField;
    private static FieldInfo? _gcnServerField;
    private static FieldInfo? _gcnReadyTcsField;
    private static FieldInfo? _gcnSnapshotReqField;
    private static FieldInfo? _gcnHandshakeStartField;
    private static FieldInfo? _gcnHandshakeTimeoutField;
    private static Action<object, Exception>? _gcnFaultHandshakeAction;
    private static MethodInfo? _gcnHandleMessageMethod;
    private static MethodInfo? _gcnOnConnReqMethod;
    private static MethodInfo? _gcnOnPeerFailMethod;

    // OutOfProcessPeerTransport pairing-spam suppression & unreplicated-signal pre-filter caches
    private delegate object? GetBindInstanceDelegate(IntPtr bindPtr);
    private static GetBindInstanceDelegate? _getOopCompBindInstance;
    private static Type? _oopServerTransportType;
    private static Func<object, object, bool>? _oopServerIsReplicatedFunc;
    private static PropertyInfo? _oopSessionCompProp;
    private static FieldInfo? _oopSessionCompField;
    private static PropertyInfo? _oopNetIdMapperProp;
    private static FieldInfo? _oopNetIdMapperField;
    private static Func<object, object, bool>? _mapperHasIdOrRetiredFunc;
    private static FieldInfo? _oopPipelineField;
    private static MethodInfo? _oopGetOutboundFrameMethod;
    private static FieldInfo? _oopFrameSignalsField;
    private static FieldInfo? _recSignalNameField;
    private static FieldInfo? _recSignalArgsField;
    private static FieldInfo? _recArgObjField;
    private static FieldInfo? _recArgEntityWrapField;
    private static FieldInfo? _entityWrapEntityField;
    private static Action<object, object>? _oopEnqueueSignalAction;
    private static Action<object, bool>? _oopDispatchBatchAction;
    private static FieldInfo? _oopSeqCommField;
    private static FieldInfo? _seqSignalsField;
    private static FieldInfo? _seqCompletedField;
    private static FieldInfo? _seqMovedField;
    private static FieldInfo? _seqOrderField;
    private static Func<object, IPeerToPeerSession?>? _oopCompGetCommFunc;
    private static Action<object>? _oopCompOverrideReplayAction;
    private static Func<object, GameServiceUser, object?>? _oopCompTryGetTransportFunc;
    private static FieldInfo? _oopCompTransportsField;
    private static MethodInfo? _oopCompAfterDispatchMethod;
    private static Func<object, Stream, SerializationContext>? _oopCreateDeserializeCtxFunc;
    private static Action<object, object>? _oopDispatchChunkAction;
    private static long _suppressedPairingErrorsCount;
    private static long _lastPairingSummaryTicks;
    private static long _filteredServerSignalsCount;
    private static long _lastFilteredSignalSummaryTicks;
    [ThreadStatic]
    private static List<object>? _oopDecodedChunksScratch;

    // OreDetection & MapClient caches & bounded diagnostic trackers
    private static FieldInfo? _oreDetLocalCharField;
    private static FieldInfo? _colMapDiscDataField;
    private static FieldInfo? _colMapGpsDataField;
    private static readonly Queue<string> _loggedOnceOrder = new();
    private static readonly HashSet<string> _loggedOnceKeys = new();
    private const int MaxLoggedOnceKeys = 512;
    private static readonly ConcurrentDictionary<string, ShieldSignatureStats> _shieldSignatures = new(StringComparer.Ordinal);

    private sealed class ShieldSignatureStats
    {
        public long Count;
        public long LastSummaryTicks;
    }

    internal static long CurrentSessionGeneration => Volatile.Read(ref _sessionGeneration);
    internal static long AdvanceSessionGeneration()
    {
        InvalidateAllPacketPumps();
        return Interlocked.Increment(ref _sessionGeneration);
    }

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

    [ThreadStatic]
    private static HashSet<Entity>? _subtreeVisited;

    public static void Initialize(CoopConfig config, Action<string> log)
    {
        _config = config;
        _log = log;
        CoopPerfDiagnostics.Enabled = config.EnablePerfDiagnostics;

        // Do NOT call TryPreReserveFloraPhysicsDataTypes() here: calling RuntimeComponentInfo.For / RuntimeDataInfo.Of
        // before ProjectManager & Render12 finish loading shifts TypeId<T> / DataInfoIndexer and breaks Render12 Scene queries.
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

    public static bool EnsureFloraPhysicsDataTypesReserved()
    {
        return TryPreReserveFloraPhysicsDataTypes();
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
            if (type.IsEnum || type.IsGenericTypeParameter)
                return true;

            if (type.IsConstructedGenericType)
            {
                Type[] genArgs = type.GetGenericArguments();
                for (int i = 0; i < genArgs.Length; i++)
                {
                    if (!DetourCanTypeNameBeSerialized(genArgs[i]))
                        return false;
                }
            }

            if (type.IsArray || type.IsPointer || type.IsByRef)
            {
                Type? elem = type.GetElementType();
                return elem != null && DetourCanTypeNameBeSerialized(elem);
            }

            if (ReflectionUtils.IsRuntimeAssembly(type.Assembly))
                return true;

            if (_hasSerializableMetadataFunc != null && _hasSerializableMetadataFunc(type))
                return true;

            if (typeof(ISerializable).IsAssignableFrom(type))
                return true;

            object? csi = GetCustomSerializerIndexer();
            if (csi != null && _csiIsSerializableFunc != null && _csiIsSerializableFunc(csi, type))
                return true;
        }
        catch
        {
        }

        return false;
    }

    public static void TryInstallLogWatcherFilter()
    {
        // Diagnostic suppression is disabled by default so real serialization, pairing, and transport errors remain visible.
    }

    public static void ScrubBenignDiagnosticReportOnExit()
    {
        // Do not scrub or hide DiagnosticReporter messages on shutdown.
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
            bool destroyFailed = false;
            if (validObjects.Count > 0)
            {
                if (_cliGetHandlerOpenMethod == null)
                {
                    RecordShieldCatch($"ProcessReplicationDestruction<{typeof(TObject).Name}> (missing GetHandler)", null);
                    destroyFailed = true;
                }
                else
                {
                    try
                    {
                        MethodInfo closedGetHandler = _cliGetHandlerOpenMethod.MakeGenericMethod(typeof(TObject));
                        object? handlerObj = closedGetHandler.Invoke(client, null);
                        if (handlerObj == null)
                        {
                            RecordShieldCatch($"ProcessReplicationDestruction<{typeof(TObject).Name}> (null handler)", null);
                            destroyFailed = true;
                        }
                        else
                        {
                            TObject[] arr = validObjects.ToArray();
                            destroyTask = InvokeDestroyObjectsAsync(handlerObj, typeof(TObject), arr);
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordShieldCatch($"DestroyObjectsAsync<{typeof(TObject).Name}>", ex);
                        destroyFailed = true;
                    }
                }
            }

            // Never emit a success BatchAck when local destruction failed; otherwise server and client diverge silently.
            if (!destroyFailed && _deferConfirmMethod != null)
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
        long totalCount = Interlocked.Increment(ref _crashShieldCaughtCount);
        string exName = ex?.GetType().Name ?? "StateGuard";
        string signature = $"{area}|{exName}";

        if (_shieldSignatures.Count > 256)
        {
            _shieldSignatures.Clear();
        }

        ShieldSignatureStats stats = _shieldSignatures.GetOrAdd(signature, _ => new ShieldSignatureStats());
        long sigCount = Interlocked.Increment(ref stats.Count);
        long nowTicks = DateTime.UtcNow.Ticks;
        long prevTicks = Interlocked.Read(ref stats.LastSummaryTicks);

        if (sigCount == 1)
        {
            Interlocked.Exchange(ref stats.LastSummaryTicks, nowTicks);
            string detail = ex != null ? ex.ToString() : "guarded invalid state";
            _log($"[CrashShield #{totalCount} sig={signature} hit=1] Caught in {area}: {detail}");
        }
        else if (nowTicks - prevTicks > TimeSpan.FromSeconds(30).Ticks &&
                 Interlocked.CompareExchange(ref stats.LastSummaryTicks, nowTicks, prevTicks) == prevTicks)
        {
            string shortMsg = ex != null ? $"{ex.GetType().Name}: {ex.Message}" : "guarded invalid state";
            _log($"[CrashShield #{totalCount} sig={signature} hits={sigCount}] Repeated in {area}: {shortMsg}");
        }
    }

    private static void LogOnce(string key, string message)
    {
        lock (_loggedOnceKeys)
        {
            if (!_loggedOnceKeys.Add(key))
                return;
            _loggedOnceOrder.Enqueue(key);
            while (_loggedOnceOrder.Count > MaxLoggedOnceKeys)
            {
                string evicted = _loggedOnceOrder.Dequeue();
                _loggedOnceKeys.Remove(evicted);
            }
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

                    if (!_steamClosePatched)
                    {
                        MethodInfo? closeMethod = p2pType.GetMethod("CloseConnection", BindingFlags.Public | BindingFlags.Instance);
                        MethodInfo? closeRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourSteamCloseConnection), BindingFlags.NonPublic | BindingFlags.Static);
                        if (closeMethod != null && closeRepl != null)
                        {
                            try { RuntimeHelpers.PrepareMethod(closeMethod.MethodHandle); } catch { }
                            if (CoopDetour.PatchMethod(closeMethod, closeRepl, "SteamPeerToPeerSession.CloseConnection", _log))
                            {
                                _steamClosePatched = true;
                                RuntimePatchesApplied++;
                            }
                        }
                    }
                }
            }

            // 1b. GameClientNetworkingComponent Poll / Destroy (30s hello-timeout disposal race)
            if (!_gcnPatchesInstalled && _config.EnableCrashShield)
            {
                const BindingFlags gcnAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                Type gcnType = typeof(Keen.Game2.OutOfProcess.GameClientNetworkingComponent);
                _gcnCommsField = gcnType.GetField("_comms", gcnAny);
                _gcnServerField = gcnType.GetField("_server", gcnAny);
                _gcnReadyTcsField = gcnType.GetField("_readyForSnapshotRequest", gcnAny);
                _gcnSnapshotReqField = gcnType.GetField("_snapshotRequest", gcnAny);
                _gcnHandshakeStartField = gcnType.GetField("_handshakeStartTick", gcnAny);
                _gcnHandshakeTimeoutField = gcnType.GetField("_handshakeTimeout", BindingFlags.NonPublic | BindingFlags.Static);
                _gcnHandleMessageMethod = gcnType.GetMethod("HandleMessage", gcnAny);
                _gcnOnConnReqMethod = gcnType.GetMethod("OnConnectionRequested", gcnAny);
                _gcnOnPeerFailMethod = gcnType.GetMethod("OnPeerConnectionFailed", gcnAny);

                MethodInfo? faultMethod = gcnType.GetMethod("FaultPendingHandshake", gcnAny);
                if (faultMethod != null)
                {
                    var dmFault = new DynamicMethod(
                        "SE2Coop_GcnFaultPendingHandshake",
                        typeof(void),
                        new[] { typeof(object), typeof(Exception) },
                        gcnType.Module,
                        skipVisibility: true);
                    ILGenerator ilF = dmFault.GetILGenerator();
                    ilF.Emit(OpCodes.Ldarg_0);
                    ilF.Emit(OpCodes.Castclass, gcnType);
                    ilF.Emit(OpCodes.Ldarg_1);
                    ilF.Emit(OpCodes.Call, faultMethod);
                    ilF.Emit(OpCodes.Ret);
                    _gcnFaultHandshakeAction = (Action<object, Exception>)dmFault.CreateDelegate(typeof(Action<object, Exception>));
                }

                MethodInfo? pollMethod = gcnType.GetMethod("Poll", gcnAny);
                MethodInfo? pollRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourGameClientPoll), BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo? pollStub = gcnType.GetMethod("Poll_InvocationStub", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo? pollStubRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourGameClientPollInvocationStub), BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo? destroyMethod = gcnType.GetMethod("Destroy", gcnAny | BindingFlags.DeclaredOnly);
                MethodInfo? destroyRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourGameClientDestroy), BindingFlags.NonPublic | BindingFlags.Static);

                bool pollOk = pollMethod != null && pollRepl != null && CoopDetour.PatchMethod(pollMethod, pollRepl, "GameClientNetworkingComponent.Poll", _log);
                if (pollOk) RuntimePatchesApplied++;

                bool stubOk = pollStub != null && pollStubRepl != null && CoopDetour.PatchMethod(pollStub, pollStubRepl, "GameClientNetworkingComponent.Poll_InvocationStub", _log);
                if (stubOk) RuntimePatchesApplied++;

                bool destroyOk = destroyMethod != null && destroyRepl != null && CoopDetour.PatchMethod(destroyMethod, destroyRepl, "GameClientNetworkingComponent.Destroy", _log);
                if (destroyOk) RuntimePatchesApplied++;

                if (pollOk && stubOk && destroyOk)
                {
                    _gcnPatchesInstalled = true;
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

            // 7. PlanetFloraSectorPhysicsComponent.Init + GameEntitySerializer.SplitToSyncAndParallelParts:
            // Reserve optional flora DEntity data slots ahead of EntityAllocator.BuildOne & guard PlanetFloraSectorPhysicsComponent.Init
            // so replicated PlanetFloraSector_ServerComposition entities never crash with DEntityContext.Set<T> NRE on clients.
            if (!_floraPhysicsPatchInstalled && _config.EnableCrashShield)
            {
                const BindingFlags pInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                Type floraPhysType = typeof(PlanetFloraSectorPhysicsComponent);
                Type rbType = typeof(RigidBodyComponent);
                _floraConfigField = floraPhysType.GetField("_floraConfiguration", pInst);
                _floraColliderField = floraPhysType.GetField("_floraCollider", pInst);
                _floraMaxSubCollidersField = floraPhysType.GetField("_maxSubColliders", pInst);
                _floraPhysicsField = rbType.GetField("_physics", pInst);
                _rbColliderField = rbType.GetField("_collider", pInst);
                _rbInitializedField = rbType.GetField("_initialized", pInst);

                MethodInfo? rbInitMethod = rbType.GetMethod("Init", pInst, null, new[] { typeof(RigidBodyComponentObjectBuilder) }, null);
                MethodInfo? rbDestroyMethod = rbType.GetMethod("Destroy", pInst | BindingFlags.DeclaredOnly);
                MethodInfo? floraInitMethod = floraPhysType.GetMethod("Init", pInst, null, new[] { typeof(PlanetFloraSectorPhysicsComponentObjectBuilder) }, null);
                MethodInfo? floraInitRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourPlanetFloraSectorPhysicsInit), BindingFlags.NonPublic | BindingFlags.Static);

                if (rbDestroyMethod != null)
                {
                    var dmRbDestroy = new DynamicMethod(
                        "SE2Coop_CallBaseRigidBodyDestroy",
                        typeof(void),
                        new[] { typeof(object) },
                        rbType.Module,
                        skipVisibility: true);
                    ILGenerator ilD = dmRbDestroy.GetILGenerator();
                    ilD.Emit(OpCodes.Ldarg_0);
                    ilD.Emit(OpCodes.Castclass, rbType);
                    ilD.Emit(OpCodes.Call, rbDestroyMethod);
                    ilD.Emit(OpCodes.Ret);
                    _rbBaseDestroyAction = (Action<object>)dmRbDestroy.CreateDelegate(typeof(Action<object>));
                }

                bool floraInitPatched = false;
                if (rbInitMethod != null && floraInitMethod != null && floraInitRepl != null)
                {
                    var dmRb = new DynamicMethod(
                        "SE2Coop_CallBaseRigidBodyInit",
                        typeof(void),
                        new[] { typeof(object), typeof(object) },
                        floraPhysType.Module,
                        skipVisibility: true);
                    ILGenerator ilRb = dmRb.GetILGenerator();
                    ilRb.Emit(OpCodes.Ldarg_0);
                    ilRb.Emit(OpCodes.Castclass, rbType);
                    ilRb.Emit(OpCodes.Ldarg_1);
                    ilRb.Emit(OpCodes.Castclass, typeof(RigidBodyComponentObjectBuilder));
                    ilRb.Emit(OpCodes.Call, rbInitMethod);
                    ilRb.Emit(OpCodes.Ret);
                    _floraBaseRigidBodyInitAction = (Action<object, object>)dmRb.CreateDelegate(typeof(Action<object, object>));

                    if (CoopDetour.PatchMethod(floraInitMethod, floraInitRepl, "PlanetFloraSectorPhysicsComponent.Init", _log))
                    {
                        RuntimePatchesApplied++;
                        floraInitPatched = true;
                    }
                }

                if (floraInitPatched)
                {
                    _floraPhysicsPatchInstalled = true;
                }
            }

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

            // 10-12. First-join DefaultToolbar initialization, motion interpolation & OOP transport pairing-spam / pre-filter
            if (!_toolbarAndTransportPatchesInstalled)
            {
                InstallToolbarMotionAndTransportDetours();
                _toolbarAndTransportPatchesInstalled = true;
            }

            // 13. ReconnectComponent fast-relog lifecycle & CrashShield
            // Prevents NRE on stale GameClient entity during UnsubscribeFromNetworking and resets session state deterministically on ClientConnected.
            if (!_reconnectPatchesInstalled && _config.EnableCrashShield)
            {
                Type? rcType = typeof(Keen.Game2.ReconnectComponent);
                _reconnectSubNetCompField = rcType.GetField("_subscribedNetworkingComponent", BindingFlags.NonPublic | BindingFlags.Instance);
                _reconnectLastSessionField = rcType.GetField("_lastNetworkSessionId", BindingFlags.NonPublic | BindingFlags.Instance);
                _reconnectHandlingFlagField = rcType.GetField("_handlingUnexpectedDisconnect", BindingFlags.NonPublic | BindingFlags.Instance);
                _reconnectOnDisconnectMethod = rcType.GetMethod("OnClientUnexpectedDisconnect", BindingFlags.NonPublic | BindingFlags.Instance);
                _reconnectOnShutdownMethod = rcType.GetMethod("OnServerShutdown", BindingFlags.NonPublic | BindingFlags.Instance);
                _reconnectDisconnectSigType = typeof(Keen.Game2.OutOfProcess.GameClientNetworkingComponent).GetNestedType("DisconnectedSignal", BindingFlags.Public | BindingFlags.NonPublic);
                _reconnectShutdownSigType = typeof(Keen.Game2.OutOfProcess.GameClientNetworkingComponent).GetNestedType("ServerShutdownSignal", BindingFlags.Public | BindingFlags.NonPublic);
                _reconnectDisconnectDelType = _reconnectDisconnectSigType?.GetNestedType("ExternalApi", BindingFlags.Public | BindingFlags.NonPublic);
                _reconnectShutdownDelType = _reconnectShutdownSigType?.GetNestedType("ExternalApi", BindingFlags.Public | BindingFlags.NonPublic);

                MethodInfo? unsubMethod = rcType.GetMethod("UnsubscribeFromNetworking", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? unsubRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourReconnectUnsubscribeFromNetworking), BindingFlags.NonPublic | BindingFlags.Static);
                if (unsubMethod != null && unsubRepl != null &&
                    CoopDetour.PatchMethod(unsubMethod, unsubRepl, "ReconnectComponent.UnsubscribeFromNetworking", _log))
                {
                    RuntimePatchesApplied++;
                }

                _reconnectPatchesInstalled = true;
            }

            // 14. WindTurbineIndicatorComponent.UpdateState() CrashShield
            if (!_windTurbinePatchInstalled && _config.EnableCrashShield)
            {
                Type? wtType = typeof(Keen.Game2.Client.WorldObjects.CubeBlocks.Production.WindTurbineIndicatorComponent);
                const BindingFlags wtAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                MethodInfo? wtUpdate0 = wtType.GetMethod("UpdateState", wtAny, null, Type.EmptyTypes, null);
                MethodInfo? wtUpdate2 = wtType.GetMethods(wtAny).FirstOrDefault(m => m.Name == "UpdateState" && m.GetParameters().Length == 2);
                MethodInfo? wtRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourWindTurbineUpdateState), BindingFlags.NonPublic | BindingFlags.Static);

                if (wtUpdate0 != null && wtUpdate2 != null && wtRepl != null)
                {
                    var dmWt = new DynamicMethod(
                        "SE2Coop_WindTurbineUpdateState2",
                        typeof(void),
                        new[]
                        {
                            typeof(object),
                            typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.WindTurbineComponent.WindTurbineDynamicData).MakeByRefType(),
                            typeof(Keen.VRage.DCS.Accessors.Optional<Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.WindTurbineComponent.WindTurbinePlacementData>)
                        },
                        wtType.Module,
                        skipVisibility: true);
                    ILGenerator ilWt = dmWt.GetILGenerator();
                    ilWt.Emit(OpCodes.Ldarg_0);
                    ilWt.Emit(OpCodes.Castclass, wtType);
                    ilWt.Emit(OpCodes.Ldarg_1);
                    ilWt.Emit(OpCodes.Ldarg_2);
                    ilWt.Emit(OpCodes.Call, wtUpdate2);
                    ilWt.Emit(OpCodes.Ret);
                    _windTurbineUpdateState2 = (WindTurbineUpdateState2Delegate)dmWt.CreateDelegate(typeof(WindTurbineUpdateState2Delegate));

                    if (CoopDetour.PatchMethod(wtUpdate0, wtRepl, "WindTurbineIndicatorComponent.UpdateState", _log))
                    {
                        RuntimePatchesApplied++;
                        _windTurbinePatchInstalled = true;
                    }
                }
            }

            // 15. TerminalInventoryInteraction.TransferItemAsync CrashShield (catches NetworkStoryRemoteFaultException from server)
            if (!_transferItemPatchInstalled && _config.EnableCrashShield)
            {
                Type? tiiType = typeof(Keen.Game2.Client.UI.TerminalScreen.TerminalInventoryInteraction);
                MethodInfo? transferMethod = tiiType.GetMethod("TransferItemAsync", BindingFlags.Public | BindingFlags.Instance);
                Type? smType = tiiType.GetNestedTypes(BindingFlags.NonPublic)
                    .FirstOrDefault(t => t.Name.StartsWith("<TransferItemAsync>d__", StringComparison.Ordinal));
                MethodInfo? transferRepl = typeof(TransferItemDetourTarget).GetMethod(nameof(TransferItemDetourTarget.Detour), BindingFlags.Public | BindingFlags.Instance);

                if (transferMethod != null && smType != null && transferRepl != null)
                {
                    Type retTaskType = transferMethod.ReturnType; // Keen.VRage.Library.Threading.Task<...>
                    Type builderType = smType.GetField("<>t__builder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.FieldType;
                    MethodInfo createBuilder = builderType.GetMethod("Create", BindingFlags.Public | BindingFlags.Static)!;
                    MethodInfo startBuilder = builderType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .First(m => m.Name == "Start" && m.IsGenericMethodDefinition)
                        .MakeGenericMethod(smType);
                    MethodInfo getTask = builderType.GetProperty("Task", BindingFlags.Public | BindingFlags.Instance)!.GetGetMethod()!;

                    var dmT = new DynamicMethod(
                        "SE2Coop_StartTransferItemAsync",
                        retTaskType,
                        new[]
                        {
                            typeof(object),
                            typeof(Keen.Game2.Simulation.StreamedUI.Terminal.Inventories.InventoryModel),
                            typeof(Keen.Game2.Simulation.StreamedUI.Terminal.Inventories.InventoryItemModel),
                            typeof(Keen.VRage.Library.Mathematics.FixedPoint?),
                            typeof(int?)
                        },
                        tiiType.Module,
                        skipVisibility: true);
                    ILGenerator ilT = dmT.GetILGenerator();
                    LocalBuilder smLoc = ilT.DeclareLocal(smType);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Initobj, smType);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Call, createBuilder);
                    ilT.Emit(OpCodes.Stfld, smType.GetField("<>t__builder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Ldarg_0);
                    ilT.Emit(OpCodes.Castclass, tiiType);
                    ilT.Emit(OpCodes.Stfld, smType.GetField("<>4__this", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Ldarg_1);
                    ilT.Emit(OpCodes.Stfld, smType.GetField("targetInventory", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Ldarg_2);
                    ilT.Emit(OpCodes.Stfld, smType.GetField("movedItem", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Ldarg_3);
                    ilT.Emit(OpCodes.Stfld, smType.GetField("amount", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Ldarg_S, (byte)4);
                    ilT.Emit(OpCodes.Stfld, smType.GetField("targetSlot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Ldc_I4_M1);
                    ilT.Emit(OpCodes.Stfld, smType.GetField("<>1__state", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Ldflda, smType.GetField("<>t__builder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Call, startBuilder);
                    ilT.Emit(OpCodes.Ldloca_S, smLoc);
                    ilT.Emit(OpCodes.Ldflda, smType.GetField("<>t__builder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilT.Emit(OpCodes.Call, getTask);
                    ilT.Emit(OpCodes.Ret);

                    _origTransferItemAsync = (TransferItemOrigDelegate)dmT.CreateDelegate(typeof(TransferItemOrigDelegate));
                    if (CoopDetour.PatchMethod(transferMethod, transferRepl, "TerminalInventoryInteraction.TransferItemAsync", _log))
                    {
                        RuntimePatchesApplied++;
                        _transferItemPatchInstalled = true;
                    }
                }
            }

            // 16. ClientObservedCollection.UpdateFromRemote bounds-guard & CrashShield
            // Prevents ArgumentOutOfRangeException -> NetworkStoryMethodBuilder.SetException -> FirstAssertionException crash when a player leaves/disconnects.
            if (!_cocUpdatePatchInstalled && _config.EnableCrashShield)
            {
                Type? cocType = typeof(Keen.VRage.Multiplayer.Replications.ObservableObjectReplicationSessionComponent)
                    .GetNestedType("ClientObservedCollection", BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo? updateFromRemoteMethod = cocType?.GetMethod("UpdateFromRemote", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? cocRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourClientObservedCollectionUpdateFromRemote), BindingFlags.NonPublic | BindingFlags.Static);
                if (cocType != null && updateFromRemoteMethod != null && cocRepl != null)
                {
                    _cocSourceProp = cocType.GetProperty("Source", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _cocReplicatingField = cocType.GetField("_isCurrentlyReplicatingChanges", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (CoopDetour.PatchMethod(updateFromRemoteMethod, cocRepl, "ClientObservedCollection.UpdateFromRemote", _log))
                    {
                        RuntimePatchesApplied++;
                        _cocUpdatePatchInstalled = true;
                    }
                }
            }

            // 17. ToolToolbarHandlerComponent.StopHandling deadlock/timeout guard
            // Prevents _dequipTask from hanging forever on joined clients when OnToolDestroyed never fires, which otherwise locks _updatingTool = true.
            if (!_toolStopHandlingPatchInstalled && _config.EnableCrashShield)
            {
                Type tthType = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolToolbarHandlerComponent);
                MethodInfo? stopMethod = tthType.GetMethod("StopHandling", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo? stopRepl = typeof(ToolStopHandlingDetourTarget).GetMethod(nameof(ToolStopHandlingDetourTarget.Detour), BindingFlags.Public | BindingFlags.Instance);
                if (stopMethod != null && stopRepl != null)
                {
                    _tthCurrentTileField = tthType.GetField("_currentTile", BindingFlags.NonPublic | BindingFlags.Instance);
                    _tthToolsField = tthType.GetField("_tools", BindingFlags.NonPublic | BindingFlags.Instance);
                    _tthDequipTaskField = tthType.GetField("_dequipTask", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (CoopDetour.PatchMethod(stopMethod, stopRepl, "ToolToolbarHandlerComponent.StopHandling", _log))
                    {
                        RuntimePatchesApplied++;
                        _toolStopHandlingPatchInstalled = true;
                    }
                }
            }

            // 18. CharacterMovementControlComponent.ApplyControlData_InvocationStub (real ControlData telemetry hook)
            if (!_controlDataHookInstalled)
            {
                Type cmcType = typeof(Keen.Game2.Client.WorldObjects.Character.CharacterMovementControlComponent);
                MethodInfo? applyMethod = cmcType.GetMethod("ApplyControlData", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo? applyStub = cmcType.GetMethod("ApplyControlData_InvocationStub", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo? applyStubRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourApplyControlDataInvocationStub), BindingFlags.NonPublic | BindingFlags.Static);
                if (applyMethod != null && applyStub != null && applyStubRepl != null)
                {
                    Type writableLookOffsetType = applyMethod.GetParameters()[1].ParameterType;
                    ConstructorInfo? writableCtor = writableLookOffsetType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                        .FirstOrDefault(c => c.GetParameters().Length == 2);
                    if (writableCtor != null)
                    {
                        var dmCd = new DynamicMethod(
                            "SE2Coop_ApplyControlDataRunner",
                            typeof(void),
                            new[] { typeof(IntPtr), typeof(IntPtr), typeof(IntPtr) },
                            cmcType.Module,
                            skipVisibility: true);
                        ILGenerator ilCd = dmCd.GetILGenerator();
                        ilCd.Emit(OpCodes.Ldarg_0);
                        ilCd.Emit(OpCodes.Ldarg_1);
                        ilCd.Emit(OpCodes.Ldarg_2);
                        ilCd.Emit(OpCodes.Newobj, writableCtor);
                        ilCd.Emit(OpCodes.Call, applyMethod);
                        ilCd.Emit(OpCodes.Ret);
                        _applyControlDataRunner = (ApplyControlDataRunnerDelegate)dmCd.CreateDelegate(typeof(ApplyControlDataRunnerDelegate));

                        if (CoopDetour.PatchMethod(applyStub, applyStubRepl, "CharacterMovementControlComponent.ApplyControlData_InvocationStub", _log))
                        {
                            RuntimePatchesApplied++;
                            _controlDataHookInstalled = true;
                        }
                    }
                }
            }

            // 19. ControlPanelTreeViewModel.SortGrids(EntityId) bounds-guard & CrashShield
            // Prevents AvaloniaList<T>.Move ArgumentOutOfRangeException when a grid is removed/replicated concurrently in Co-op.
            if (!_controlPanelSortGridsPatchInstalled && _config.EnableCrashShield)
            {
                Type cpTreeType = typeof(Keen.Game2.Client.UI.TerminalScreen.ControlPanel.ControlPanelTreeViewModel);
                MethodInfo? sortGridsMethod = cpTreeType.GetMethod(
                    "SortGrids",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    new[] { typeof(Keen.VRage.Multiplayer.SecureIds.EntityId) },
                    null);
                MethodInfo? sortGridsRepl = typeof(CoopStabilityPatches).GetMethod(
                    nameof(DetourControlPanelSortGrids),
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (sortGridsMethod != null && sortGridsRepl != null)
                {
                    _cpTreeGridsField = cpTreeType.GetField("_grids", BindingFlags.NonPublic | BindingFlags.Instance);
                    Type? gridVmType = _cpTreeGridsField?.FieldType.IsGenericType == true
                        ? _cpTreeGridsField.FieldType.GetGenericArguments()[0]
                        : null;
                    _cpGridEntityIdProp = gridVmType?.GetProperty("EntityId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _cpGridDisplayNameProp = gridVmType?.GetProperty("DisplayName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _cpGridsMoveMethod = _cpTreeGridsField?.FieldType.GetMethod("Move", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);

                    if (CoopDetour.PatchMethod(sortGridsMethod, sortGridsRepl, "ControlPanelTreeViewModel.SortGrids", _log))
                    {
                        RuntimePatchesApplied++;
                        _controlPanelSortGridsPatchInstalled = true;
                    }
                }
            }

            // 20. ControlPanelViewModel.AttachControlPanelModel(Entity) async NetworkStoryRemoteFaultException CrashShield
            // Prevents unhandled BinarySerializationException/NetworkStoryRemoteFaultException from crashing AttachedViewModel.RequestDisposable when opening Control Panel in Co-op.
            if (!_attachControlPanelPatchInstalled && _config.EnableCrashShield)
            {
                Type cpVmType = typeof(Keen.Game2.Client.UI.TerminalScreen.ControlPanel.ControlPanelViewModel);
                MethodInfo? attachMethod = cpVmType.GetMethod(
                    "AttachControlPanelModel",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    new[] { typeof(Keen.VRage.DCS.Components.Entity) },
                    null);
                Type? smType = attachMethod?.GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>()?.StateMachineType;
                MethodInfo? attachRepl = typeof(AttachControlPanelModelDetourTarget).GetMethod(
                    nameof(AttachControlPanelModelDetourTarget.Detour),
                    BindingFlags.Public | BindingFlags.Instance);

                if (attachMethod != null && smType != null && attachRepl != null)
                {
                    Type retTaskType = attachMethod.ReturnType;
                    Type builderType = smType.GetField("<>t__builder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.FieldType;
                    MethodInfo createBuilder = builderType.GetMethod("Create", BindingFlags.Public | BindingFlags.Static)!;
                    MethodInfo startBuilder = builderType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .First(m => m.Name == "Start" && m.IsGenericMethodDefinition)
                        .MakeGenericMethod(smType);
                    MethodInfo getTask = builderType.GetProperty("Task", BindingFlags.Public | BindingFlags.Instance)!.GetGetMethod()!;

                    var dmAcp = new DynamicMethod(
                        "SE2Coop_StartAttachControlPanelModel",
                        retTaskType,
                        new[] { typeof(object), typeof(Keen.VRage.DCS.Components.Entity) },
                        cpVmType.Module,
                        skipVisibility: true);
                    ILGenerator ilAcp = dmAcp.GetILGenerator();
                    LocalBuilder smLoc = ilAcp.DeclareLocal(smType);
                    ilAcp.Emit(OpCodes.Ldloca_S, smLoc);
                    ilAcp.Emit(OpCodes.Initobj, smType);
                    ilAcp.Emit(OpCodes.Ldloca_S, smLoc);
                    ilAcp.Emit(OpCodes.Call, createBuilder);
                    ilAcp.Emit(OpCodes.Stfld, smType.GetField("<>t__builder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilAcp.Emit(OpCodes.Ldloca_S, smLoc);
                    ilAcp.Emit(OpCodes.Ldarg_0);
                    ilAcp.Emit(OpCodes.Castclass, cpVmType);
                    ilAcp.Emit(OpCodes.Stfld, smType.GetField("<>4__this", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilAcp.Emit(OpCodes.Ldloca_S, smLoc);
                    ilAcp.Emit(OpCodes.Ldarg_1);
                    ilAcp.Emit(OpCodes.Stfld, smType.GetField("entity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilAcp.Emit(OpCodes.Ldloca_S, smLoc);
                    ilAcp.Emit(OpCodes.Ldc_I4_M1);
                    ilAcp.Emit(OpCodes.Stfld, smType.GetField("<>1__state", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilAcp.Emit(OpCodes.Ldloca_S, smLoc);
                    ilAcp.Emit(OpCodes.Ldflda, smType.GetField("<>t__builder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilAcp.Emit(OpCodes.Ldloca_S, smLoc);
                    ilAcp.Emit(OpCodes.Call, startBuilder);
                    ilAcp.Emit(OpCodes.Ldloca_S, smLoc);
                    ilAcp.Emit(OpCodes.Ldflda, smType.GetField("<>t__builder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!);
                    ilAcp.Emit(OpCodes.Call, getTask);
                    ilAcp.Emit(OpCodes.Ret);

                    _origAttachControlPanelModel = (AttachControlPanelOrigDelegate)dmAcp.CreateDelegate(typeof(AttachControlPanelOrigDelegate));
                    if (CoopDetour.PatchMethod(attachMethod, attachRepl, "ControlPanelViewModel.AttachControlPanelModel", _log))
                    {
                        RuntimePatchesApplied++;
                        _attachControlPanelPatchInstalled = true;
                    }
                }
            }

            // 21. PlanetDiscoverable.get_RawMaterials null-biome CrashShield
            // Prevents NullReferenceException when opening MapScreen on a joined client before PlanetDiscoverable._biomeDefinition is populated.
            if (!_planetDiscoverableRawMaterialsPatchInstalled && _config.EnableCrashShield)
            {
                Type pdType = typeof(Keen.Game2.Simulation.GameSystems.Discoveries.Discoverables.PlanetDiscoverable);
                MethodInfo? getRawMatMethod = pdType.GetProperty("RawMaterials", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(true);
                MethodInfo? getRawMatRepl = typeof(CoopStabilityPatches).GetMethod(
                    nameof(DetourPlanetDiscoverableGetRawMaterials),
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (getRawMatMethod != null && getRawMatRepl != null)
                {
                    _pdRawMaterialsField = pdType.GetField("_rawMaterials", BindingFlags.NonPublic | BindingFlags.Instance);
                    _pdBiomeDefinitionField = pdType.GetField("_biomeDefinition", BindingFlags.NonPublic | BindingFlags.Instance);
                    _biomeMaterialMapProp = _pdBiomeDefinitionField?.FieldType.GetProperty("MaterialMap", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _matMapMappingsProp = _biomeMaterialMapProp?.PropertyType.GetProperty("MaterialMappings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                    if (CoopDetour.PatchMethod(getRawMatMethod, getRawMatRepl, "PlanetDiscoverable.get_RawMaterials", _log))
                    {
                        RuntimePatchesApplied++;
                        _planetDiscoverableRawMaterialsPatchInstalled = true;
                    }
                }
            }

            // 22. ToolsRenderAdapterComponent.OnToolCreated shadow-caster double-spawn guard
            // Prevents FirstAssertionException ("Tool shadow caster already spawned") when replicated tools arrive before previous shadow caster despawned.
            if (!_toolsRenderShadowPatchInstalled && _config.EnableCrashShield)
            {
                Type traType = typeof(Keen.Game2.Client.WorldObjects.Character.ToolsRenderAdapterComponent);
                MethodInfo? onToolCreatedMethod = traType.GetMethod("OnToolCreated", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? onToolCreatedRepl = typeof(CoopStabilityPatches).GetMethod(
                    nameof(DetourToolsRenderOnToolCreated),
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (onToolCreatedMethod != null && onToolCreatedRepl != null)
                {
                    _traShadowCasterEnabledField = traType.GetField("_toolFirstPersonShadowCasterEnabled", BindingFlags.NonPublic | BindingFlags.Instance);
                    _traShadowCasterRefField = traType.GetField("_firstPersonToolShadowCaster", BindingFlags.NonPublic | BindingFlags.Instance);
                    _traPerspectiveField = traType.GetField("_toolPerspective", BindingFlags.NonPublic | BindingFlags.Instance);
                    _traTrySpawnShadowMethod = traType.GetMethod("TrySpawnFirstPersonToolShadowCaster", BindingFlags.NonPublic | BindingFlags.Instance);
                    _traTryDespawnShadowMethod = traType.GetMethod("TryDespawnFirstPersonToolShadowCaster", BindingFlags.NonPublic | BindingFlags.Instance);
                    _traHierarchyField = traType.GetField("_hierarchyComponent", BindingFlags.NonPublic | BindingFlags.Instance);
                    _traDefinitionField = traType.GetField("_definition", BindingFlags.NonPublic | BindingFlags.Instance);
                    _traToolsComponentField = traType.GetField("_toolsComponent", BindingFlags.NonPublic | BindingFlags.Instance);
                    _toolsComponentLocalToolProp = _traToolsComponentField?.FieldType.GetProperty("LocalTool", BindingFlags.Public | BindingFlags.Instance);
                    _hierarchyRemoveChildMethod = _traHierarchyField?.FieldType.GetMethod("RemoveChild", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Entity) }, null);
                    Type? tmtType = typeof(Keen.Game2.Client.WorldObjects.Character.ToolsRenderAdapterComponent).GetNestedType("TransformMimicTarget", BindingFlags.Public | BindingFlags.NonPublic);
                    if (tmtType != null)
                    {
                        _dEntityTryRemoveTmtMethod = typeof(Entity).GetProperty("Data", BindingFlags.Public | BindingFlags.Instance)?.PropertyType
                            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                            .FirstOrDefault(m => m.Name == "TryRemove" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                            ?.MakeGenericMethod(tmtType);
                    }

                    MethodInfo? despawnRepl = typeof(CoopStabilityPatches).GetMethod(
                        nameof(DetourToolsRenderTryDespawnShadowCaster),
                        BindingFlags.NonPublic | BindingFlags.Static);
                    if (_traTryDespawnShadowMethod != null && despawnRepl != null &&
                        CoopDetour.PatchMethod(_traTryDespawnShadowMethod, despawnRepl, "ToolsRenderAdapterComponent.TryDespawnFirstPersonToolShadowCaster", _log))
                    {
                        RuntimePatchesApplied++;
                    }

                    _modelRenderBaseType = AppDomain.CurrentDomain.GetAssemblies()
                        .Select(a => a.GetType("Keen.VRage.Render.Components.ModelRenderBaseComponent", throwOnError: false))
                        .FirstOrDefault(t => t != null);
                    if (_modelRenderBaseType != null)
                    {
                        _entityTryGetMethod = typeof(Entity).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                            .FirstOrDefault(m => m.Name == "TryGet" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                            ?.MakeGenericMethod(_modelRenderBaseType);
                        _mrbSetHighlightOccluderMethod = _modelRenderBaseType.GetMethod("SetHighlightOccluder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _mrbSetCharPerspectiveMethod = _modelRenderBaseType.GetMethod("SetCharacterPerspective", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }

                    MethodInfo? setEnabledMethod = traType.GetMethod("SetFirstPersonToolShadowCasterEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo? setEnabledRepl = typeof(CoopStabilityPatches).GetMethod(
                        nameof(DetourToolsRenderSetFirstPersonShadowCasterEnabled),
                        BindingFlags.NonPublic | BindingFlags.Static);
                    if (setEnabledMethod != null && setEnabledRepl != null &&
                        CoopDetour.PatchMethod(setEnabledMethod, setEnabledRepl, "ToolsRenderAdapterComponent.SetFirstPersonToolShadowCasterEnabled", _log))
                    {
                        RuntimePatchesApplied++;
                    }

                    if (CoopDetour.PatchMethod(onToolCreatedMethod, onToolCreatedRepl, "ToolsRenderAdapterComponent.OnToolCreated", _log))
                    {
                        RuntimePatchesApplied++;
                        _toolsRenderShadowPatchInstalled = true;
                    }
                }
            }

            // 23-24. BlockToolbarServerComponent.TryGetDetailModelType & DetailModel*ToolbarAction.ToString() null-guards
            // Prevents NetworkIdMapper.Add -> ToString() -> Type.GetType(null) ArgumentNullException from dropping the entire BlockToolbarModel replication packet!
            if (!_detailModelToolbarPatchesInstalled)
            {
                MethodInfo? tryGetDmMethod = typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarServerComponent)
                    .GetMethod("TryGetDetailModelType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo? tryGetDmRepl = typeof(CoopStabilityPatches).GetMethod(
                    nameof(DetourTryGetDetailModelType),
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (tryGetDmMethod != null && tryGetDmRepl != null &&
                    CoopDetour.PatchMethod(tryGetDmMethod, tryGetDmRepl, "BlockToolbarServerComponent.TryGetDetailModelType", _log))
                {
                    RuntimePatchesApplied++;
                }

                Type? dmBaseType = typeof(Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelToolbarActionBase);
                _dmActionTypeStrField = dmBaseType.GetField("_detailModelType", BindingFlags.NonPublic | BindingFlags.Instance);
                Assembly simAsm = dmBaseType.Assembly;
                Type? dmSetType = simAsm.GetType("Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelSetToolbarAction");
                Type? dmBtnType = simAsm.GetType("Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelButtonToolbarAction");
                Type? dmTogType = simAsm.GetType("Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelToggleToolbarAction");
                _dmSetActionPropProp = dmSetType?.GetProperty("Property", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _dmMethodActionMethodProp = (dmBtnType ?? dmTogType)?.GetProperty("Method", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? dmBtnType?.BaseType?.GetProperty("Method", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                MethodInfo? toStrRepl = typeof(CoopStabilityPatches).GetMethod(
                    nameof(DetourDetailModelToolbarActionToString),
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (toStrRepl != null)
                {
                    foreach (Type? actType in new[] { dmSetType, dmBtnType, dmTogType })
                    {
                        MethodInfo? ts = actType?.GetMethod("ToString", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                        if (ts != null && CoopDetour.PatchMethod(ts, toStrRepl, $"{actType!.Name}.ToString", _log))
                        {
                            RuntimePatchesApplied++;
                        }
                    }
                }
                _detailModelToolbarPatchesInstalled = true;
            }

            // 25. BuildingAnalyticsSessionComponent.OnDeleteBlock CrashShield
            // Prevents async void NetworkStoryRemoteFaultException when deleting blocks in Co-op.
            if (!_buildingAnalyticsOnDeletePatchInstalled && _config.EnableCrashShield)
            {
                Type baType = typeof(Keen.Game2.Client.RuntimeSystems.Analytics.SessionComponents.BuildingAnalyticsSessionComponent);
                MethodInfo? onDelMethod = baType.GetMethod("OnDeleteBlock", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo? onDelRepl = typeof(CoopStabilityPatches).GetMethod(
                    nameof(DetourBuildingAnalyticsOnDeleteBlock),
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (onDelMethod != null && onDelRepl != null &&
                    CoopDetour.PatchMethod(onDelMethod, onDelRepl, "BuildingAnalyticsSessionComponent.OnDeleteBlock", _log))
                {
                    RuntimePatchesApplied++;
                    _buildingAnalyticsOnDeletePatchInstalled = true;
                }
            }
        }
        catch (Exception ex)
        {
            _log("[PATCH-ERR] InstallGameplayAndRejoinDetours failed: " + ex);
        }
    }

    // -------------------- STEAM P2P & SERVER REJOIN DETOURS --------------------

    // Instance-ABI bridge: TerminalInventoryInteraction.TransferItemAsync returns a 16-byte struct Task<...>,
    // so on Windows x64 ABI `this` is in RCX and the hidden return buffer is in RDX.
    // A static detour would swap RCX/RDX and cause an immediate native AccessViolationException.
    private static void DetourControlPanelSortGrids(object self, Keen.VRage.Multiplayer.SecureIds.EntityId mainEntity)
    {
        try
        {
            if (self == null || _cpTreeGridsField?.GetValue(self) is not IList grids)
                return;

            int count = grids.Count;
            if (count <= 1)
                return;

            int startIdx = 0;
            if (_cpGridEntityIdProp != null)
            {
                int mainIdx = -1;
                for (int i = 0; i < count; i++)
                {
                    object? item = grids[i];
                    if (item == null)
                        continue;
                    try
                    {
                        if (_cpGridEntityIdProp.GetValue(item) is Keen.VRage.Multiplayer.SecureIds.EntityId eid && eid.Equals(mainEntity))
                        {
                            mainIdx = i;
                            break;
                        }
                    }
                    catch
                    {
                        // Disposed/uninitialized ControlPanelGridViewModel with null Model
                    }
                }

                if (mainIdx > 0 && mainIdx < count)
                {
                    SafeMoveListItem(grids, mainIdx, 0);
                    startIdx = 1;
                }
                else if (mainIdx == 0)
                {
                    startIdx = 1;
                }
            }

            if (_cpGridDisplayNameProp != null && count - startIdx > 1)
            {
                // Selection sort with bounded Move() preserves AvaloniaList change notifications without OOB risk.
                for (int targetIdx = startIdx; targetIdx < count - 1; targetIdx++)
                {
                    int bestIdx = targetIdx;
                    string bestName = _cpGridDisplayNameProp.GetValue(grids[targetIdx]) as string ?? string.Empty;
                    for (int scanIdx = targetIdx + 1; scanIdx < count; scanIdx++)
                    {
                        string scanName = _cpGridDisplayNameProp.GetValue(grids[scanIdx]) as string ?? string.Empty;
                        if (StringComparer.OrdinalIgnoreCase.Compare(scanName, bestName) < 0)
                        {
                            bestIdx = scanIdx;
                            bestName = scanName;
                        }
                    }
                    if (bestIdx != targetIdx)
                    {
                        SafeMoveListItem(grids, bestIdx, targetIdx);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ControlPanelTreeViewModel.SortGrids", ex);
        }
    }

    private static void SafeMoveListItem(IList list, int oldIndex, int newIndex)
    {
        int count = list.Count;
        if (oldIndex < 0 || oldIndex >= count || newIndex < 0 || newIndex >= count || oldIndex == newIndex)
            return;

        if (_cpGridsMoveMethod != null)
        {
            _cpGridsMoveMethod.Invoke(list, new object[] { oldIndex, newIndex });
            return;
        }

        object? item = list[oldIndex];
        list.RemoveAt(oldIndex);
        if (newIndex > list.Count)
            newIndex = list.Count;
        list.Insert(newIndex, item);
    }
    private static Type? DetourTryGetDetailModelType(string? detailModel)
    {
        if (string.IsNullOrWhiteSpace(detailModel))
            return null;

        try
        {
            Type? type = Type.GetType(detailModel, throwOnError: false);
            return type != null && type.IsAssignableTo(typeof(Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails.BlockDetailModel))
                ? type
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string DetourDetailModelToolbarActionToString(object self)
    {
        if (self == null)
            return string.Empty;

        string typeName = self.GetType().Name;
        try
        {
            // During NetworkIdMapper.Add deserialization, _detailModelType is still null.
            // Do NOT call get_Property()/get_Method() yet, or _detailModel/_property gets cached as null!
            string? dmTypeStr = _dmActionTypeStrField?.GetValue(self) as string;
            if (string.IsNullOrWhiteSpace(dmTypeStr))
                return typeName + "(pending)";

            if (_dmSetActionPropProp != null && _dmSetActionPropProp.DeclaringType?.IsInstanceOfType(self) == true)
            {
                if (_dmSetActionPropProp.GetValue(self) is PropertyInfo prop)
                    return $"Set {prop.Name} ({prop.PropertyType})";
            }
            if (_dmMethodActionMethodProp != null && _dmMethodActionMethodProp.DeclaringType?.IsInstanceOfType(self) == true)
            {
                if (_dmMethodActionMethodProp.GetValue(self) is MethodInfo meth)
                    return $"{typeName} {meth.Name}";
            }
            return typeName;
        }
        catch
        {
            return typeName;
        }
    }

    private static void DetourBuildingAnalyticsOnDeleteBlock(
        object self,
        Entity entity,
        Keen.Game2.Client.GameSystems.BlockPlacement.BlockPlacer.BlockPlacerEntityComponent.DeletedBlocksData data)
    {
        // Guarded telemetry hook: prevents unhandled async void NetworkStoryRemoteFaultException when deleting blocks in Co-op.
    }

    private static void DetourToolsRenderTryDespawnShadowCaster(object self, Entity? actualTool)
    {
        if (self == null)
            return;

        try
        {
            if (_traShadowCasterRefField?.GetValue(self) is not Keen.VRage.Core.Game.Utils.WeakEntityReference casterRef)
                return;

            Entity? entity = casterRef.Entity;
            if (entity == null)
                return;

            if (actualTool != null && actualTool.Scene != null && _dEntityTryRemoveTmtMethod != null)
            {
                foreach (Entity descendant in actualTool.GetDescendants(includeRoot: false))
                {
                    if (descendant?.Scene != null)
                        _dEntityTryRemoveTmtMethod.Invoke(descendant.Data, null);
                }
            }

            object? hierarchy = _traHierarchyField?.GetValue(self);
            if (hierarchy != null && entity.Scene != null)
            {
                _hierarchyRemoveChildMethod?.Invoke(hierarchy, new object[] { entity });
            }

            casterRef.Entity = null;
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ToolsRenderAdapterComponent.TryDespawnFirstPersonToolShadowCaster", ex);
        }
    }

    private static void DetourToolsRenderOnToolCreated(
        object self,
        Keen.VRage.Multiplayer.Replications.FailureStrategies.SkipOnReplicationFail<Entity> tool)
    {
        if (self == null)
            return;

        try
        {
            Entity? actualTool = tool;
            if (actualTool == null)
                return;

            if (_entityTryGetMethod != null)
            {
                object? mrb = _entityTryGetMethod.Invoke(actualTool, null);
                if (mrb != null)
                {
                    _mrbSetHighlightOccluderMethod?.Invoke(mrb, new object[] { true });
                    object? perspective = _traPerspectiveField?.GetValue(self);
                    if (perspective != null)
                        _mrbSetCharPerspectiveMethod?.Invoke(mrb, new object[] { perspective });
                }
            }

            if (_traShadowCasterEnabledField?.GetValue(self) is true)
            {
                TrySafeSpawnFirstPersonShadowCaster(self, actualTool, "ToolsRenderAdapterComponent.OnToolCreated");
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ToolsRenderAdapterComponent.OnToolCreated", ex);
        }
    }

    private static void DetourToolsRenderSetFirstPersonShadowCasterEnabled(object self, bool enabled)
    {
        if (self == null)
            return;

        try
        {
            if (_traShadowCasterEnabledField?.GetValue(self) is bool current && current == enabled)
                return;

            _traShadowCasterEnabledField?.SetValue(self, enabled);
            object? toolsComp = _traToolsComponentField?.GetValue(self);
            Entity? localTool = toolsComp != null ? _toolsComponentLocalToolProp?.GetValue(toolsComp) as Entity : null;

            if (enabled)
            {
                if (localTool != null)
                    TrySafeSpawnFirstPersonShadowCaster(self, localTool, "ToolsRenderAdapterComponent.SetFirstPersonToolShadowCasterEnabled");
            }
            else
            {
                DetourToolsRenderTryDespawnShadowCaster(self, localTool);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ToolsRenderAdapterComponent.SetFirstPersonToolShadowCasterEnabled", ex);
        }
    }

    private static void TrySafeSpawnFirstPersonShadowCaster(object self, Entity actualTool, string context)
    {
        try
        {
            if (_traShadowCasterRefField != null)
            {
                if (_traShadowCasterRefField.GetValue(self) is Keen.VRage.Core.Game.Utils.WeakEntityReference existingRef)
                {
                    Entity? existingEntity = existingRef.Entity;
                    if (existingEntity != null)
                    {
                        RecordShieldCatch(context + " (despawned stale shadow caster)", null);
                        DetourToolsRenderTryDespawnShadowCaster(self, existingEntity);
                    }
                }
                else
                {
                    _traShadowCasterRefField.SetValue(self, new Keen.VRage.Core.Game.Utils.WeakEntityReference());
                }
            }

            if (_traDefinitionField?.GetValue(self) == null || _traHierarchyField?.GetValue(self) == null)
            {
                RecordShieldCatch(context + " (missing _definition or _hierarchyComponent)", null);
                return;
            }

            _traTrySpawnShadowMethod?.Invoke(self, new object[] { actualTool });
        }
        catch (Exception ex)
        {
            RecordShieldCatch(context, ex);
        }
    }

    private static HashSet<Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition> DetourPlanetDiscoverableGetRawMaterials(object self)
    {
        try
        {
            if (self == null)
                return new HashSet<Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition>();

            if (_pdRawMaterialsField?.GetValue(self) is HashSet<Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition> existing)
                return existing;

            object? biome = _pdBiomeDefinitionField?.GetValue(self);
            if (biome == null)
            {
                RecordShieldCatch("PlanetDiscoverable.get_RawMaterials (null _biomeDefinition)", null);
                return new HashSet<Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition>();
            }

            var result = new HashSet<Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition>();
            object? matMap = _biomeMaterialMapProp?.GetValue(biome);
            object? mappingsObj = matMap != null ? _matMapMappingsProp?.GetValue(matMap) : null;
            if (mappingsObj is IEnumerable mappings)
            {
                foreach (object? entry in mappings)
                {
                    if (entry == null)
                        continue;
                    Type entryType = entry.GetType();
                    foreach (PropertyInfo prop in entryType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (typeof(Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition).IsAssignableFrom(prop.PropertyType) &&
                            prop.GetValue(entry) is Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition mat)
                        {
                            result.Add(mat);
                        }
                    }
                    foreach (FieldInfo fld in entryType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (typeof(Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition).IsAssignableFrom(fld.FieldType) &&
                            fld.GetValue(entry) is Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition mat)
                        {
                            result.Add(mat);
                        }
                    }
                }
            }
            _pdRawMaterialsField?.SetValue(self, result);
            return result;
        }
        catch (Exception ex)
        {
            RecordShieldCatch("PlanetDiscoverable.get_RawMaterials", ex);
            return new HashSet<Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition>();
        }
    }

    private sealed class AttachControlPanelModelDetourTarget
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public Keen.VRage.Library.Threading.Task<Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelListModel?> Detour(
            Keen.VRage.DCS.Components.Entity entity)
        {
            return DetourAttachControlPanelModel(this, entity);
        }
    }

    private static async Keen.VRage.Library.Threading.Task<Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelListModel?> DetourAttachControlPanelModel(
        object self,
        Keen.VRage.DCS.Components.Entity entity)
    {
        if (self == null || _origAttachControlPanelModel == null)
            return null;

        try
        {
            await Keen.VRage.Library.Threading.Task.SetLifetime(new object());
            return await _origAttachControlPanelModel(self, entity);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ControlPanelViewModel.AttachControlPanelModel", ex);
            return null;
        }
    }

    private sealed class TransferItemDetourTarget
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public Keen.VRage.Library.Threading.Task<(Keen.Game2.Simulation.WorldObjects.Items.ItemTransferResult Reason, Keen.VRage.Library.Mathematics.FixedPoint Amount, Keen.VRage.Library.Mathematics.FixedPoint Total)?> Detour(
            Keen.Game2.Simulation.StreamedUI.Terminal.Inventories.InventoryModel targetInventory,
            Keen.Game2.Simulation.StreamedUI.Terminal.Inventories.InventoryItemModel movedItem,
            Keen.VRage.Library.Mathematics.FixedPoint? amount,
            int? targetSlot)
        {
            return DetourTransferItemAsync(this, targetInventory, movedItem, amount, targetSlot);
        }
    }

    private static async Keen.VRage.Library.Threading.Task<(Keen.Game2.Simulation.WorldObjects.Items.ItemTransferResult Reason, Keen.VRage.Library.Mathematics.FixedPoint Amount, Keen.VRage.Library.Mathematics.FixedPoint Total)?> DetourTransferItemAsync(
        object self,
        Keen.Game2.Simulation.StreamedUI.Terminal.Inventories.InventoryModel targetInventory,
        Keen.Game2.Simulation.StreamedUI.Terminal.Inventories.InventoryItemModel movedItem,
        Keen.VRage.Library.Mathematics.FixedPoint? amount,
        int? targetSlot)
    {
        if (self == null || _origTransferItemAsync == null)
            return null;

        try
        {
            await Keen.VRage.Library.Threading.Task.SetLifetime(new object());
            return await _origTransferItemAsync(self, targetInventory, movedItem, amount, targetSlot);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("TerminalInventoryInteraction.TransferItemAsync", ex);
            return null;
        }
    }

    internal static void DetourClientObservedCollectionUpdateFromRemote(
        object self,
        Keen.VRage.Multiplayer.Replications.ReplicatedCollectionChange change)
    {
        if (self == null)
            return;

        IList? source = _cocSourceProp?.GetValue(self) as IList;
        if (source == null)
            return;

        _cocReplicatingField?.SetValue(self, true);
        try
        {
            switch (change.Kind)
            {
                case Keen.VRage.Multiplayer.Replications.CollectionChangeKind.Add:
                {
                    if (change.NewItems == null)
                        return;
                    int count = change.NewItems.Count;
                    for (int j = 0; j < count; j++)
                    {
                        int idx = change.StartingIndex + j;
                        if (idx < 0) idx = 0;
                        if (idx > source.Count) idx = source.Count;
                        source.Insert(idx, change.NewItems[j]);
                    }
                    break;
                }
                case Keen.VRage.Multiplayer.Replications.CollectionChangeKind.Remove:
                {
                    for (int k = 0; k < change.RemoveCount; k++)
                    {
                        if (change.StartingIndex < 0 || change.StartingIndex >= source.Count)
                        {
                            RecordShieldCatch($"ClientObservedCollection.UpdateFromRemote (Remove OOB idx={change.StartingIndex}, count={source.Count}, type={source.GetType().Name})", null);
                            break;
                        }
                        source.RemoveAt(change.StartingIndex);
                    }
                    break;
                }
                case Keen.VRage.Multiplayer.Replications.CollectionChangeKind.Replace:
                {
                    if (change.NewItems == null)
                        return;
                    int count = change.NewItems.Count;
                    for (int i = 0; i < count; i++)
                    {
                        int idx = change.StartingIndex + i;
                        if (idx < 0 || idx >= source.Count)
                        {
                            RecordShieldCatch($"ClientObservedCollection.UpdateFromRemote (Replace OOB idx={idx}, count={source.Count}, type={source.GetType().Name})", null);
                            continue;
                        }
                        source[idx] = change.NewItems[i];
                    }
                    break;
                }
                case Keen.VRage.Multiplayer.Replications.CollectionChangeKind.Reset:
                {
                    source.Clear();
                    if (change.NewItems != null)
                    {
                        foreach (object? newItem in change.NewItems)
                        {
                            source.Add(newItem);
                        }
                    }
                    break;
                }
                default:
                    RecordShieldCatch($"ClientObservedCollection.UpdateFromRemote (Unknown kind={change.Kind})", null);
                    break;
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ClientObservedCollection.UpdateFromRemote", ex);
        }
        finally
        {
            _cocReplicatingField?.SetValue(self, false);
        }
    }

    private sealed class ToolStopHandlingDetourTarget
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public Keen.VRage.Library.Threading.Task Detour(bool isToolbarActive, bool immediateActivation)
        {
            return DetourToolStopHandlingAsync(this, isToolbarActive, immediateActivation);
        }
    }

    private static async Keen.VRage.Library.Threading.Task DetourToolStopHandlingAsync(
        object self,
        bool isToolbarActive,
        bool immediateActivation)
    {
        if (self == null)
            return;

        try
        {
            await Keen.VRage.Library.Threading.Task.SetLifetime(new object());
            if (_tthCurrentTileField?.GetValue(self) == null)
                return;

            _tthCurrentTileField.SetValue(self, null);

            if (_tthToolsField?.GetValue(self) is not Keen.Game2.Simulation.WorldObjects.Characters.ToolsComponent tools)
                return;

            try
            {
                tools.CurrentTool?.Get<Keen.Game2.Client.WorldObjects.Tools.ToolControllableComponent>()?.ReleaseControl();
            }
            catch { }

            if (_tthDequipTaskField != null && _tthDequipTaskField.GetValue(self) == null)
            {
                var tcs = Keen.VRage.Library.Threading.TaskCompletionSource.Create("SE2CoopMod.ToolStopHandling");
                _tthDequipTaskField.SetValue(self, tcs);
            }

            if (!isToolbarActive)
                return;

            bool dequipPending = false;
            try
            {
                dequipPending = await tools.RequestDequipTool();
            }
            catch (Exception ex)
            {
                RecordShieldCatch("ToolToolbarHandlerComponent.RequestDequipTool", ex);
                return;
            }

            if (dequipPending && Keen.Game2.Simulation.GameFeatureConfig.EquipDelays &&
                (tools.CurrentTool != null || tools.LocalTool != null))
            {
                object? boxedTcs = _tthDequipTaskField?.GetValue(self);
                if (boxedTcs is Keen.VRage.Library.Threading.TaskCompletionSource tcs)
                {
                    // Bounded wait (max 1500 ms) so a missed OnToolDestroyed never locks ToolbarInputHandlerComponent._updatingTool = true forever.
                    await System.Threading.Tasks.Task.WhenAny(
                        AwaitVrageTaskAsync(tcs.Task),
                        System.Threading.Tasks.Task.Delay(1500));
                }
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ToolToolbarHandlerComponent.StopHandling", ex);
        }
        finally
        {
            try
            {
                if (_tthDequipTaskField?.GetValue(self) is Keen.VRage.Library.Threading.TaskCompletionSource tcs)
                {
                    tcs.TrySetResult();
                    _tthDequipTaskField.SetValue(self, null);
                }
            }
            catch { }
        }
    }

    private static async System.Threading.Tasks.Task AwaitVrageTaskAsync(Keen.VRage.Library.Threading.Task task)
    {
        await task;
    }

    private static unsafe void DetourApplyControlDataInvocationStub(byte** dataPointers, int loops, Scene scene, object jobContext)
    {
        if (dataPointers == null || loops <= 0 || _applyControlDataRunner == null)
            return;

        int* strides = (int*)dataPointers[-1];
        bool diagEnabled = CoopPerfDiagnostics.Enabled;
        long nowTicks = diagEnabled ? Stopwatch.GetTimestamp() : 0;

        while (true)
        {
            if (diagEnabled)
            {
                var cd = (Keen.Game2.Simulation.WorldObjects.Movement.ControlData*)dataPointers[1];
                bool isNeutral = cd->Movement == Vector3.Zero && cd->Rotation == Vector3.Zero;
                CoopPerfDiagnostics.RecordControlState(isNeutral, nowTicks);
            }

            _applyControlDataRunner((IntPtr)dataPointers[1], (IntPtr)dataPointers[2], (IntPtr)dataPointers[3]);
            if (--loops == 0)
                break;

            *dataPointers += *strides;
            dataPointers[1] += strides[1];
            dataPointers[2] += strides[2];
            dataPointers[3]++;
        }
    }

    private static void DetourWindTurbineUpdateState(object selfObj)
    {
        if (selfObj is not Keen.Game2.Client.WorldObjects.CubeBlocks.Production.WindTurbineIndicatorComponent self)
            return;

        try
        {
            if (self.Entity == null || self.Data.Scene == null || self.Data.Entity == DEntity.Empty)
                return;

            Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.WindTurbineComponent.WindTurbineDynamicData dyn = default;
            if (self.Data.TryGet(out Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.WindTurbineComponent.WindTurbinePlacementData placement))
            {
                if (!self.Data.TryGet(out dyn))
                {
                    RecordShieldCatch("WindTurbineIndicatorComponent.UpdateState (missing WindTurbineDynamicData)", null);
                    return;
                }
                _windTurbineUpdateState2?.Invoke(self, in dyn, new Keen.VRage.DCS.Accessors.Optional<Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.WindTurbineComponent.WindTurbinePlacementData>(in placement));
            }
            else
            {
                _windTurbineUpdateState2?.Invoke(self, in dyn, default);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("WindTurbineIndicatorComponent.UpdateState", ex);
        }
    }

    private static void DetourSteamCloseConnection(object self, GameServiceUser user)
    {
        if (self == null)
            return;

        try
        {
            if (_steamP2PIsDisposedField?.GetValue(self) is true)
                return;

            if (_steamTryGetIdFunc == null)
                return;

            var (ok, identity) = _steamTryGetIdFunc(self, user);
            if (!ok)
                return;

            if (_steamP2PPeersField?.GetValue(self) is HashSet<GameServiceUser> peers)
            {
                peers.Remove(user);
            }

            bool isServer = _steamP2PIsServerField?.GetValue(self) is true;
            if (isServer)
            {
                SteamGameServerNetworkingMessages.CloseSessionWithUser(ref identity);
            }
            else
            {
                SteamNetworkingMessages.CloseSessionWithUser(ref identity);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("SteamPeerToPeerSession.CloseConnection", ex);
        }
    }

    internal static bool IsCommsDisposed(IPeerToPeerSession? comms)
    {
        if (comms == null)
            return true;

        object? current = comms;
        for (int depth = 0; depth < 5 && current != null; depth++)
        {
            if (_steamP2PIsDisposedField != null && _steamP2PIsDisposedField.DeclaringType != null &&
                _steamP2PIsDisposedField.DeclaringType.IsInstanceOfType(current))
            {
                return _steamP2PIsDisposedField.GetValue(current) is true;
            }

            FieldInfo? implField = current.GetType().GetField("_impl", BindingFlags.NonPublic | BindingFlags.Instance);
            if (implField == null)
                break;
            current = implField.GetValue(current);
        }

        return false;
    }

    private static unsafe void DetourGameClientPollInvocationStub(byte** dataPointers, int loops, Scene scene, object jobContext)
    {
        if (dataPointers == null || loops <= 0 || _getOopCompBindInstance == null)
            return;

        int* strides = (int*)dataPointers[-1];
        while (true)
        {
            object? comp = _getOopCompBindInstance((IntPtr)dataPointers[1]);
            if (comp != null)
            {
                DetourGameClientPoll(comp);
            }
            if (--loops == 0)
                break;

            *dataPointers += *strides;
            dataPointers[1] += strides[1];
        }
    }

    internal static void DetourGameClientPoll(object self)
    {
        if (self == null)
            return;

        try
        {
            IPeerToPeerSession? comms = _gcnCommsField?.GetValue(self) as IPeerToPeerSession;
            if (comms == null || IsCommsDisposed(comms))
            {
                _gcnCommsField?.SetValue(self, null);
                return;
            }

            GameServiceUser server = _gcnServerField?.GetValue(self) is GameServiceUser s ? s : GameServiceUser.Invalid;
            while (!IsCommsDisposed(comms) && comms.TryReadNextMessage(0, out IPeerToPeerSession.Message message))
            {
                using (message)
                {
                    if (message.RemotePeer == server && _gcnHandleMessageMethod != null)
                    {
                        _gcnHandleMessageMethod.Invoke(self, new object[] { message });
                    }
                }

                // Re-read _comms in case HandleMessage or its continuations disposed/cleared the session.
                comms = _gcnCommsField?.GetValue(self) as IPeerToPeerSession;
                if (comms == null || IsCommsDisposed(comms))
                {
                    _gcnCommsField?.SetValue(self, null);
                    return;
                }
            }

            long startTick = _gcnHandshakeStartField?.GetValue(self) is long t ? t : 0;
            TimeSpan timeout = _gcnHandshakeTimeoutField?.GetValue(null) is TimeSpan ts ? ts : TimeSpan.FromSeconds(30);

            if (_gcnReadyTcsField?.GetValue(self) is Keen.VRage.Library.Threading.TaskCompletionSource readyTcs &&
                !readyTcs.Task.IsCompleted &&
                (double)(Environment.TickCount64 - startTick) > timeout.TotalMilliseconds)
            {
                _log($"[HandshakeShield] GameClientNetworkingComponent hello timed out after {timeout}; closing live session before FaultPendingHandshake.");
                // Close connection BEFORE FaultPendingHandshake because FaultPendingHandshake's continuations
                // synchronously tear down the client session and dispose _comms (which previously triggered _isDisposed Assert).
                IPeerToPeerSession? liveComms = _gcnCommsField?.GetValue(self) as IPeerToPeerSession;
                _gcnCommsField?.SetValue(self, null);
                if (liveComms != null && !IsCommsDisposed(liveComms) && server != GameServiceUser.Invalid)
                {
                    try
                    {
                        liveComms.CloseConnection(server);
                    }
                    catch (Exception closeEx)
                    {
                        RecordShieldCatch("GameClientNetworkingComponent.Poll.CloseConnection", closeEx);
                    }
                }

                _gcnFaultHandshakeAction?.Invoke(self, new TimeoutException("Timed out waiting for server hello"));
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("GameClientNetworkingComponent.Poll", ex);
        }
    }

    internal static void DetourGameClientDestroy(object self)
    {
        if (self == null)
            return;

        try
        {
            IPeerToPeerSession? comms = _gcnCommsField?.GetValue(self) as IPeerToPeerSession;
            _gcnCommsField?.SetValue(self, null);
            GameServiceUser server = _gcnServerField?.GetValue(self) is GameServiceUser s ? s : GameServiceUser.Invalid;

            if (comms != null)
            {
                try
                {
                    if (_gcnOnConnReqMethod != null)
                    {
                        Action<GameServiceUser> d = (Action<GameServiceUser>)Delegate.CreateDelegate(typeof(Action<GameServiceUser>), self, _gcnOnConnReqMethod);
                        comms.ConnectionRequested -= d;
                    }
                }
                catch { }

                try
                {
                    if (_gcnOnPeerFailMethod != null)
                    {
                        Action<GameServiceUser, ConnectionFailureReason> d = (Action<GameServiceUser, ConnectionFailureReason>)Delegate.CreateDelegate(typeof(Action<GameServiceUser, ConnectionFailureReason>), self, _gcnOnPeerFailMethod);
                        comms.PeerConnectionFailed -= d;
                    }
                }
                catch { }

                if (!IsCommsDisposed(comms) && server != GameServiceUser.Invalid)
                {
                    try
                    {
                        comms.CloseConnection(server);
                    }
                    catch (Exception closeEx)
                    {
                        RecordShieldCatch("GameClientNetworkingComponent.Destroy.CloseConnection", closeEx);
                    }
                }
            }

            _gcnFaultHandshakeAction?.Invoke(self, new ObjectDisposedException("GameClientNetworkingComponent"));

            if (_gcnSnapshotReqField?.GetValue(self) is IDisposable snapDisp)
            {
                snapDisp.Dispose();
                _gcnSnapshotReqField.SetValue(self, null);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("GameClientNetworkingComponent.Destroy", ex);
        }
    }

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
            InvalidatePeerInPacketPumps(peer);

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

    internal static void ClearSessionScopedFallbacks()
    {
        lock (_fallbackPerPlayerLock)
        {
            _fallbackPerPlayerData.Clear();
            _fallbackProgressModel = null;
        }
        CoopClientOreSync.ClearAll();
    }

    private static object? LookupOrFallbackPerPlayerData(object self, Type dataType, IdentityId identity)
    {
        if (self == null || dataType == null)
            return null;

        long idValue = (long)identity;
        (long IdentityId, Type DataType) key = (idValue, dataType);

        object? real = LookupRealPerPlayerData(self, dataType, identity);
        if (real != null)
        {
            lock (_fallbackPerPlayerLock)
            {
                if (_fallbackPerPlayerData.TryGetValue(self, out Dictionary<(long IdentityId, Type DataType), object>? perComp))
                {
                    perComp.Remove(key);
                }
            }
            return real;
        }

        lock (_fallbackPerPlayerLock)
        {
            Dictionary<(long IdentityId, Type DataType), object> perComp = _fallbackPerPlayerData.GetValue(self, static _ => new Dictionary<(long IdentityId, Type DataType), object>());
            if (!perComp.TryGetValue(key, out object? fallback))
            {
                try
                {
                    fallback = Activator.CreateInstance(dataType, nonPublic: true)!;
                }
                catch
                {
                    fallback = RuntimeHelpers.GetUninitializedObject(dataType);
                }
                perComp[key] = fallback;
                LogOnce($"ppd_{self.GetHashCode()}_{idValue}_{dataType.Name}",
                    $"[MapShield] Created session-scoped fallback PerPlayerData<{dataType.Name}> for identity {idValue} while waiting for client replication.");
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

            double maxActiveDetectorRange = 0;
            Entity? activeDrillEntity = null;
            HashSet<Entity>? activeDrillSet = null;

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
                        activeDrillEntity ??= toolEntity;
                        activeDrillSet ??= new HashSet<Entity>(ReferenceEqualityComparer.Instance);
                        activeDrillSet.Add(toolEntity);
                        CoopClientOreSync.TrackClientDrill(toolEntity);
                        if (detector.Range > maxActiveDetectorRange)
                            maxActiveDetectorRange = detector.Range;

                        if (!hasTag)
                        {
                            toolEntity.Data.GetWritePtr<OreDetectionClientSessionComponent.DetectionEnabledTag>();
                        }
                        if (!detector.Enabled)
                        {
                            detector.SetEnabledLocally(true);
                        }

                        // Ensure GPSMarkerRenderSessionComponent tracks the drill's OreDetectorLocalHUDComponent
                        OreDetectorLocalHUDComponent? hud = toolEntity.TryGet<OreDetectorLocalHUDComponent>();
                        GPSMarkerRenderSessionComponent? gpsRender = clientSession.TryGet<GPSMarkerRenderSessionComponent>();
                        if (hud != null && gpsRender != null)
                        {
                            try
                            {
                                FieldInfo? detSetField = typeof(GPSMarkerRenderSessionComponent).GetField("_oreDetectors", BindingFlags.NonPublic | BindingFlags.Instance);
                                if (detSetField?.GetValue(gpsRender) is HashSet<OreDetectorLocalHUDComponent> set)
                                {
                                    set.Add(hud);
                                }
                            }
                            catch
                            {
                            }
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

            // Deactivate any previously equipped drill entities that are no longer active (prevents stuck HUD markers after unequip).
            CoopClientOreSync.DeactivateStaleClientDrills(activeDrillSet);

            // Backfill GPSMarkerRenderSessionComponent camera/controller if LocalPlayerChanged signal fired out of order during client connect.
            if (players?.LocalPlayerController != null)
            {
                GPSMarkerRenderSessionComponent? gpsRender = clientSession.TryGet<GPSMarkerRenderSessionComponent>();
                if (gpsRender != null)
                {
                    try
                    {
                        FieldInfo? ctrlField = typeof(GPSMarkerRenderSessionComponent).GetField("_playerControllerComponent", BindingFlags.NonPublic | BindingFlags.Instance);
                        FieldInfo? camField = typeof(GPSMarkerRenderSessionComponent).GetField("_cameraComponent", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (ctrlField?.GetValue(gpsRender) == null)
                            ctrlField?.SetValue(gpsRender, players.LocalPlayerController);
                        if (camField?.GetValue(gpsRender) == null)
                        {
                            var camComp = players.LocalPlayerController.CameraSystem?.RenderCameraEntity?.TryGet<Keen.Game2.Client.GameSystems.CameraSystems.CameraComponent>();
                            if (camComp != null)
                                camField?.SetValue(gpsRender, camComp);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            // Populate nearby PlanetCompositeOreDeposit entries on joined client planets (!SharingInProcess)
            // only when client ore sync is enabled AND an ore detector / hand drill is actively in use.
            if (localChar != null && _config.EnableClientOreSync && maxActiveDetectorRange > 0)
            {
                CoopClientOreSync.SyncClientPlanetsAroundPlayer(clientSession, localChar, maxActiveDetectorRange, log);
            }

            if (_config.EnableOreDiagnostics)
            {
                long diagStart = Stopwatch.GetTimestamp();
                CoopClientOreSync.CaptureAndMaybeLogDiagnostics(clientSession, localChar, activeDrillEntity, _config, log);
                CoopPerfDiagnostics.RecordDurationTicks(PerfMetricKind.OreSyncDiagMs, diagStart);
            }

            // 2. Ensure ColonizationMapSessionComponent has non-null _discoveriesPlayerData & _gpsMarkersData
            // Only query IPerPlayerData/IDiscoveries once IsReplicated == true to avoid pre-replication Assert/Fallback during loading.
            if (players != null && players.LocalPlayerIdentity.IsValid())
            {
                InProcessPerPlayerDataClientSessionComponent? ppdCli = clientSession.TryGet<InProcessPerPlayerDataClientSessionComponent>();
                if (ppdCli != null && ppdCli.IsReplicated)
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
        long gen = CurrentSessionGeneration;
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
            if (gen != CurrentSessionGeneration)
            {
                _log($"[JoinCodeShield] Session generation changed during lookup for '{codeStr}', aborting stale join.");
                return;
            }
            if ((object?)foundSession == null)
            {
                _log($"[JoinCodeShield] No lobby found matching join code '{codeStr}'.");
                return;
            }

            GameSessionID selectedSession = SelectBestMatchingLobby(foundSession, codeStr);
            if (_mainMenuDestroyedField?.GetValue(self) is true || gen != CurrentSessionGeneration)
            {
                _log($"[JoinCodeShield] MainMenuComponent destroyed or session superseded while searching for '{codeStr}', aborting join.");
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

        // Motion interpolation (disabled by default to prevent camera/movement extrapolation judder on clients)
        try
        {
            MotionInterpolationSettings.Instance.Interpolate = _config.EnableMotionInterpolation;
            _log($"[SyncBoost] MotionInterpolation={MotionInterpolationSettings.Instance.Interpolate}, SendIntervalFrames={ConstantDataSendFrequencyProvider.Instance.IntervalFrames}.");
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
                _oopSessionCompField = oopType.GetField("<SessionComponent>k__BackingField", anyInst) ?? oopType.GetField("SessionComponent", anyInst);
                _oopNetIdMapperProp = oopCompType.GetProperty("NetworkIdMapper", anyInst);
                _oopNetIdMapperField = oopCompType.GetField("<NetworkIdMapper>k__BackingField", anyInst) ?? oopCompType.GetField("NetworkIdMapper", anyInst);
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

                // Pre-dispatch sequential outbound signal validation & NoMatchingLocalPairingException recovery (Sec 3.3)
                _recSignalNameField = recSigType?.GetField("Signal", anyInst);
                _oopSeqCommField = oopType.GetField("_sequentialCommunication", anyInst);
                FieldInfo? oopCtxField = oopType.GetField("_context", anyInst);
                Type? seqCommType = _oopSeqCommField?.FieldType;
                _seqSignalsField = seqCommType?.GetField("_signals", anyInst);
                _seqCompletedField = seqCommType?.GetField("_completedStory", anyInst);
                _seqMovedField = seqCommType?.GetField("_movedStory", anyInst);
                _seqOrderField = seqCommType?.GetField("_sequence", anyInst);

                MethodInfo? flushRepMethod = oopType.GetMethod("FlushReplicationQueue", anyInst);
                MethodInfo? prepDataMethod = oopType.GetMethod("PrepareOutboundData", anyInst);
                MethodInfo? buildCtxM = oopType.GetMethod("BuildContexts", anyInst);
                MethodInfo? serClearMethod = seqCommType?.GetMethod("SerializeWithDataAndClear", anyInst);
                MethodInfo? cleanDataMethod = oopType.GetMethod("CleanDataAfterOutboundSend", anyInst);
                MethodInfo? dispSampledMethod = oopType.GetMethod("DispatchSampledData", anyInst);
                MethodInfo? afterDispMethod = oopType.GetMethod("AfterDispatchMessages", anyInst);
                MethodInfo? getCommM = oopType.GetProperty("Communication", anyInst)?.GetGetMethod(true);
                MethodInfo? getRemUserM = oopType.GetProperty("RemoteUser", anyInst)?.GetGetMethod(true);
                MethodInfo? sendMsgM = typeof(IPeerToPeerSession).GetMethod("SendMessage", new[] { typeof(GameServiceUser), typeof(ReadOnlySpan<byte>), typeof(byte), typeof(MessageReliability) });
                MethodInfo? spanImplicitM = typeof(ReadOnlySpan<byte>).GetMethod("op_Implicit", new[] { typeof(byte[]) });
                MethodInfo? dispMethod = oopType.GetMethod("DispatchMessages", anyInst);
                MethodInfo? dispRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourOopDispatchMessages), anyStatic);

                if (flushRepMethod != null && prepDataMethod != null && buildCtxM != null && serClearMethod != null &&
                    cleanDataMethod != null && dispSampledMethod != null && afterDispMethod != null &&
                    getCommM != null && getRemUserM != null && sendMsgM != null && spanImplicitM != null &&
                    dispMethod != null && dispRepl != null && _oopSeqCommField != null && oopCtxField != null)
                {
                    var dmBatch = new DynamicMethod(
                        "SE2Coop_OopRunDispatchBatch",
                        typeof(void),
                        new[] { typeof(object), typeof(bool) },
                        oopType.Module,
                        skipVisibility: true);
                    ILGenerator ilB = dmBatch.GetILGenerator();
                    LocalBuilder locT = ilB.DeclareLocal(oopType);
                    LocalBuilder locData = ilB.DeclareLocal(prepDataMethod.ReturnType);
                    LocalBuilder locCtxB = ilB.DeclareLocal(buildCtxM.ReturnType);
                    LocalBuilder locBytes = ilB.DeclareLocal(typeof(byte[]));
                    Label skipFlush = ilB.DefineLabel();
                    Label skipSend = ilB.DefineLabel();

                    ilB.Emit(OpCodes.Ldarg_0);
                    ilB.Emit(OpCodes.Castclass, oopType);
                    ilB.Emit(OpCodes.Stloc, locT);

                    ilB.Emit(OpCodes.Ldarg_1);
                    ilB.Emit(OpCodes.Brfalse_S, skipFlush);
                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Call, flushRepMethod);
                    ilB.MarkLabel(skipFlush);

                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Call, prepDataMethod);
                    ilB.Emit(OpCodes.Stloc, locData);

                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Ldfld, oopCtxField);
                    ilB.Emit(OpCodes.Call, buildCtxM);
                    ilB.Emit(OpCodes.Stloc, locCtxB);

                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Ldfld, _oopSeqCommField);
                    ilB.Emit(OpCodes.Ldloc, locData);
                    ilB.Emit(OpCodes.Ldloc, locCtxB);
                    ilB.Emit(OpCodes.Call, serClearMethod);
                    ilB.Emit(OpCodes.Stloc, locBytes);

                    ilB.Emit(OpCodes.Ldloc, locBytes);
                    ilB.Emit(OpCodes.Brfalse_S, skipSend);
                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Call, getCommM);
                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Call, getRemUserM);
                    ilB.Emit(OpCodes.Ldloc, locBytes);
                    ilB.Emit(OpCodes.Call, spanImplicitM);
                    ilB.Emit(OpCodes.Ldc_I4_1);
                    ilB.Emit(OpCodes.Ldc_I4_1);
                    ilB.Emit(OpCodes.Callvirt, sendMsgM);
                    ilB.Emit(OpCodes.Pop);
                    ilB.MarkLabel(skipSend);

                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Call, cleanDataMethod);
                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Ldloc, locCtxB);
                    ilB.Emit(OpCodes.Call, dispSampledMethod);
                    ilB.Emit(OpCodes.Ldloc, locT);
                    ilB.Emit(OpCodes.Callvirt, afterDispMethod);
                    ilB.Emit(OpCodes.Ret);

                    _oopDispatchBatchAction = (Action<object, bool>)dmBatch.CreateDelegate(typeof(Action<object, bool>));
                    if (CoopDetour.PatchMethod(dispMethod, dispRepl, "OutOfProcessPeerTransport.DispatchMessages", _log))
                    {
                        RuntimePatchesApplied++;
                    }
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

                    // Also patch ReadyToRun DCS InvocationStub so Crossgen2-inlined job dispatch cannot bypass ProcessFromRemote!
                    Type instBindType = typeof(InstanceBind<>).MakeGenericType(oopCompType);
                    MethodInfo? getBindInst = instBindType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
                    MethodInfo? procFromRemStub = oopCompType.GetMethod("ProcessFromRemote_InvocationStub", anyStatic);
                    MethodInfo? procFromRemStubRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourOopProcessFromRemoteInvocationStub), anyStatic);
                    if (_oopCompTryGetTransportFunc != null && _oopCreateDeserializeCtxFunc != null &&
                        getBindInst != null && procFromRemStub != null && procFromRemStubRepl != null)
                    {
                        var dmBind = new DynamicMethod(
                            "SE2Coop_GetOopCompBindInstance",
                            typeof(object),
                            new[] { typeof(IntPtr) },
                            instBindType.Module,
                            skipVisibility: true);
                        ILGenerator ilBind = dmBind.GetILGenerator();
                        ilBind.Emit(OpCodes.Ldarg_0);
                        ilBind.Emit(OpCodes.Call, getBindInst);
                        ilBind.Emit(OpCodes.Ret);
                        _getOopCompBindInstance = (GetBindInstanceDelegate)dmBind.CreateDelegate(typeof(GetBindInstanceDelegate));

                        if (CoopDetour.PatchMethod(procFromRemStub, procFromRemStubRepl, "OutOfProcessPeerTransportSessionComponent.ProcessFromRemote_InvocationStub", _log))
                        {
                            RuntimePatchesApplied++;
                        }

                        // Also patch DispatchDataToRemote + its ReadyToRun InvocationStub so inlined DispatchMessages() cannot bypass our outbound CrashShield!
                        _oopCompTransportsField = oopCompType.GetField("_transports", anyInst);
                        _oopCompAfterDispatchMethod = oopCompType.GetMethod("AfterDispatchDataToRemote", anyInst);
                        MethodInfo? dispDataMethod = oopCompType.GetMethod("DispatchDataToRemote", anyInst);
                        MethodInfo? dispDataRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourOopDispatchDataToRemote), anyStatic);
                        MethodInfo? dispDataStub = oopCompType.GetMethod("DispatchDataToRemote_InvocationStub", anyStatic);
                        MethodInfo? dispDataStubRepl = typeof(CoopStabilityPatches).GetMethod(nameof(DetourOopDispatchDataToRemoteInvocationStub), anyStatic);
                        if (_oopCompTransportsField != null && _oopDispatchBatchAction != null)
                        {
                            if (dispDataMethod != null && dispDataRepl != null &&
                                CoopDetour.PatchMethod(dispDataMethod, dispDataRepl, "OutOfProcessPeerTransportSessionComponent.DispatchDataToRemote", _log))
                            {
                                RuntimePatchesApplied++;
                            }
                            if (dispDataStub != null && dispDataStubRepl != null &&
                                CoopDetour.PatchMethod(dispDataStub, dispDataStubRepl, "OutOfProcessPeerTransportSessionComponent.DispatchDataToRemote_InvocationStub", _log))
                            {
                                RuntimePatchesApplied++;
                            }
                        }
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

    private static FieldInfo? _uiToolbarVmField;
    private static FieldInfo? _uiToolbarHostField;
    private static FieldInfo? _thToolbarField;
    private static FieldInfo? _tbVmStateHandlerField;
    private static FieldInfo? _tbVmHandlerField;
    private static FieldInfo? _tbVmCurIndexField;
    private static FieldInfo? _tbVmCurrentTilesField;
    private static MethodInfo? _tbVmSelectToolbarMethod;
    private static FieldInfo? _tbIhIsActiveField;
    private static MethodInfo? _tbIhSetActiveMethod;
    private static FieldInfo? _tbIhObserverField;
    private static FieldInfo? _tbIhBlockersField;
    private static PropertyInfo? _tbIhBlockersCountProp;
    private static MethodInfo? _tbWrapperOpenMethod;
    private static FieldInfo? _btcAdapterField;
    private static PropertyInfo? _btcAdapterObservedProp;
    private static FieldInfo? _btcMappingField;
    private static FieldInfo? _btcModelField;
    private static FieldInfo? _btcIndexField;
    private static MethodInfo? _btrTryGetToolbarMethod;
    private static MethodInfo? _btrDetachMethod;
    private static Keen.VRage.Library.Utils.StringId _toolsToolbarTag;
    private static Keen.VRage.Library.Utils.StringId _toolbarInputKindTag;

    private readonly record struct CockpitToolbarRetryKey(long SessionGen, int CockpitHash, int InputHandlerHash, int ToolbarIndex);
    internal sealed class CockpitToolbarRetryState
    {
        public bool InFlight;
        public int Attempts;
        public long LastAttemptTickMs;
        public long InFlightSinceTickMs;
        public long ActiveRequestId;
    }
    private static readonly Dictionary<CockpitToolbarRetryKey, CockpitToolbarRetryState> _cockpitToolbarRetries = new();
    private static long _cockpitRetriesSessionGen = -1;
    private static long _cockpitNextRequestId;
    private static int _cockpitUiPostPending;
    private const int MaxCockpitToolbarRetries = 5;
    private const long CockpitToolbarRetryCooldownMs = 1000;
    private const long CockpitToolbarStaleRequestMs = 5000;

    public static void EnsureClientToolbarSynced(Session clientSession, Action<string> log)
    {
        try
        {
            if (clientSession == null || clientSession.IsUnloading)
                return;

            var tbState = clientSession.TryGet<PlayerToolbarStateSessionComponent>();
            var players = clientSession.TryGet<ClientPlayersSessionComponent>();
            var ppdCli = clientSession.TryGet<InProcessPerPlayerDataClientSessionComponent>();
            if (players == null || ppdCli == null)
                return;

            IdentityId localId = players.LocalPlayerIdentity;
            if (!localId.IsValid())
                return;

            ReconcileCockpitToolbar(clientSession, players, localId, log);

            if (tbState == null || _tbCliDataField == null || _tbCliSyncTilesMethod == null)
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

    private static void EnsureCockpitToolbarReflectionInitialized()
    {
        if (_uiToolbarVmField != null)
            return;

        _uiToolbarVmField = typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent)
            .GetField("_toolbarVm", BindingFlags.NonPublic | BindingFlags.Instance);
        _uiToolbarHostField = typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent)
            .GetField("_toolbarHost", BindingFlags.NonPublic | BindingFlags.Instance);
        _thToolbarField = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarHostScreenViewModel)
            .GetField("_toolbar", BindingFlags.NonPublic | BindingFlags.Instance);
        _tbVmStateHandlerField = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel)
            .GetField("_toolbarStateHandler", BindingFlags.NonPublic | BindingFlags.Instance);
        _tbVmHandlerField = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel)
            .GetField("_toolbarHandler", BindingFlags.NonPublic | BindingFlags.Instance);
        _tbVmCurIndexField = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel)
            .GetField("_curToolbarIndex", BindingFlags.NonPublic | BindingFlags.Instance);
        _tbVmCurrentTilesField = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel)
            .GetField("_currentToolbarTiles", BindingFlags.NonPublic | BindingFlags.Instance);
        _tbVmSelectToolbarMethod = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel)
            .GetMethod("SelectToolbar", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(bool) }, null);

        Type tbIhType = typeof(Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.ToolbarInputHandlerComponent);
        _tbIhIsActiveField = tbIhType.GetField("_isToolbarActive", BindingFlags.NonPublic | BindingFlags.Instance);
        _tbIhSetActiveMethod = tbIhType.GetProperty("IsToolbarActive", BindingFlags.Public | BindingFlags.Instance)?.GetSetMethod(true);
        _tbIhObserverField = tbIhType.GetField("_observerControllable", BindingFlags.NonPublic | BindingFlags.Instance);
        _tbIhBlockersField = tbIhType.GetField("_blockers", BindingFlags.NonPublic | BindingFlags.Instance);
        _tbIhBlockersCountProp = _tbIhBlockersField?.FieldType.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
        _tbWrapperOpenMethod = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarWrapper)
            .GetMethod("Open", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(bool) }, null);

        Type btcType = typeof(Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent);
        _btcAdapterField = btcType.GetField("_adapter", BindingFlags.NonPublic | BindingFlags.Instance);
        _btcAdapterObservedProp = _btcAdapterField?.FieldType
            .GetProperty("ObservedEntity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _btcMappingField = btcType.GetField("_mapping", BindingFlags.NonPublic | BindingFlags.Instance);
        _btcModelField = btcType.GetField("_toolbarModel", BindingFlags.NonPublic | BindingFlags.Instance);
        _btcIndexField = btcType.GetField("_toolbarIndex", BindingFlags.NonPublic | BindingFlags.Instance);

        Type btrType = typeof(Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarReplicationSessionComponent);
        _btrTryGetToolbarMethod = btrType.GetMethod("TryGetToolbar", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Entity), typeof(int) }, null);
        _btrDetachMethod = btrType.GetMethod("Detach", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Entity), typeof(int) }, null);
        _toolsToolbarTag = Keen.VRage.Library.Utils.StringId.Get("ToolsToolbar");
        _toolbarInputKindTag = Keen.VRage.Library.Utils.StringId.Get("Toolbar");
    }

    internal static (Keen.Game2.Client.WorldObjects.CubeBlocks.Cockpit.CockpitControllableComponent CockpitCtrl, Entity? InputHandler)?
        ResolveActiveCockpitPair(Keen.Game2.Client.GameSystems.PlayerControl.PlayerControllerComponent? pcc)
    {
        if (pcc == null)
            return null;

        var list = pcc.ControlledEntities;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var pair = list[i];
            if (pair.Controllable is Keen.Game2.Client.WorldObjects.CubeBlocks.Cockpit.CockpitControllableComponent cockpitCtrl)
                return (cockpitCtrl, pair.InputHandler);
        }
        return null;
    }

    internal static int ResolveCockpitToolbarIndex(
        Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent blockTbCtrl,
        Entity cockpitEntity)
    {
        EnsureCockpitToolbarReflectionInitialized();
        if (_btcMappingField?.GetValue(blockTbCtrl) is not Keen.VRage.Multiplayer.Sessions.IReplicationMapping mapping)
            return -1;

        var serverComp = mapping.GetServerComposite(cockpitEntity.GetComposition());
        if (serverComp == null)
            return -1;

        return Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarServerComponent.TryGetToolbarIndex(serverComp, _toolsToolbarTag);
    }

    internal static bool EnsureToolbarScreenSelectedPage(
        Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel tbVm,
        Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent blockTbCtrl)
    {
        EnsureCockpitToolbarReflectionInitialized();
        if (tbVm == null || blockTbCtrl == null)
            return false;

        if (!ReferenceEquals(_tbVmStateHandlerField?.GetValue(tbVm), blockTbCtrl))
            return false;

        int providerCount = blockTbCtrl.Tiles.Count;
        if (providerCount <= 0 || _tbVmCurIndexField == null || _tbVmSelectToolbarMethod == null)
            return false;

        int curIdx = (int)_tbVmCurIndexField.GetValue(tbVm)!;
        if (curIdx < 0 || curIdx >= providerCount)
        {
            _tbVmSelectToolbarMethod.Invoke(tbVm, new object[] { 0, false });
            return true;
        }

        if (tbVm.ToolbarTileViewModels.Count == 0)
        {
            // Re-bind _currentToolbarTiles to _toolbars[curIdx] without changing the user's selected page or triggering a slot.
            _tbVmCurIndexField.SetValue(tbVm, -1);
            _tbVmSelectToolbarMethod.Invoke(tbVm, new object[] { curIdx, false });
            return true;
        }

        return false;
    }

    private static Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel? GetActiveToolbarViewModel(
        Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent? inGameUi)
    {
        if (inGameUi == null)
            return null;
        var vm = _uiToolbarVmField?.GetValue(inGameUi) as Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel;
        if (vm == null && _uiToolbarHostField?.GetValue(inGameUi) is object tbHost)
            vm = _thToolbarField?.GetValue(tbHost) as Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel;
        return vm;
    }

    internal static bool TryReadBlockersCount(object? tbIh, out int count)
    {
        EnsureCockpitToolbarReflectionInitialized();
        count = -1;
        if (tbIh == null || _tbIhBlockersField == null)
            return false;

        object? blockersObj = _tbIhBlockersField.GetValue(tbIh);
        if (blockersObj == null)
            return false;

        if (blockersObj is IReadOnlyCollection<object> roc)
        {
            count = roc.Count;
            return true;
        }
        if (_tbIhBlockersCountProp != null && _tbIhBlockersCountProp.GetValue(blockersObj) is int c)
        {
            count = c;
            return true;
        }
        return false;
    }

    internal static void AttachVrageTaskContinuation<T>(
        Keen.VRage.Library.Threading.Task<T> task,
        Action<T?, Exception?> onCompleted) where T : class
    {
        int called = 0;
        void CompleteOnce(T? res, Exception? err)
        {
            if (Interlocked.Exchange(ref called, 1) == 0)
            {
                onCompleted(res, err);
            }
        }

        var awaiter = task.GetAwaiter();
        if (awaiter.IsCompleted)
        {
            T? res = null;
            Exception? err = null;
            try { res = awaiter.GetResult(); }
            catch (Exception ex) { err = ex; }
            CompleteOnce(res, err);
            return;
        }

        awaiter.OnCompleted(() =>
        {
            T? res = null;
            Exception? err = null;
            try { res = awaiter.GetResult(); }
            catch (Exception ex) { err = ex; }
            CompleteOnce(res, err);
        });
    }

    internal static bool ReconcileCockpitUiState(
        Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.ToolbarInputHandlerComponent tbIh,
        Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent blockTbCtrl,
        Func<Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel?> getActiveVm,
        bool hasInputKind,
        int blockersCount,
        Action activateHandlerAction,
        Action openWrapperAction,
        Func<Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel, Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent, bool> selectPageAction)
    {
        EnsureCockpitToolbarReflectionInitialized();
        if (tbIh == null || blockTbCtrl == null || !hasInputKind || blockersCount != 0)
            return false;

        bool changed = false;
        if (!tbIh.IsToolbarActive)
        {
            activateHandlerAction();
            changed = true;
        }
        else
        {
            var curVm = getActiveVm();
            object? curStateHandler = curVm != null ? _tbVmStateHandlerField?.GetValue(curVm) : null;
            bool wrapperOpen = tbIh.CurrentToolbar?.IsOpen ?? false;
            if (!wrapperOpen || curVm == null || !ReferenceEquals(curStateHandler, blockTbCtrl))
            {
                openWrapperAction();
                changed = true;
            }
        }

        var vmAfter = getActiveVm();
        if (vmAfter != null && selectPageAction(vmAfter, blockTbCtrl))
        {
            changed = true;
        }
        return changed;
    }

    private static void ReconcileCockpitToolbar(
        Session clientSession,
        ClientPlayersSessionComponent players,
        IdentityId localId,
        Action<string> log)
    {
        try
        {
            EnsureCockpitToolbarReflectionInitialized();
            long sessionGen = CurrentSessionGeneration;
            if (_cockpitRetriesSessionGen != sessionGen)
            {
                _cockpitToolbarRetries.Clear();
                _cockpitRetriesSessionGen = sessionGen;
            }

            var activePair = ResolveActiveCockpitPair(players.LocalPlayerController);
            if (activePair == null)
                return;

            var (cockpitCtrl, inputHandler) = activePair.Value;
            Entity cockpitEntity = ((Keen.Game2.Client.GameSystems.PlayerControl.IControllable)cockpitCtrl).Entity;
            if (cockpitEntity == null || cockpitEntity.Scene == null)
                return;

            var blockTbCtrl = inputHandler?.TryGet<Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent>();
            var tbIh = inputHandler?.TryGet<Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.ToolbarInputHandlerComponent>();
            Entity? adapterObserved = blockTbCtrl != null && _btcAdapterField?.GetValue(blockTbCtrl) is object adapterObj
                ? _btcAdapterObservedProp?.GetValue(adapterObj) as Entity
                : null;
            object? ihObserver = tbIh != null ? _tbIhObserverField?.GetValue(tbIh) : null;

            var inGameUi = clientSession.TryGet<Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent>();
            var tbVm = GetActiveToolbarViewModel(inGameUi);
            object? vmStateHandler = tbVm != null ? _tbVmStateHandlerField?.GetValue(tbVm) : null;
            int curVmPage = tbVm != null && _tbVmCurIndexField != null ? (int)_tbVmCurIndexField.GetValue(tbVm)! : -1;
            int curVmPageTiles = tbVm != null && _tbVmCurrentTilesField?.GetValue(tbVm) is System.Collections.ICollection c ? c.Count : -1;
            int vmSlotCount = tbVm?.ToolbarTileViewModels?.Count ?? -1;

            int toolbarIndex = blockTbCtrl != null ? ResolveCockpitToolbarIndex(blockTbCtrl, cockpitEntity) : -1;
            object? tbModel = blockTbCtrl != null ? _btcModelField?.GetValue(blockTbCtrl) : null;
            int providerRows = blockTbCtrl?.Tiles?.Count ?? -1;

            bool hasInputKindToolbar = cockpitCtrl.ConsumedInputKindsCurrent.Contains(_toolbarInputKindTag);
            bool blockersKnown = TryReadBlockersCount(tbIh, out int blockersCount);
            bool ihActive = tbIh != null && tbIh.IsToolbarActive;
            bool wrapperOpen = tbIh?.CurrentToolbar?.IsOpen ?? false;

            string sig = $"{sessionGen}_{cockpitEntity.GetHashCode()}_{inputHandler?.GetHashCode() ?? 0}_{toolbarIndex}_{tbModel != null}_{providerRows}_{curVmPage}_{vmSlotCount}_{ihActive}_{hasInputKindToolbar}_{blockersCount}_{wrapperOpen}_{ReferenceEquals(vmStateHandler, blockTbCtrl)}_{tbVm?.Visible}";
            LogOnce("cockpit_tb_diag_" + sig,
                $"[CockpitToolbarDiag] gen={sessionGen}, id={(long)localId}, cockpit={cockpitEntity.GetHashCode()}, ihEntity={inputHandler?.GetHashCode() ?? 0}, adapterObs={adapterObserved?.GetHashCode() ?? 0}, ihObsMatch={ReferenceEquals(ihObserver, cockpitCtrl)}, tbIdx={toolbarIndex}, modelLoaded={tbModel != null}, rows={providerRows}, vmMatch={ReferenceEquals(vmStateHandler, blockTbCtrl)}, vmState={vmStateHandler?.GetType().Name ?? "null"}, page={curVmPage}, pageTiles={curVmPageTiles}, vmSlots={vmSlotCount}, ihActive={ihActive}, hasKind={hasInputKindToolbar}, blockers={blockersCount}, blockersKnown={blockersKnown}, wrapperOpen={wrapperOpen}, vmVisible={tbVm?.Visible}");

            if (inputHandler == null || blockTbCtrl == null || tbIh == null || toolbarIndex < 0)
                return;

            // Keep _toolbarIndex aligned with the true ToolsToolbar index on the server composition.
            _btcIndexField?.SetValue(blockTbCtrl, toolbarIndex);

            // P2: If _toolbarModel already exists with valid rows while controller.Tiles is still empty, connect its rows without extra TryGetToolbar.
            if (tbModel is Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel existingModel &&
                providerRows == 0 &&
                existingModel.Tiles.Count > 0)
            {
                if (TryApplyCockpitToolbarModel(blockTbCtrl, null, stillValid: true, () => { }))
                {
                    EnsureCockpitToolbarUiOnDispatcher(clientSession, players, sessionGen, cockpitCtrl, inputHandler, blockTbCtrl, tbIh);
                }
                return;
            }

            if (tbModel == null || providerRows == 0)
            {
                var btr = clientSession.TryGet<Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarReplicationSessionComponent>();
                if (btr != null && _btrTryGetToolbarMethod != null)
                {
                    var key = new CockpitToolbarRetryKey(sessionGen, cockpitEntity.GetHashCode(), inputHandler.GetHashCode(), toolbarIndex);
                    if (!_cockpitToolbarRetries.TryGetValue(key, out var retry))
                    {
                        retry = new CockpitToolbarRetryState();
                        _cockpitToolbarRetries[key] = retry;
                    }

                    long nowMs = Environment.TickCount64;
                    if (retry.InFlight && nowMs - retry.InFlightSinceTickMs >= CockpitToolbarStaleRequestMs)
                    {
                        LogOnce($"cockpit_tb_timeout_{key.CockpitHash}_{retry.Attempts}",
                            $"[CockpitToolbarDiag] Previous TryGetToolbar request timed out after {nowMs - retry.InFlightSinceTickMs}ms (attempt={retry.Attempts}); releasing slot.");
                        retry.InFlight = false;
                        retry.ActiveRequestId = 0;
                    }

                    if (!retry.InFlight &&
                        retry.Attempts < MaxCockpitToolbarRetries &&
                        (retry.Attempts == 0 || nowMs - retry.LastAttemptTickMs >= CockpitToolbarRetryCooldownMs))
                    {
                        long reqId = Interlocked.Increment(ref _cockpitNextRequestId);
                        retry.InFlight = true;
                        retry.Attempts++;
                        retry.LastAttemptTickMs = nowMs;
                        retry.InFlightSinceTickMs = nowMs;
                        retry.ActiveRequestId = reqId;

                        try
                        {
                            if (_btrTryGetToolbarMethod.Invoke(btr, new object[] { cockpitEntity, toolbarIndex }) is
                                Keen.VRage.Library.Threading.Task<Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel> vrTask)
                            {
                                AttachVrageTaskContinuation(vrTask, (fetchedModel, fetchErr) =>
                                {
                                    void ProcessOnDcs()
                                    {
                                        try
                                        {
                                            if (retry.ActiveRequestId == reqId)
                                            {
                                                retry.InFlight = false;
                                                retry.ActiveRequestId = 0;
                                            }

                                            if (fetchErr != null)
                                            {
                                                RecordShieldCatch("ReconcileCockpitToolbar.TryGetToolbar", fetchErr);
                                                return;
                                            }

                                            bool isCurrentReq = retry.ActiveRequestId == 0 || retry.ActiveRequestId == reqId;
                                            bool stillValid =
                                                isCurrentReq &&
                                                sessionGen == CurrentSessionGeneration &&
                                                !clientSession.IsUnloading &&
                                                cockpitEntity.Scene != null &&
                                                inputHandler.Scene != null &&
                                                ResolveActiveCockpitPair(players.LocalPlayerController) is { } curPair &&
                                                ReferenceEquals(curPair.CockpitCtrl, cockpitCtrl) &&
                                                ReferenceEquals(curPair.InputHandler, inputHandler);

                                            bool applied = TryApplyCockpitToolbarModel(
                                                blockTbCtrl,
                                                fetchedModel,
                                                stillValid,
                                                () =>
                                                {
                                                    try
                                                    {
                                                        _btrDetachMethod?.Invoke(btr, new object[] { cockpitEntity, toolbarIndex });
                                                    }
                                                    catch (Exception detachEx)
                                                    {
                                                        RecordShieldCatch("ReconcileCockpitToolbar.Detach", detachEx);
                                                    }
                                                });
                                            if (applied)
                                            {
                                                EnsureCockpitToolbarUiOnDispatcher(clientSession, players, sessionGen, cockpitCtrl, inputHandler, blockTbCtrl, tbIh);
                                            }
                                        }
                                        catch (Exception cbEx)
                                        {
                                            if (retry.ActiveRequestId == reqId)
                                            {
                                                retry.InFlight = false;
                                                retry.ActiveRequestId = 0;
                                            }
                                            RecordShieldCatch("ReconcileCockpitToolbar.Completion", cbEx);
                                        }
                                    }

                                    var dcsScene = cockpitEntity.Scene;
                                    if (dcsScene != null)
                                    {
                                        dcsScene.MoveToDCS<TransformsFinalized>().OnCompleted(ProcessOnDcs);
                                    }
                                    else
                                    {
                                        ProcessOnDcs();
                                    }
                                });
                            }
                            else
                            {
                                retry.InFlight = false;
                                retry.ActiveRequestId = 0;
                            }
                        }
                        catch (Exception invokeEx)
                        {
                            retry.InFlight = false;
                            retry.ActiveRequestId = 0;
                            RecordShieldCatch("ReconcileCockpitToolbar.Invoke", invokeEx);
                        }
                    }
                }
            }
            else if (!ihActive || !wrapperOpen || !ReferenceEquals(vmStateHandler, blockTbCtrl) || curVmPage < 0 || vmSlotCount == 0)
            {
                EnsureCockpitToolbarUiOnDispatcher(clientSession, players, sessionGen, cockpitCtrl, inputHandler, blockTbCtrl, tbIh);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ReconcileCockpitToolbar", ex);
        }
    }

    private static void EnsureCockpitToolbarUiOnDispatcher(
        Session clientSession,
        ClientPlayersSessionComponent players,
        long sessionGen,
        Keen.Game2.Client.WorldObjects.CubeBlocks.Cockpit.CockpitControllableComponent cockpitCtrl,
        Entity inputHandler,
        Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent blockTbCtrl,
        Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.ToolbarInputHandlerComponent tbIh)
    {
        if (Interlocked.CompareExchange(ref _cockpitUiPostPending, 1, 0) != 0)
            return;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (sessionGen != CurrentSessionGeneration || clientSession.IsUnloading || inputHandler.Scene == null)
                    return;

                var curPair = ResolveActiveCockpitPair(players.LocalPlayerController);
                if (curPair == null || !ReferenceEquals(curPair.Value.CockpitCtrl, cockpitCtrl) || !ReferenceEquals(curPair.Value.InputHandler, inputHandler))
                    return;

                bool hasInputKind = cockpitCtrl.ConsumedInputKindsCurrent.Contains(_toolbarInputKindTag);
                if (!TryReadBlockersCount(tbIh, out int blockers))
                    return;

                var inGameUi = clientSession.TryGet<Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent>();
                ReconcileCockpitUiState(
                    tbIh,
                    blockTbCtrl,
                    () => GetActiveToolbarViewModel(inGameUi),
                    hasInputKind,
                    blockers,
                    () => _tbIhSetActiveMethod?.Invoke(tbIh, new object[] { true }),
                    () =>
                    {
                        var wrapper = tbIh.CurrentToolbar;
                        if (wrapper != null)
                        {
                            _tbWrapperOpenMethod?.Invoke(wrapper, new object[] { true });
                        }
                    },
                    EnsureToolbarScreenSelectedPage);
            }
            catch (Exception ex)
            {
                RecordShieldCatch("ReconcileCockpitToolbar.UIUpdate", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _cockpitUiPostPending, 0);
            }
        });
    }

    internal static bool TryApplyCockpitToolbarModel(
        Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent blockTbCtrl,
        Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel? fetchedModel,
        bool stillValid,
        Action detachExtraRef)
    {
        EnsureCockpitToolbarReflectionInitialized();
        if (!stillValid || blockTbCtrl == null)
        {
            if (fetchedModel != null)
                detachExtraRef();
            return false;
        }

        if (_btcModelField?.GetValue(blockTbCtrl) is Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel existingModel)
        {
            if (fetchedModel != null)
            {
                detachExtraRef();
            }

            if (blockTbCtrl.Tiles.Count == 0 && existingModel.Tiles.Count > 0)
            {
                foreach (var row in existingModel.Tiles)
                    blockTbCtrl.Tiles.Add(row);
                return true;
            }
            return false;
        }

        if (fetchedModel == null)
            return false;

        try
        {
            _btcModelField?.SetValue(blockTbCtrl, fetchedModel);
            if (blockTbCtrl.Tiles.Count == 0 && fetchedModel.Tiles.Count > 0)
            {
                foreach (var row in fetchedModel.Tiles)
                    blockTbCtrl.Tiles.Add(row);
            }
            return true;
        }
        catch
        {
            _btcModelField?.SetValue(blockTbCtrl, null);
            detachExtraRef();
            throw;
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
            object? sessComp = _oopSessionCompProp?.GetValue(self) ?? _oopSessionCompField?.GetValue(self);
            object? netMapper = sessComp != null ? (_oopNetIdMapperProp?.GetValue(sessComp) ?? _oopNetIdMapperField?.GetValue(sessComp)) : null;

            for (int i = 0; i < signals.Count; i++)
            {
                object? boxedSignal = signals[i];
                if (boxedSignal == null)
                    continue;

                if (ShouldFilterOutboundSignal(self, netMapper, isServer, boxedSignal, deepGraphScan: false, out string? filterReason))
                {
                    long total = Interlocked.Increment(ref _filteredServerSignalsCount);
                    MaybeLogRateLimited(ref _lastFilteredSignalSummaryTicks,
                        $"[NetPerf] Pre-filtered outbound signal(s) ({filterReason ?? "unpaired/unreplicated"}, total={total}).");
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

    private static void DetourOopDispatchMessages(object self)
    {
        if (self == null || _oopDispatchBatchAction == null)
            return;

        try
        {
            SanitizeQueuedOutboundSignals(self, dropAllEntitySignals: false, deepGraphScan: false);
            _oopDispatchBatchAction(self, true);
        }
        catch (SerializationException ex) when (IsNoMatchingLocalPairing(ex))
        {
            RecordShieldCatch("OutOfProcessPeerTransport.DispatchMessages (unpaired outbound entity)", ex);
            try
            {
                int dropped = SanitizeQueuedOutboundSignals(self, dropAllEntitySignals: true, deepGraphScan: true);
                LogOnce("oop_outbound_recover_" + dropped,
                    $"[OutboundSignalGuard] Recovered DispatchMessages batch after dropping {dropped} signal(s) with unmapped entity references.");
                _oopDispatchBatchAction(self, false);
            }
            catch (Exception retryEx)
            {
                RecordShieldCatch("OutOfProcessPeerTransport.DispatchMessages (retry)", retryEx);
                ForceClearSequentialCommunication(self);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("OutOfProcessPeerTransport.DispatchMessages", ex);
        }
    }

    private static int SanitizeQueuedOutboundSignals(object transport, bool dropAllEntitySignals, bool deepGraphScan)
    {
        if (_oopSeqCommField?.GetValue(transport) is not object seqComm)
            return 0;
        if (_seqSignalsField?.GetValue(seqComm) is not IList signals || signals.Count == 0)
            return 0;

        bool isServer = _oopServerTransportType != null && _oopServerTransportType.IsInstanceOfType(transport) && _oopServerIsReplicatedFunc != null;
        object? sessComp = _oopSessionCompProp?.GetValue(transport) ?? _oopSessionCompField?.GetValue(transport);
        object? netMapper = sessComp != null ? (_oopNetIdMapperProp?.GetValue(sessComp) ?? _oopNetIdMapperField?.GetValue(sessComp)) : null;

        var keepIndices = new List<bool>(signals.Count);
        int dropped = 0;
        for (int i = 0; i < signals.Count; i++)
        {
            object? sig = signals[i];
            bool bad = sig == null ||
                       (dropAllEntitySignals && SignalContainsAnyEntity(sig)) ||
                       ShouldFilterOutboundSignal(transport, netMapper, isServer, sig, deepGraphScan, out _);
            keepIndices.Add(!bad);
            if (bad)
                dropped++;
        }

        if (dropped == 0)
            return 0;

        IList? sequence = _seqOrderField?.GetValue(seqComm) as IList;
        int seqSigCount = 0;
        if (sequence != null && sequence.Count > 0)
        {
            for (int i = 0; i < sequence.Count; i++)
            {
                if (sequence[i] is { } v && Convert.ToInt32(v) == 0)
                    seqSigCount++;
            }
        }

        if (sequence != null && seqSigCount == signals.Count)
        {
            var keptSignals = new List<object>(signals.Count - dropped);
            var keptSeq = new List<object>(sequence.Count);
            int sigIdx = 0;
            for (int i = 0; i < sequence.Count; i++)
            {
                object? seqVal = sequence[i];
                int kind = seqVal != null ? Convert.ToInt32(seqVal) : -1;
                if (kind == 0)
                {
                    if (sigIdx < signals.Count && keepIndices[sigIdx])
                    {
                        keptSignals.Add(signals[sigIdx]!);
                        keptSeq.Add(seqVal!);
                    }
                    sigIdx++;
                }
                else if (seqVal != null)
                {
                    keptSeq.Add(seqVal);
                }
            }

            signals.Clear();
            foreach (object s in keptSignals) signals.Add(s);
            sequence.Clear();
            foreach (object q in keptSeq) sequence.Add(q);
        }
        else
        {
            for (int i = signals.Count - 1; i >= 0; i--)
            {
                if (!keepIndices[i])
                    signals.RemoveAt(i);
            }
        }

        long total = Interlocked.Add(ref _filteredServerSignalsCount, dropped);
        MaybeLogRateLimited(ref _lastFilteredSignalSummaryTicks,
            $"[OutboundSignalGuard] Dropped {dropped} queued signal(s) whose referenced entity lost network pairing before DispatchMessages (total={total}).");
        return dropped;
    }

    private static void ForceClearSequentialCommunication(object transport)
    {
        try
        {
            if (_oopSeqCommField?.GetValue(transport) is not object seqComm)
                return;
            (_seqSignalsField?.GetValue(seqComm) as IList)?.Clear();
            (_seqCompletedField?.GetValue(seqComm) as IList)?.Clear();
            (_seqMovedField?.GetValue(seqComm) as IList)?.Clear();
            (_seqOrderField?.GetValue(seqComm) as IList)?.Clear();
        }
        catch
        {
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]> _keenGraphFieldsCache = new();
    [ThreadStatic]
    private static HashSet<object>? _threadGraphVisited;

    private static bool ShouldFilterOutboundSignal(object transport, object? netMapper, bool isServer, object boxedSignal, bool deepGraphScan, out string? reason)
    {
        reason = null;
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
                if (entityObj is Entity ent && !IsEntityValidForOutbound(transport, netMapper, isServer, ent, out reason))
                    return true;
            }

            object? objArg = _recArgObjField?.GetValue(arg);
            if (objArg != null)
            {
                if (objArg is Entity directEnt && !IsEntityValidForOutbound(transport, netMapper, isServer, directEnt, out reason))
                    return true;

                if (deepGraphScan)
                {
                    var visited = _threadGraphVisited ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                    visited.Clear();
                    try
                    {
                        if (ObjectGraphHasBadEntity(objArg, transport, netMapper, isServer, depth: 0, visited, out reason))
                            return true;
                    }
                    finally
                    {
                        visited.Clear();
                    }
                }
            }
        }

        return false;
    }

    private static string SafeEntityLabel(Entity ent)
    {
        try
        {
            return ent.Data.Scene != null ? ent.DebugName : $"DEntity({ent.DEntity})";
        }
        catch
        {
            return "Entity(uninitialized/dead)";
        }
    }

    private static bool IsEntityValidForOutbound(object transport, object? netMapper, bool isServer, Entity ent, out string? reason)
    {
        if (EntityAllocator.IsStub(ent))
        {
            reason = null;
            return true;
        }

        if (netMapper != null && _mapperHasIdOrRetiredFunc != null && !_mapperHasIdOrRetiredFunc(netMapper, ent))
        {
            reason = $"unpaired {SafeEntityLabel(ent)}";
            return false;
        }

        if (isServer && _oopServerIsReplicatedFunc != null)
        {
            bool replicated;
            try
            {
                replicated = _oopServerIsReplicatedFunc(transport, ent);
            }
            catch
            {
                replicated = false;
            }
            if (!replicated)
            {
                reason = $"unreplicated {SafeEntityLabel(ent)}";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private static bool ObjectGraphHasBadEntity(object root, object transport, object? netMapper, bool isServer, int depth, HashSet<object> visited, out string? reason)
    {
        reason = null;
        if (depth >= 4 || !visited.Add(root))
            return false;

        Type t = root.GetType();
        if (t.IsPrimitive || root is string || t.IsEnum)
            return false;

        if (root is Entity ent)
            return !IsEntityValidForOutbound(transport, netMapper, isServer, ent, out reason);

        if (root is IEnumerable enumerable)
        {
            if (t.IsArray)
            {
                Type? elem = t.GetElementType();
                if (elem != null && (elem.IsPrimitive || elem == typeof(string) || elem.IsEnum))
                    return false;
            }

            int limit = 0;
            foreach (object? item in enumerable)
            {
                if (++limit > 64) break;
                if (item != null && ObjectGraphHasBadEntity(item, transport, netMapper, isServer, depth + 1, visited, out reason))
                    return true;
            }
            return false;
        }

        if (t.Namespace?.StartsWith("Keen.", StringComparison.Ordinal) == true)
        {
            FieldInfo[] fields = _keenGraphFieldsCache.GetOrAdd(t, static type =>
            {
                FieldInfo[] all = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var list = new List<FieldInfo>(all.Length);
                for (int i = 0; i < all.Length; i++)
                {
                    FieldInfo f = all[i];
                    if (f.FieldType.IsPrimitive || f.FieldType == typeof(string) || f.FieldType.IsEnum)
                        continue;
                    list.Add(f);
                }
                return list.Count == 0 ? Array.Empty<FieldInfo>() : list.ToArray();
            });

            for (int i = 0; i < fields.Length; i++)
            {
                object? val = fields[i].GetValue(root);
                if (val != null && ObjectGraphHasBadEntity(val, transport, netMapper, isServer, depth + 1, visited, out reason))
                    return true;
            }
        }
        return false;
    }

    private static bool SignalContainsAnyEntity(object boxedSignal)
    {
        if (_recSignalArgsField?.GetValue(boxedSignal) is not IList args)
            return false;
        for (int i = 0; i < args.Count; i++)
        {
            object? arg = args[i];
            if (arg == null) continue;
            object? wrap = _recArgEntityWrapField?.GetValue(arg);
            if (wrap != null && _entityWrapEntityField?.GetValue(wrap) is Entity)
                return true;
            object? objArg = _recArgObjField?.GetValue(arg);
            if (objArg is Entity)
                return true;
        }
        return false;
    }

    private static bool TryPreReserveFloraPhysicsDataTypes()
    {
        if (_floraDataTypesReserved)
            return true;

        // Never invoke RuntimeComponentInfo.For before MetadataManager has an active context,
        // otherwise GetActiveContext() would prematurely lock MetadataManager to the entry assembly alone.
        if (Singleton<MetadataManager>.Instance.ActiveContext == null)
            return false;

        try
        {
            // ComponentInfoIndexer is only registered once VRage.DCS + game bundles have been pushed into MetadataManager.
            RuntimeComponentInfo rci = RuntimeComponentInfo.For(typeof(PlanetFloraSectorPhysicsComponent));
            int[] current = rci.ReservedTypeIds;
            int asymId = RuntimeDataInfo.Of(typeof(AsymmetricDestructionData)).TypeId;
            int minVelId = RuntimeDataInfo.Of(typeof(BreakableBodyMinVelocityOverride)).TypeId;

            if (Array.IndexOf(current, asymId) < 0 || Array.IndexOf(current, minVelId) < 0)
            {
                var list = new List<int>(current.Length + 2);
                list.AddRange(current);
                if (!list.Contains(asymId)) list.Add(asymId);
                if (!list.Contains(minVelId)) list.Add(minVelId);

                FieldInfo? f = typeof(RuntimeComponentInfo).GetField("_reservedTypeIds", BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null)
                {
                    _log("[FloraFix] RuntimeComponentInfo._reservedTypeIds field not found; reservation failed.");
                    return false;
                }

                f.SetValue(rci, list.ToArray());
                int[] verify = rci.ReservedTypeIds;
                if (Array.IndexOf(verify, asymId) < 0 || Array.IndexOf(verify, minVelId) < 0)
                {
                    _log("[FloraFix] ReservedTypeIds verification readback failed.");
                    return false;
                }
            }

            _floraDataTypesReserved = true;
            LogOnce("flora_prereserve", $"[FloraFix] Pre-reserved AsymmetricDestructionData({asymId}) & BreakableBodyMinVelocityOverride({minVelId}) slots on PlanetFloraSectorPhysicsComponent.");
            return true;
        }
        catch (KeyNotFoundException)
        {
            // MetadataContext has not finished loading ComponentInfoIndexer yet; retry on subsequent OnMetadataReady.
            return false;
        }
        catch (Exception ex)
        {
            RecordShieldCatch("TryPreReserveFloraPhysicsDataTypes", ex);
            return false;
        }
    }

    private static void CleanupPartiallyInitializedFloraPhysics(PlanetFloraSectorPhysicsComponent self)
    {
        try
        {
            if (_floraColliderField?.GetValue(self) is ICompoundCollider col)
            {
                try { col.Dispose(); } catch { }
                _floraColliderField.SetValue(self, null);
            }

            _rbColliderField?.SetValue(self, null);

            if (_rbInitializedField?.GetValue(self) is true)
            {
                try
                {
                    _rbBaseDestroyAction?.Invoke(self);
                }
                catch { }
                _rbInitializedField.SetValue(self, false);
            }
        }
        catch
        {
        }
    }

    private static void DetourPlanetFloraSectorPhysicsInit(object selfObj, object obObj)
    {
        if (selfObj is not PlanetFloraSectorPhysicsComponent self || obObj is not PlanetFloraSectorPhysicsComponentObjectBuilder ob)
            return;

        // Validate Entity/Scene/DEntity BEFORE allocating any native collider so invalid contexts never leak colliders
        // or leave a partially-initialized Flora entity pretending Init succeeded.
        if (self.Entity == null)
        {
            RecordShieldCatch("PlanetFloraSectorPhysicsComponent.Init (null Entity)", null);
            throw new InvalidOperationException("PlanetFloraSectorPhysicsComponent.Init called with null Entity.");
        }

        DEntityContext ctx = self.Entity.Data;
        if (ctx.Scene == null || ctx.Entity == DEntity.Empty)
        {
            RecordShieldCatch("PlanetFloraSectorPhysicsComponent.Init (null DEntityContext.Scene)", null);
            throw new InvalidOperationException("PlanetFloraSectorPhysicsComponent.Init called with invalid DEntityContext.Scene.");
        }

        if (!_floraDataTypesReserved)
        {
            TryPreReserveFloraPhysicsDataTypes();
        }

        int maxSubColliders = ob.MaxSubColliders == 0 ? 20000 : ob.MaxSubColliders;
        _floraMaxSubCollidersField?.SetValue(self, maxSubColliders);

        try
        {
            if (_floraPhysicsField?.GetValue(self) is IPhysics physics)
            {
                ICompoundCollider? collider = physics.AllocateCollider<DynamicCompoundColliderArgs>(new DynamicCompoundColliderArgs(maxSubColliders)) as ICompoundCollider;
                if (collider == null)
                {
                    throw new InvalidOperationException("Could not allocate dynamic compound collider for PlanetFloraSectorPhysicsComponent.");
                }
                _floraColliderField?.SetValue(self, collider);
            }

            _floraBaseRigidBodyInitAction?.Invoke(self, ob);

            if (_floraConfigField?.GetValue(self) is not FloraConfiguration floraCfg)
                return;

            if (floraCfg.AsymmetricDestructionDefinition != null)
            {
                ctx.Set(AsymmetricDestructionData.FromDefinition(floraCfg.AsymmetricDestructionDefinition));
            }

            if (floraCfg.DefaultSafeSpeedOverride.HasValue)
            {
                ctx.Set(new BreakableBodyMinVelocityOverride
                {
                    Velocity = floraCfg.DefaultSafeSpeedOverride.Value
                });
            }
        }
        catch (Exception ex)
        {
            CleanupPartiallyInitializedFloraPhysics(self);
            RecordShieldCatch("PlanetFloraSectorPhysicsComponent.Init", ex);
            throw;
        }
    }

    private static void DetourReconnectUnsubscribeFromNetworking(object self)
    {
        if (self == null)
            return;

        // Invoked on both Disconnect/Destroy and ClientConnected -> safe boundary to rotate session generation & clear session fallbacks.
        AdvanceSessionGeneration();
        ClearSessionScopedFallbacks();

        try
        {
            if (_reconnectHandlingFlagField != null)
            {
                object? flagObj = _reconnectHandlingFlagField.GetValue(self);
                if (flagObj is AtomicFlag flag)
                {
                    flag.Clear();
                    _reconnectHandlingFlagField.SetValue(self, flag);
                }
            }

            if (_reconnectSubNetCompField?.GetValue(self) is not Component netComp)
                return;

            Entity? entity = netComp.Entity;
            if (entity == null || !EntityInternalSignalsApi.Constructed(entity))
            {
                LogOnce("relog_unsub_guard", "[RelogShield] Guarded ReconnectComponent.UnsubscribeFromNetworking on already-destroyed previous GameClient entity (prevents fast-relog crash).");
                return;
            }

            if (_reconnectDisconnectSigType != null && _reconnectDisconnectDelType != null && _reconnectOnDisconnectMethod != null)
            {
                Delegate del = Delegate.CreateDelegate(_reconnectDisconnectDelType, self, _reconnectOnDisconnectMethod);
                EntityInternalSignalsApi.Unsubscribe(entity, _reconnectDisconnectSigType, del);
            }

            if (_reconnectShutdownSigType != null && _reconnectShutdownDelType != null && _reconnectOnShutdownMethod != null)
            {
                Delegate del = Delegate.CreateDelegate(_reconnectShutdownDelType, self, _reconnectOnShutdownMethod);
                EntityInternalSignalsApi.Unsubscribe(entity, _reconnectShutdownSigType, del);
            }
        }
        catch (Exception ex)
        {
            RecordShieldCatch("ReconnectComponent.UnsubscribeFromNetworking", ex);
        }
        finally
        {
            try
            {
                _reconnectSubNetCompField?.SetValue(self, null);
            }
            catch
            {
            }
        }
    }

    private static unsafe void DetourOopDispatchDataToRemoteInvocationStub(byte** dataPointers, int loops, Scene scene, object jobContext)
    {
        if (dataPointers == null || loops <= 0 || _getOopCompBindInstance == null)
            return;

        int* strides = (int*)dataPointers[-1];
        while (true)
        {
            object? comp = _getOopCompBindInstance((IntPtr)dataPointers[1]);
            if (comp != null)
            {
                DetourOopDispatchDataToRemote(comp);
            }
            if (--loops == 0)
                break;

            *dataPointers += *strides;
            dataPointers[1] += strides[1];
        }
    }

    internal static void DetourOopDispatchDataToRemote(object self)
    {
        if (self == null)
            return;

        try
        {
            if (_oopCompTransportsField?.GetValue(self) is IDictionary transports)
            {
                foreach (object? transport in transports.Values)
                {
                    if (transport != null)
                    {
                        DetourOopDispatchMessages(transport);
                    }
                }
            }
            _oopCompAfterDispatchMethod?.Invoke(self, null);
        }
        catch (Exception ex)
        {
            RecordShieldCatch("OutOfProcessPeerTransportSessionComponent.DispatchDataToRemote", ex);
        }
    }

    private static unsafe void DetourOopProcessFromRemoteInvocationStub(byte** dataPointers, int loops, Scene scene, object jobContext)
    {
        if (dataPointers == null || loops <= 0 || _getOopCompBindInstance == null)
            return;

        int* strides = (int*)dataPointers[-1];
        while (true)
        {
            object? comp = _getOopCompBindInstance((IntPtr)dataPointers[1]);
            if (comp != null)
            {
                DetourOopProcessFromRemote(comp);
            }
            if (--loops == 0)
                break;

            *dataPointers += *strides;
            dataPointers[1] += strides[1];
        }
    }

    private static readonly string[] _chunkIndexStrings = BuildChunkIndexStrings();
    private static string[] BuildChunkIndexStrings()
    {
        var arr = new string[32];
        for (int i = 0; i < arr.Length; i++) arr[i] = i.ToString();
        return arr;
    }

    private static long _lastPumpBudgetLogTick;
    private static readonly ConditionalWeakTable<object, CoopPacketPump> _packetPumps = new();
    private static readonly object _activePacketPumpsLock = new();
    private static readonly List<WeakReference<CoopPacketPump>> _activePacketPumps = new();

    private sealed class EnginePacketPumpSource : IPacketPumpSource
    {
        private readonly IPeerToPeerSession _communication;

        public EnginePacketPumpSource(IPeerToPeerSession communication)
        {
            _communication = communication;
        }

        public bool TryReadNext(PacketSpanCallback onPacket)
        {
            if (!_communication.TryReadNextMessage(1, out IPeerToPeerSession.Message message))
                return false;

            using (message)
            {
                onPacket(message.RemotePeer, message.GetContents());
            }
            return true;
        }
    }

    internal static CoopPacketPump GetOrCreatePacketPump(object sessionComp)
    {
        return _packetPumps.GetValue(sessionComp, static _ =>
        {
            var pump = new CoopPacketPump(PacketPumpOptions.Default);
            lock (_activePacketPumpsLock)
            {
                // Prune dead references opportunistically
                for (int i = _activePacketPumps.Count - 1; i >= 0; i--)
                {
                    if (!_activePacketPumps[i].TryGetTarget(out CoopPacketPump? _))
                    {
                        _activePacketPumps.RemoveAt(i);
                    }
                }
                _activePacketPumps.Add(new WeakReference<CoopPacketPump>(pump));
            }
            return pump;
        });
    }

    internal static int GetDeferredPacketCount(object sessionComp)
    {
        if (sessionComp == null) return 0;
        return _packetPumps.TryGetValue(sessionComp, out CoopPacketPump? pump) ? pump.QueuedPacketCount : 0;
    }

    internal static void ClearDeferredPackets(object sessionComp)
    {
        if (sessionComp == null) return;
        if (_packetPumps.TryGetValue(sessionComp, out CoopPacketPump? pump))
        {
            pump.InvalidateSession();
        }
    }

    internal static void InvalidateAllPacketPumps()
    {
        List<CoopPacketPump>? snapshot = null;
        lock (_activePacketPumpsLock)
        {
            for (int i = _activePacketPumps.Count - 1; i >= 0; i--)
            {
                if (_activePacketPumps[i].TryGetTarget(out CoopPacketPump? pump))
                {
                    snapshot ??= new List<CoopPacketPump>(_activePacketPumps.Count);
                    snapshot.Add(pump);
                }
                else
                {
                    _activePacketPumps.RemoveAt(i);
                }
            }
        }
        if (snapshot == null) return;
        for (int i = 0; i < snapshot.Count; i++)
        {
            snapshot[i].InvalidateSession();
        }
    }

    internal static void InvalidatePeerInPacketPumps(GameServiceUser peer)
    {
        List<CoopPacketPump>? snapshot = null;
        lock (_activePacketPumpsLock)
        {
            for (int i = _activePacketPumps.Count - 1; i >= 0; i--)
            {
                if (_activePacketPumps[i].TryGetTarget(out CoopPacketPump? pump))
                {
                    snapshot ??= new List<CoopPacketPump>(_activePacketPumps.Count);
                    snapshot.Add(pump);
                }
                else
                {
                    _activePacketPumps.RemoveAt(i);
                }
            }
        }
        if (snapshot == null) return;
        for (int i = 0; i < snapshot.Count; i++)
        {
            snapshot[i].InvalidatePeer(peer);
        }
    }

    internal static unsafe void DetourOopProcessFromRemote(object self)
    {
        if (self == null)
            return;

        CoopPerfDiagnostics.RecordMainTickGap();
        PacketPumpRunReport report = default;
        bool hasReport = false;

        try
        {
            IPeerToPeerSession? communication = _oopCompGetCommFunc?.Invoke(self);
            if (communication == null)
                return;

            _oopCompOverrideReplayAction?.Invoke(self);

            CoopPacketPump pump = GetOrCreatePacketPump(self);
            var source = new EnginePacketPumpSource(communication);
            report = pump.Pump(
                source,
                (remotePeer, payload) =>
                {
                    object? transport = _oopCompTryGetTransportFunc?.Invoke(self, remotePeer);
                    if (transport == null)
                        return 0;

                    return ProcessOopPacket(transport, payload);
                },
                ex => RecordShieldCatch("OutOfProcessPeerTransportSessionComponent.ProcessFromRemote", ex));
            hasReport = true;
        }
        catch (Exception ex)
        {
            RecordShieldCatch("OutOfProcessPeerTransportSessionComponent.ProcessFromRemote", ex);
        }
        finally
        {
            if (hasReport)
            {
                CoopPerfDiagnostics.RecordPacketPumpRun(in report);
                if (report.StoppedByBudget)
                {
                    long now = Environment.TickCount64;
                    long prev = Interlocked.Read(ref _lastPumpBudgetLogTick);
                    if (now - prev >= 5000 && Interlocked.CompareExchange(ref _lastPumpBudgetLogTick, now, prev) == prev)
                    {
                        _log($"[NetPerf] ProcessFromRemote hit pump budget ({report.TotalMs:F1}ms, pkts={report.PacketsProcessed}, bytes={report.BytesProcessed}, queued={report.QueuedPacketsRemaining}).");
                    }
                }
            }
        }
    }

    private static unsafe int ProcessOopPacket(object transport, ReadOnlySpan<byte> data)
    {
        if (_oopCreateDeserializeCtxFunc == null || _oopDispatchChunkAction == null)
            return 0;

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
                string chunkName = i == 0 ? "[Main]" : (i < _chunkIndexStrings.Length ? _chunkIndexStrings[i] : i.ToString());
                try
                {
                    object item = reader.ReadChunk<object>(chunkName);
                    if (item != null)
                        chunks.Add(item);
                }
                catch (SerializationException ex) when (IsNoMatchingLocalPairing(ex))
                {
                    RecordPairingSkip(chunkName, ex);
                }
            }
        }

        int processed = chunks.Count;
        bool trackMotion = CoopPerfDiagnostics.Enabled;
        for (int i = 0; i < processed; i++)
        {
            object chunk = chunks[i];
            if (trackMotion && chunk.GetType().Name == "SampledDataBatch")
            {
                bool hasBefore = TryReadLocalCharacterTransform(transport, out Keen.VRage.Core.WorldTransform beforeWt);
                _oopDispatchChunkAction(transport, chunk);
                double dist = -1.0;
                double angleDeg = -1.0;
                if (hasBefore && TryReadLocalCharacterTransform(transport, out Keen.VRage.Core.WorldTransform afterWt))
                {
                    dist = Vector3D.Distance(beforeWt.Position, afterWt.Position);
                    float dot = Math.Clamp(Math.Abs(Quaternion.Dot(beforeWt.Orientation, afterWt.Orientation)), -1f, 1f);
                    angleDeg = 2.0 * Math.Acos(dot) * (180.0 / Math.PI);
                }
                CoopPerfDiagnostics.RecordMotionArrivalAndPoseDelta(dist, angleDeg, Stopwatch.GetTimestamp());
            }
            else
            {
                _oopDispatchChunkAction(transport, chunk);
            }
        }
        chunks.Clear();
        return processed;
    }

    private static bool TryReadLocalCharacterTransform(object transport, out Keen.VRage.Core.WorldTransform wt)
    {
        wt = default;
        try
        {
            object? sessComp = _oopSessionCompProp?.GetValue(transport) ?? _oopSessionCompField?.GetValue(transport);
            if (sessComp is SessionComponent comp && comp.Entity != null)
            {
                ClientPlayersSessionComponent? players = comp.Entity.GetSession<ClientPlayersSessionComponent>();
                Entity? localChar = players?.LocalPlayerController?.GetTopControllable<CharacterControllableComponent>()?.Entity;
                if (localChar != null)
                {
                    wt = localChar.Data.GetWorldTransform();
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static void RecordPairingSkip(string chunkName, SerializationException ex)
    {
        if (!_config.SuppressPairingLogSpam)
        {
            Log.Default.Warning($"Transport unit failed network pairing, skipping: {ex}");
            return;
        }

        string innerMsg = ex.InnerException?.Message ?? ex.Message;
        int colonIdx = innerMsg.IndexOf(':');
        string sig = colonIdx > 0 ? innerMsg.Substring(0, colonIdx) : innerMsg;
        if (sig.Length > 64) sig = sig.Substring(0, 64);

        long nowMs = Environment.TickCount64;
        long sigCount;
        long firstMs;
        lock (_pairingSkipLock)
        {
            if (!_pairingSkipStats.TryGetValue(sig, out PairingSkipStat? stat))
            {
                if (_pairingSkipStats.Count >= 128) _pairingSkipStats.Clear();
                stat = new PairingSkipStat { FirstTickMs = nowMs, LastTickMs = nowMs, Count = 1 };
                _pairingSkipStats[sig] = stat;
            }
            else
            {
                stat.Count++;
                stat.LastTickMs = nowMs;
            }
            sigCount = stat.Count;
            firstMs = stat.FirstTickMs;
        }

        long total = Interlocked.Increment(ref _suppressedPairingErrorsCount);
        if (sigCount == 1)
        {
            _log($"[NetPerf] First pairing skip chunk={chunkName} sig={sig}: {innerMsg}");
        }
        else
        {
            MaybeLogRateLimited(ref _lastPairingSummaryTicks,
                $"[NetPerf] Pairing skip summary: sig={sig} count={sigCount} total={total} windowMs={nowMs - firstMs}.");
        }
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

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Keen.Game2.Client.GameSystems.CameraSystems;
using Keen.Game2.Client.GameSystems.GPS;
using Keen.Game2.Client.GameSystems.OreDetection;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.WorldObjects.Voxels;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.Replications;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Definitions;
using Keen.VRage.Voxels.Storage.Bitmaps;
using Keen.VRage.Voxels.Storage.Planet;
using Keen.VRage.Voxels.Storage.Planet.Composite;

namespace SE2CoopMod;

internal readonly record struct ClientOreDiagnosticsSnapshot(
    bool HasLocalCharacter,
    string LocalCharId,
    string EquippedDrillName,
    bool HasDetectionEnabledTag,
    bool DetectorEnabled,
    float DetectorRange,
    int HudMarkersCount,
    int PlanetCount,
    bool AnyClientOnlyPlanet,
    int SyncedSectors,
    int SyncedDeposits,
    int CompositionDepositsCount,
    int GpsTrackedDetectors,
    bool GpsEnabled,
    bool PlayerDataReplicated,
    bool HasGpsCamera,
    bool HasGpsController)
{
    public string ToDiagnosticString() =>
        $"[OreDiag] Char={(HasLocalCharacter ? LocalCharId : "none")} Drill={(string.IsNullOrEmpty(EquippedDrillName) ? "none" : EquippedDrillName)} " +
        $"Tag={HasDetectionEnabledTag} DetEnabled={DetectorEnabled} Range={DetectorRange:F0}m HUDMarkers={HudMarkersCount} " +
        $"Planets={PlanetCount} ClientOnlyPlanet={AnyClientOnlyPlanet} SyncedSectors={SyncedSectors} SyncedDeposits={SyncedDeposits} " +
        $"CompDeposits={CompositionDepositsCount} GpsDetectors={GpsTrackedDetectors} GpsEnabled={GpsEnabled} " +
        $"PpdRep={PlayerDataReplicated} GpsCam={HasGpsCamera} GpsCtrl={HasGpsController}";
}

/// <summary>
/// Deterministically materializes local PlanetCompositeOreDeposit entries on joined client planets
/// (!VoxelPlanetComponent.SharingInProcess) using off-thread sector preparation, an LRU cache,
/// deduplicated requests, and a strict per-tick DCS commit budget (~1.5 ms across all planets).
/// </summary>
internal static class CoopClientOreSync
{
    internal readonly record struct OreDepositSpec(Vector3 DepositCenter, float Radius, VoxelMaterialDefinition Material);

    private sealed class PlanetSyncState
    {
        public readonly object SyncRoot = new();
        public long SessionGen;
        public int PlanetSeed;
        public object? SectorStorage;
        public object? SurfaceLayer;
        public float SectorSize;
        public float FaceSize;
        public int SizeRatio;
        public int ConsecutiveFailures;
        public long BackoffUntilTicks;
        public byte LastCenterFace = byte.MaxValue;
        public Vector2I LastCenterOffset = new Vector2I(int.MinValue, int.MinValue);
        public double LastEnterRadius = -1;
        public readonly Dictionary<long, SectorDepositEntry> LoadedSectors = new();
    }

    private sealed class SectorDepositEntry
    {
        public Vector3 ApproximateWorldCenter;
        public readonly List<object> CompositeDepositBoxes = new();
    }

    private sealed class SectorPrepRequest
    {
        public long SessionGen;
        public int PlanetHash;
        public int PlanetSeed;
        public long PackedSectorId;
        public object SectorStorage = null!;
        public object SectorId = null!;
        public BoundingBox2 ProjRange;
        public Vector3 ShapeCenter;
        public Vector3 ApproxCenterLocal;
        public double DistSq;
    }

    private sealed class PreparedSectorResult
    {
        public long SessionGen;
        public int PlanetHash;
        public int PlanetSeed;
        public long PackedSectorId;
        public Vector3 ApproxCenterLocal;
        public OreDepositSpec[] Deposits = Array.Empty<OreDepositSpec>();
        public bool Failed;
    }

    private const int MaxCommitSectorsPerTick = 2;
    private const int MaxUnloadSectorsPerTick = 4;
    private const double CommitBudgetMs = 1.5;
    private const int MaxPrepQueueSize = 8;
    private const int MaxSectorCacheEntries = 512;
    private const double MinSyncEnterRadiusMeters = 800.0;
    private const double HysteresisMarginMeters = 500.0;
    private const int MaxConsecutivePlanetFailures = 3;

    private static readonly object _reflectionLock = new();
    private static readonly object _stateLock = new();
    private static readonly Dictionary<(long SessionGen, int PlanetHash), PlanetSyncState> _planetStates = new();
    private static readonly HashSet<Entity> _trackedClientDrills = new(ReferenceEqualityComparer.Instance);
    private static ClientOreDiagnosticsSnapshot? _lastDiagSnapshot;

    // LRU sector cache keyed by (PlanetSeed, PackedSectorId)
    private static readonly object _cacheLock = new();
    private static readonly Dictionary<(int Seed, long PackedId), LinkedListNode<((int Seed, long PackedId) Key, OreDepositSpec[] Deposits)>> _sectorOreCache = new();
    private static readonly LinkedList<((int Seed, long PackedId) Key, OreDepositSpec[] Deposits)> _sectorOreLru = new();
    private static long _cacheHits;
    private static long _cacheMisses;

    // Background sector prep queue & deduplication
    private static readonly object _prepLock = new();
    private static readonly HashSet<(long SessionGen, int PlanetHash, long PackedId)> _inFlightOrQueued = new();
    private static readonly Queue<SectorPrepRequest> _pendingPrepQueue = new();
    private static readonly ConcurrentQueue<PreparedSectorResult> _completedPrepQueue = new();
    private static int _prepWorkerRunning;
    private static long _dedupSkipped;

    private static bool _reflectionAttempted;
    private static bool _reflectionReady;

    // Reflected VRage.Voxels internals
    private static PropertyInfo? _planetSharingInProcessProp;
    private static PropertyInfo? _planetStorageProp;
    private static PropertyInfo? _storageDataProviderProp;
    private static PropertyInfo? _planetProviderProp;
    private static PropertyInfo? _storageShapeProp;
    private static Type? _planetStorageProviderConcreteType;
    private static PropertyInfo? _shapeRadiusProp;
    private static PropertyInfo? _shapeOuterRadiusProp;
    private static PropertyInfo? _shapeCenterProp;
    private static MethodInfo? _shapeSampleMethod;
    private static PropertyInfo? _detailCompositionProp;
    private static FieldInfo? _detailCompositionField;
    private static MethodInfo? _compAddDepositMethod;
    private static MethodInfo? _compRemoveDepositMethod;
    private static MethodInfo? _compUseImmutableMethod;
    private static FieldInfo? _immutableDepositsField;
    private static PropertyInfo? _treeCountProp;

    private static Type? _compositeDepositDataType;
    private static FieldInfo? _cddDepositField;
    private static FieldInfo? _cddBoxField;
    private static FieldInfo? _cddIntentField;
    private static FieldInfo? _cddIdField;
    private static object? _intentAddBoxed;
    private static object? _intentRemoveBoxed;

    private static Type? _sectorStorageType;
    private static ConstructorInfo? _sectorStorageCtor;
    private static PropertyInfo? _storageOreConfigProp;
    private static PropertyInfo? _storageHeightRangesProp;
    private static FieldInfo? _storageSurfaceField;
    private static FieldInfo? _storageClipmapLayersField;

    private static MethodInfo? _layerComputeTargetClipmapMethod;
    private static MethodInfo? _clipmapGetCellIdMethod;
    private static Type? _sectorHelpersType;
    private static MethodInfo? _helpersGetSectorSizeMethod;
    private static MethodInfo? _helpersGetSectorProjRangeMethod;
    private static MethodInfo? _helpersGetNeighborSectorMethod;
    private static MethodInfo? _helpersConvertCellIdMethod;

    private static Type? _sectorIdType;
    private static ConstructorInfo? _sectorIdCtor;
    private static Func<object, byte>? _sectorIdFaceGetter;
    private static Func<object, Vector2I>? _sectorIdOffsetGetter;
    private static Func<object, int>? _sectorIdLayerGetter;
    private static bool _reflectionFailureLogged;

    private static Type? _sectorBuilderType;
    private static ConstructorInfo? _sectorBuilderCtor;
    private static PropertyInfo? _builderOresProp;
    private static PropertyInfo? _builderGenerationTaskProp;
    private static MethodInfo? _builderDisposeMethod;
    private static FieldInfo? _orePositionField;
    private static FieldInfo? _oreRadiusField;
    private static FieldInfo? _oreMaterialField;
    private static Type? _sizeEstimatorDataType;
    private static Delegate? _nullDepsCallbackDelegate;

    private static Type? _envSpawnerImplType;
    private static MethodInfo? _getSurfaceEnvMethod;
    private static MethodInfo? _getUndergroundEnvMethod;
    private static MethodInfo? _requestPrefabMethod;

    internal static (long Hits, long Misses, long DedupSkipped, int CachedCount) GetCacheStats()
    {
        lock (_cacheLock)
        {
            return (Volatile.Read(ref _cacheHits), Volatile.Read(ref _cacheMisses), Volatile.Read(ref _dedupSkipped), _sectorOreCache.Count);
        }
    }

    internal static void ClearAll()
    {
        lock (_prepLock)
        {
            _pendingPrepQueue.Clear();
            _inFlightOrQueued.Clear();
        }
        while (_completedPrepQueue.TryDequeue(out _)) { }

        lock (_stateLock)
        {
            foreach (PlanetSyncState state in _planetStates.Values)
            {
                lock (state.SyncRoot)
                {
                    if (state.SectorStorage is IDisposable disp)
                    {
                        try { disp.Dispose(); } catch { }
                    }
                    state.LoadedSectors.Clear();
                }
            }
            _planetStates.Clear();
            _trackedClientDrills.Clear();
            _lastDiagSnapshot = null;
        }
    }

    internal static void ClearCacheForTest()
    {
        lock (_cacheLock)
        {
            _sectorOreCache.Clear();
            _sectorOreLru.Clear();
        }
        Volatile.Write(ref _cacheHits, 0);
        Volatile.Write(ref _cacheMisses, 0);
        Volatile.Write(ref _dedupSkipped, 0);
    }

    internal static void TrackClientDrill(Entity toolEntity)
    {
        if (toolEntity == null) return;
        lock (_stateLock)
        {
            _trackedClientDrills.Add(toolEntity);
        }
    }

    internal static void DeactivateStaleClientDrills(HashSet<Entity>? currentlyActiveDrills)
    {
        lock (_stateLock)
        {
            if (_trackedClientDrills.Count == 0)
                return;

            var toRemove = new List<Entity>();
            foreach (Entity drill in _trackedClientDrills)
            {
                if (currentlyActiveDrills != null && currentlyActiveDrills.Contains(drill))
                    continue;

                toRemove.Add(drill);
                try
                {
                    if (drill.Scene != null)
                    {
                        if (drill.Data.Has<OreDetectionClientSessionComponent.DetectionEnabledTag>())
                        {
                            drill.Data.TryRemove<OreDetectionClientSessionComponent.DetectionEnabledTag>();
                        }
                        OreDetectorComponent? det = drill.TryGet<OreDetectorComponent>();
                        if (det != null && det.Enabled)
                        {
                            det.SetEnabledLocally(false);
                        }
                    }
                }
                catch
                {
                }
            }

            foreach (Entity dead in toRemove)
            {
                _trackedClientDrills.Remove(dead);
            }
        }
    }

    internal static bool EnsureReflectionInit(Action<string>? log = null)
    {
        lock (_reflectionLock)
        {
            if (_reflectionAttempted)
                return _reflectionReady;
            _reflectionAttempted = true;

            try
            {
                Assembly voxelAsm = typeof(VoxelPlanetComponent).Assembly;
                Assembly voxelClientAsm = typeof(PlanetCompositeDetailComponent).Assembly;

                _planetSharingInProcessProp = typeof(VoxelPlanetComponent).GetProperty("SharingInProcess", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _planetStorageProp = typeof(VoxelPlanetComponent).GetProperty("Storage", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _storageDataProviderProp = _planetStorageProp?.PropertyType.GetProperty("DataProvider", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _planetProviderProp = typeof(VoxelPlanetComponent).GetProperty("Provider", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                Type? iPlanetStorageProviderType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.IPlanetStorageProvider", "IPlanetStorageProvider");
                _planetStorageProviderConcreteType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetStorageProvider", "PlanetStorageProvider");
                Type? planetStorageProviderType = iPlanetStorageProviderType ?? _planetProviderProp?.PropertyType ?? _planetStorageProviderConcreteType;
                _storageShapeProp = planetStorageProviderType?.GetProperty("Shape", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                Type? shapeType = _storageShapeProp?.PropertyType;
                _shapeRadiusProp = shapeType?.GetProperty("Radius", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _shapeOuterRadiusProp = shapeType?.GetProperty("OuterRadius", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _shapeCenterProp = shapeType?.GetProperty("Center", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _shapeSampleMethod = shapeType?.GetMethod("SamplePlanetPosition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(Vector3), typeof(int), typeof(SampledPlanetPosition).MakeByRefType() }, null);
                _detailCompositionProp = typeof(PlanetCompositeDetailComponent).GetProperty("Composition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _detailCompositionField = typeof(PlanetCompositeDetailComponent).GetField("_composition", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? typeof(PlanetCompositeDetailComponent).GetField("<Composition>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);

                Type? providerType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.Composite.PlanetCompositeDetailProvider", "PlanetCompositeDetailProvider");
                _compositeDepositDataType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.Composite.CompositeDepositData", "CompositeDepositData");
                Type? intentType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.Composite.CompositeCheckpointIntent", "CompositeCheckpointIntent");
                _sectorStorageType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.PlanetEnvironmentSectorStorage", "PlanetEnvironmentSectorStorage");
                Type? layerType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetStorageClipmapLayer", "PlanetStorageClipmapLayer");
                Type? clipmapType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.EnvironmentClipmap2D", "EnvironmentClipmap2D");
                _sectorHelpersType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetSectorHelpers", "PlanetSectorHelpers");
                _sectorIdType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.SectorId", "SectorId");
                _sectorBuilderType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.PlanetEnvironmentSectorObjectBuilder", "PlanetEnvironmentSectorObjectBuilder");
                Type? genOreType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.GeneratedPlanetOre", "GeneratedPlanetOre");
                _sizeEstimatorDataType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.SizeEstimatorData", "SizeEstimatorData");
                Type? iEnvSpawnerType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.IEnvironmentSpawner", "IEnvironmentSpawner");
                Type? iEnvDataType = FindType(voxelAsm, voxelClientAsm, "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.IPlanetEnvironmentData", "IPlanetEnvironmentData");

                if ((_planetStorageProp == null && _planetProviderProp == null) ||
                    (_detailCompositionProp == null && _detailCompositionField == null) ||
                    providerType == null || _compositeDepositDataType == null || intentType == null ||
                    _sectorStorageType == null || layerType == null || clipmapType == null ||
                    _sectorHelpersType == null || _sectorIdType == null || _sectorBuilderType == null ||
                    genOreType == null || _sizeEstimatorDataType == null || iEnvSpawnerType == null)
                {
                    log?.Invoke("[OreSync] Missing required VRage.Voxels internal types.");
                    return false;
                }

                _compAddDepositMethod = providerType.GetMethod("AddToComposition", BindingFlags.Public | BindingFlags.Instance, null, new[] { _compositeDepositDataType }, null);
                _compRemoveDepositMethod = providerType.GetMethod("RemoveDepositFromComposition", BindingFlags.Public | BindingFlags.Instance, null, new[] { _compositeDepositDataType }, null);
                _compUseImmutableMethod = providerType.GetMethod("UseImmutable", BindingFlags.NonPublic | BindingFlags.Instance);
                Type? immutableType = providerType.GetNestedType("Immutable", BindingFlags.NonPublic);
                _immutableDepositsField = immutableType?.GetField("Deposits", BindingFlags.Public | BindingFlags.Instance);
                _treeCountProp = _immutableDepositsField?.FieldType.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);

                _cddDepositField = _compositeDepositDataType.GetField("Deposit", BindingFlags.Public | BindingFlags.Instance);
                _cddBoxField = _compositeDepositDataType.GetField("Box", BindingFlags.Public | BindingFlags.Instance);
                _cddIntentField = _compositeDepositDataType.GetField("Intent", BindingFlags.Public | BindingFlags.Instance);
                _cddIdField = _compositeDepositDataType.GetField("Id", BindingFlags.Public | BindingFlags.Instance);
                _intentAddBoxed = Enum.Parse(intentType, "Add");
                _intentRemoveBoxed = Enum.Parse(intentType, "Remove");

                _sectorStorageCtor = _sectorStorageType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)[0];
                _storageOreConfigProp = _sectorStorageType.GetProperty("OreConfiguration", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _storageHeightRangesProp = _sectorStorageType.GetProperty("HeightRangesPerLayer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _storageSurfaceField = _sectorStorageType.GetField("_surface", BindingFlags.NonPublic | BindingFlags.Instance);
                _storageClipmapLayersField = _sectorStorageType.GetField("_clipmapLayers", BindingFlags.NonPublic | BindingFlags.Instance);

                const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                _layerComputeTargetClipmapMethod = layerType.GetMethod("ComputeTargetClipmap", anyInst);
                _clipmapGetCellIdMethod = clipmapType.GetMethod("GetCellIdFromTexCoords", anyInst);
                _helpersGetSectorSizeMethod = _sectorHelpersType.GetMethod("GetSectorSize", anyStatic);
                _helpersGetSectorProjRangeMethod = _sectorHelpersType.GetMethod("GetSectorProjectionRange", anyStatic);
                _helpersGetNeighborSectorMethod = _sectorHelpersType.GetMethod("GetNeighborSector", anyStatic);
                _helpersConvertCellIdMethod = _sectorHelpersType.GetMethod("ConvertCellId", anyStatic);

                _sectorIdCtor = _sectorIdType.GetConstructor(anyInst, null, new[] { typeof(Vector2I), typeof(byte), typeof(int) }, null);
                _sectorIdFaceGetter = BuildMemberGetter<byte>(_sectorIdType, "FaceIndex");
                _sectorIdOffsetGetter = BuildMemberGetter<Vector2I>(_sectorIdType, "SectorOffset");
                _sectorIdLayerGetter = BuildMemberGetter<int>(_sectorIdType, "Layer");

                _sectorBuilderCtor = _sectorBuilderType.GetConstructors(anyInst)[0];
                _builderOresProp = _sectorBuilderType.GetProperty("Ores", anyInst);
                _builderGenerationTaskProp = _sectorBuilderType.GetProperty("GenerationTask", anyInst);
                _builderDisposeMethod = _sectorBuilderType.GetMethod("Dispose", anyInst);
                _orePositionField = genOreType.GetField("Position", anyInst);
                _oreRadiusField = genOreType.GetField("Radius", anyInst);
                _oreMaterialField = genOreType.GetField("Material", anyInst);

                if (iEnvDataType != null && _sectorIdType != null)
                {
                    _nullDepsCallbackDelegate = BuildSafeDependencyCallback(_sectorIdType, iEnvDataType);
                }

                _envSpawnerImplType = BuildDynamicSpawnerType(voxelAsm, iEnvSpawnerType);

                _reflectionReady = _planetSharingInProcessProp != null && (_planetStorageProp != null || _planetProviderProp != null) &&
                    _shapeSampleMethod != null && _shapeRadiusProp != null && _shapeCenterProp != null &&
                    _compAddDepositMethod != null && _compRemoveDepositMethod != null &&
                    _sectorStorageCtor != null && _storageOreConfigProp != null && _storageSurfaceField != null &&
                    _layerComputeTargetClipmapMethod != null && _clipmapGetCellIdMethod != null &&
                    _helpersGetSectorSizeMethod != null && _helpersGetSectorProjRangeMethod != null &&
                    _helpersGetNeighborSectorMethod != null && _helpersConvertCellIdMethod != null &&
                    _sectorIdCtor != null && _sectorIdFaceGetter != null && _sectorIdOffsetGetter != null && _sectorIdLayerGetter != null &&
                    _sectorBuilderCtor != null && _builderOresProp != null && _builderGenerationTaskProp != null && _builderDisposeMethod != null &&
                    _orePositionField != null && _oreRadiusField != null && _oreMaterialField != null &&
                    _nullDepsCallbackDelegate != null && _envSpawnerImplType != null;

                if (!_reflectionReady)
                {
                    if (!_reflectionFailureLogged)
                    {
                        _reflectionFailureLogged = true;
                        log?.Invoke("[OreSync] Incomplete VRage.Voxels reflection binding; client ore sync disabled for this build.");
                    }
                }
                return _reflectionReady;
            }
            catch (Exception ex)
            {
                log?.Invoke("[OreSync] Reflection init failed: " + ex.Message);
                return false;
            }
        }
    }

    private static Delegate? BuildSafeDependencyCallback(Type sectorIdType, Type iEnvDataType)
    {
        try
        {
            Type taskGeneric = typeof(Keen.VRage.Library.Threading.Task<>).MakeGenericType(iEnvDataType);
            Type funcType = typeof(Func<,>).MakeGenericType(sectorIdType, taskGeneric);
            ParameterExpression param = Expression.Parameter(sectorIdType, "_");
            DefaultExpression defaultTask = Expression.Default(taskGeneric);
            return Expression.Lambda(funcType, defaultTask, param).Compile();
        }
        catch
        {
            return null;
        }
    }

    private static Type? FindType(Assembly primary, Assembly secondary, string fullName, string simpleName)
    {
        Type? found = primary.GetType(fullName, false) ?? secondary.GetType(fullName, false);
        if (found != null)
            return found;

        foreach (Assembly asm in new[] { primary, secondary })
        {
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types!;
            }
            foreach (Type? t in types)
            {
                if (t != null && string.Equals(t.Name, simpleName, StringComparison.Ordinal))
                    return t;
            }
        }
        return null;
    }

    private static object? GetCompositionProvider(PlanetCompositeDetailComponent? detailComp)
    {
        if (detailComp == null)
            return null;
        return _detailCompositionProp?.GetValue(detailComp) ?? _detailCompositionField?.GetValue(detailComp);
    }

    private static Type? BuildDynamicSpawnerType(Assembly voxelAsm, Type iEnvSpawnerType)
    {
        var dynName = new AssemblyName("SE2CoopMod.ClientOreSpawnerDyn");
        AssemblyBuilder asmBuilder = AssemblyBuilder.DefineDynamicAssembly(dynName, AssemblyBuilderAccess.Run);
        ModuleBuilder modBuilder = asmBuilder.DefineDynamicModule("Main");

        TypeBuilder attrBuilder = modBuilder.DefineType(
            "System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            typeof(Attribute));
        FieldBuilder attrNameField = attrBuilder.DefineField("_assemblyName", typeof(string), FieldAttributes.Private);
        ConstructorBuilder attrCtor = attrBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            new[] { typeof(string) });
        ILGenerator attrIl = attrCtor.GetILGenerator();
        attrIl.Emit(OpCodes.Ldarg_0);
        attrIl.Emit(OpCodes.Call, typeof(Attribute).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null)!);
        attrIl.Emit(OpCodes.Ldarg_0);
        attrIl.Emit(OpCodes.Ldarg_1);
        attrIl.Emit(OpCodes.Stfld, attrNameField);
        attrIl.Emit(OpCodes.Ret);
        _ = attrBuilder.CreateType();

        string? voxelAsmName = voxelAsm.GetName().Name;
        if (!string.IsNullOrEmpty(voxelAsmName))
        {
            asmBuilder.SetCustomAttribute(new CustomAttributeBuilder(attrCtor, new object[] { voxelAsmName }));
        }

        TypeBuilder tb = modBuilder.DefineType(
            "SE2CoopMod.DynamicClientOreSpawner",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            typeof(object),
            new[] { iEnvSpawnerType });

        FieldBuilder surfField = tb.DefineField("_surfEnvs", typeof(ImmutableArray<SurfaceBiomeEnvironmentDefinition>), FieldAttributes.Public);
        FieldBuilder underField = tb.DefineField("_underEnvs", typeof(ImmutableArray<UndergroundBiomeEnvironmentDefinition>), FieldAttributes.Public);

        ConstructorBuilder ctor = tb.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            new[] { typeof(ImmutableArray<SurfaceBiomeEnvironmentDefinition>), typeof(ImmutableArray<UndergroundBiomeEnvironmentDefinition>) });
        ILGenerator ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_1);
        ctorIl.Emit(OpCodes.Stfld, surfField);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_2);
        ctorIl.Emit(OpCodes.Stfld, underField);
        ctorIl.Emit(OpCodes.Ret);

        foreach (MethodInfo ifaceMethod in iEnvSpawnerType.GetMethods())
        {
            ParameterInfo[] ps = ifaceMethod.GetParameters();
            Type[] pTypes = new Type[ps.Length];
            for (int i = 0; i < ps.Length; i++) pTypes[i] = ps[i].ParameterType;

            MethodBuilder mb = tb.DefineMethod(
                ifaceMethod.Name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                ifaceMethod.ReturnType,
                pTypes);
            ILGenerator il = mb.GetILGenerator();

            switch (ifaceMethod.Name)
            {
                case "CanSpawnInBounds":
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Ret);
                    break;
                case "IsSectorPending":
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    break;
                case "GetSurfaceEnvironments":
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, surfField);
                    il.Emit(OpCodes.Ret);
                    break;
                case "GetUndergroundEnvironments":
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, underField);
                    il.Emit(OpCodes.Ret);
                    break;
                default:
                    if (ifaceMethod.ReturnType == typeof(void))
                    {
                        il.Emit(OpCodes.Ret);
                    }
                    else if (ifaceMethod.ReturnType.IsValueType)
                    {
                        LocalBuilder loc = il.DeclareLocal(ifaceMethod.ReturnType);
                        il.Emit(OpCodes.Ldloca_S, loc);
                        il.Emit(OpCodes.Initobj, ifaceMethod.ReturnType);
                        il.Emit(OpCodes.Ldloc, loc);
                        il.Emit(OpCodes.Ret);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Ret);
                    }
                    break;
            }

            tb.DefineMethodOverride(mb, ifaceMethod);
        }

        _getSurfaceEnvMethod = iEnvSpawnerType.GetMethod("GetSurfaceEnvironments");
        _getUndergroundEnvMethod = iEnvSpawnerType.GetMethod("GetUndergroundEnvironments");
        _requestPrefabMethod = iEnvSpawnerType.GetMethod("RequestPrefab");
        _ = _getSurfaceEnvMethod;
        _ = _getUndergroundEnvMethod;
        _ = _requestPrefabMethod;

        return tb.CreateType();
    }

    internal static object? CreateDynamicSpawnerForTest(
        ImmutableArray<SurfaceBiomeEnvironmentDefinition> surf,
        ImmutableArray<UndergroundBiomeEnvironmentDefinition> under)
    {
        if (!EnsureReflectionInit())
            return null;
        return Activator.CreateInstance(_envSpawnerImplType!, new object[] { surf, under });
    }

    internal static bool TryCreateCompositeDepositData(
        Vector3 planetCenterRelativePos,
        float radius,
        VoxelMaterialDefinition material,
        out PlanetCompositeOreDeposit? deposit,
        out object? compositeDepositData)
    {
        deposit = null;
        compositeDepositData = null;
        if (material == null || radius <= 0f || !EnsureReflectionInit())
            return false;

        deposit = new PlanetCompositeOreDeposit(planetCenterRelativePos, radius, material);
        BoundingBox box = BoundingBox.CreateFromHalfExtent(planetCenterRelativePos, radius);

        object boxed = Activator.CreateInstance(_compositeDepositDataType!)!;
        _cddDepositField!.SetValue(boxed, deposit);
        _cddBoxField!.SetValue(boxed, box);
        _cddIntentField!.SetValue(boxed, _intentAddBoxed!);
        _cddIdField!.SetValue(boxed, -1);
        compositeDepositData = boxed;
        return true;
    }

    internal static int GetCompositionDepositCount(PlanetCompositeDetailComponent? detailComp)
    {
        if (detailComp == null || !EnsureReflectionInit())
            return -1;
        try
        {
            object? provider = GetCompositionProvider(detailComp);
            if (provider == null || _compUseImmutableMethod == null || _immutableDepositsField == null || _treeCountProp == null)
                return -1;

            object? imm = _compUseImmutableMethod.Invoke(provider, null);
            try
            {
                object? tree = imm != null ? _immutableDepositsField.GetValue(imm) : null;
                if (tree != null && _treeCountProp.GetValue(tree) is int c)
                    return c;
            }
            finally
            {
                (imm as IDisposable)?.Dispose();
            }
        }
        catch
        {
        }
        return -1;
    }

    private static bool IsSharingInProcess(VoxelPlanetComponent planet)
    {
        return _planetSharingInProcessProp?.GetValue(planet) is true;
    }

    private static object? TryGetPlanetStorageProvider(VoxelPlanetComponent planet)
    {
        object? raw = _planetProviderProp?.GetValue(planet);
        if (raw == null)
        {
            object? storage = _planetStorageProp?.GetValue(planet);
            if (storage != null)
            {
                raw = _storageDataProviderProp != null
                    ? _storageDataProviderProp.GetValue(storage)
                    : storage.GetType().GetProperty("DataProvider", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(storage);
            }
        }

        // Unwrap PlanetStorageProvider+WithComposition / WithImmutableComposition to concrete PlanetStorageProvider
        object? current = raw;
        for (int depth = 0; depth < 4 && current != null; depth++)
        {
            if (_planetStorageProviderConcreteType == null || _planetStorageProviderConcreteType.IsInstanceOfType(current))
                return current;

            PropertyInfo? innerProp = current.GetType().GetProperty("Provider", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            object? next = innerProp?.GetValue(current);
            if (next == null || ReferenceEquals(next, current))
                break;
            current = next;
        }
        return current;
    }

    private static object? TryGetShapeProvider(object? storageProvider)
    {
        if (storageProvider == null)
            return null;
        if (_storageShapeProp != null)
            return _storageShapeProp.GetValue(storageProvider);
        return storageProvider.GetType().GetProperty("Shape", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(storageProvider);
    }

    private static bool TryGetCachedSector(int seed, long packedId, out OreDepositSpec[] specs)
    {
        lock (_cacheLock)
        {
            if (_sectorOreCache.TryGetValue((seed, packedId), out var node))
            {
                _sectorOreLru.Remove(node);
                _sectorOreLru.AddFirst(node);
                specs = node.Value.Deposits;
                Interlocked.Increment(ref _cacheHits);
                return true;
            }
            Interlocked.Increment(ref _cacheMisses);
            specs = Array.Empty<OreDepositSpec>();
            return false;
        }
    }

    private static void PutCachedSector(int seed, long packedId, OreDepositSpec[] specs)
    {
        lock (_cacheLock)
        {
            var key = (seed, packedId);
            if (_sectorOreCache.TryGetValue(key, out var existing))
            {
                _sectorOreLru.Remove(existing);
                existing.Value = (key, specs);
                _sectorOreLru.AddFirst(existing);
                return;
            }

            if (_sectorOreCache.Count >= MaxSectorCacheEntries && _sectorOreLru.Last != null)
            {
                var last = _sectorOreLru.Last;
                _sectorOreLru.RemoveLast();
                _sectorOreCache.Remove(last.Value.Key);
            }

            var node = _sectorOreLru.AddFirst((key, specs));
            _sectorOreCache[key] = node;
        }
    }

    /// <summary>
    /// Generates ore specs for one sector using PlanetEnvironmentSectorObjectBuilder, verifying
    /// GenerationTask completion and passing a non-null dependency callback.
    /// </summary>
    internal static bool TryGenerateSectorOres(
        int planetSeed,
        object sectorStorage,
        object sectorId,
        BoundingBox2 projRange,
        Vector3 shapeCenter,
        out OreDepositSpec[] deposits,
        Action<string>? log = null)
    {
        deposits = Array.Empty<OreDepositSpec>();
        if (!EnsureReflectionInit(log) || sectorStorage == null || sectorId == null)
            return false;

        object sizeEstimator = Activator.CreateInstance(_sizeEstimatorDataType!, nonPublic: true)!;
        Action<Vector2I> onCleanUp = static _ => { };
        object builder = _sectorBuilderCtor!.Invoke(new object?[]
        {
            sectorId,
            projRange,
            (long)planetSeed,
            sectorStorage,
            sizeEstimator,
            onCleanUp,
            _nullDepsCallbackDelegate
        });

        try
        {
            // Verify GenerationTask completed cleanly before reading Ores
            if (_builderGenerationTaskProp?.GetValue(builder) is Keen.VRage.Library.Threading.Task genTask)
            {
                try
                {
                    genTask.GetAwaiter().GetResult();
                }
                catch
                {
                    return false;
                }
            }

            if (_builderOresProp!.GetValue(builder) is IEnumerable ores)
            {
                var list = new List<OreDepositSpec>(8);
                foreach (object? oreObj in ores)
                {
                    if (oreObj == null) continue;
                    Vector3 pos = (Vector3)_orePositionField!.GetValue(oreObj)!;
                    float radius = (float)_oreRadiusField!.GetValue(oreObj)!;
                    VoxelMaterialDefinition? mat = _oreMaterialField!.GetValue(oreObj) as VoxelMaterialDefinition;
                    if (mat == null || radius <= 0f) continue;

                    list.Add(new OreDepositSpec(shapeCenter + pos, radius, mat));
                }
                deposits = list.Count == 0 ? Array.Empty<OreDepositSpec>() : list.ToArray();
            }
            return true;
        }
        finally
        {
            _builderDisposeMethod?.Invoke(builder, null);
        }
    }

    private static void EnqueueSectorPrep(SectorPrepRequest req)
    {
        bool startWorker = false;
        lock (_prepLock)
        {
            var dedupKey = (req.SessionGen, req.PlanetHash, req.PackedSectorId);
            if (_inFlightOrQueued.Contains(dedupKey))
            {
                Interlocked.Increment(ref _dedupSkipped);
                return;
            }
            if (_pendingPrepQueue.Count >= MaxPrepQueueSize)
                return;

            _inFlightOrQueued.Add(dedupKey);
            _pendingPrepQueue.Enqueue(req);
            if (Interlocked.CompareExchange(ref _prepWorkerRunning, 1, 0) == 0)
            {
                startWorker = true;
            }
        }

        if (startWorker)
        {
            _ = Task.Run(ProcessPrepQueueBackground);
        }
    }

    private static void ProcessPrepQueueBackground()
    {
        try
        {
            while (true)
            {
                SectorPrepRequest? req;
                lock (_prepLock)
                {
                    if (_pendingPrepQueue.Count == 0)
                    {
                        Interlocked.Exchange(ref _prepWorkerRunning, 0);
                        return;
                    }
                    req = _pendingPrepQueue.Dequeue();
                }

                long bgStart = Stopwatch.GetTimestamp();
                bool ok = false;
                OreDepositSpec[] specs = Array.Empty<OreDepositSpec>();
                try
                {
                    if (req.SessionGen == CoopStabilityPatches.CurrentSessionGeneration)
                    {
                        ok = TryGenerateSectorOres(
                            req.PlanetSeed,
                            req.SectorStorage,
                            req.SectorId,
                            req.ProjRange,
                            req.ShapeCenter,
                            out specs);
                        if (ok)
                        {
                            PutCachedSector(req.PlanetSeed, req.PackedSectorId, specs);
                        }
                    }
                }
                catch
                {
                    ok = false;
                }
                finally
                {
                    lock (_prepLock)
                    {
                        _inFlightOrQueued.Remove((req.SessionGen, req.PlanetHash, req.PackedSectorId));
                    }
                    CoopPerfDiagnostics.RecordDurationTicks(PerfMetricKind.OreSyncBgGenMs, bgStart);
                }

                if (req.SessionGen == CoopStabilityPatches.CurrentSessionGeneration)
                {
                    _completedPrepQueue.Enqueue(new PreparedSectorResult
                    {
                        SessionGen = req.SessionGen,
                        PlanetHash = req.PlanetHash,
                        PlanetSeed = req.PlanetSeed,
                        PackedSectorId = req.PackedSectorId,
                        ApproxCenterLocal = req.ApproxCenterLocal,
                        Deposits = specs,
                        Failed = !ok
                    });
                }
            }
        }
        catch
        {
            Interlocked.Exchange(ref _prepWorkerRunning, 0);
        }
    }

    internal static void SyncClientPlanetsAroundPlayer(
        Session clientSession,
        Entity? localChar,
        double detectorRangeMeters,
        Action<string> log)
    {
        if (clientSession == null || clientSession.IsUnloading || localChar == null)
            return;
        if (!EnsureReflectionInit(log))
            return;

        if (!Singleton<DefinitionManager>.Instance.TryGetConfiguration<OreSpawnConfiguration>(out OreSpawnConfiguration? oreConfig) ||
            !Singleton<DefinitionManager>.Instance.TryGetConfiguration<PlanetEnvironmentConfiguration>(out PlanetEnvironmentConfiguration? envConfig))
        {
            return;
        }

        long commitStartTicks = Stopwatch.GetTimestamp();
        Vector3D playerWorldPos = localChar.Data.GetWorldTransform().Position;
        long gen = CoopStabilityPatches.CurrentSessionGeneration;
        double enterRadius = Math.Max(detectorRangeMeters + 250.0, MinSyncEnterRadiusMeters);
        double exitRadius = enterRadius + HysteresisMarginMeters;
        int committedTotal = 0;

        foreach (Entity planetEntity in clientSession.GetEntitiesOfType<VoxelPlanetComponent>())
        {
            if (CoopPerfDiagnostics.TicksToMs(Stopwatch.GetTimestamp() - commitStartTicks) >= CommitBudgetMs)
                break;

            if (planetEntity == null || planetEntity.Scene == null)
                continue;

            VoxelPlanetComponent? planet = planetEntity.TryGet<VoxelPlanetComponent>();
            if (planet == null || IsSharingInProcess(planet))
                continue;

            object? storageProvider = TryGetPlanetStorageProvider(planet);
            object? shapeProvider = TryGetShapeProvider(storageProvider);
            PlanetCompositeDetailComponent? detailComp = planetEntity.TryGet<PlanetCompositeDetailComponent>();
            PlanetBiomeMapComponent? biomeComp = planetEntity.TryGet<PlanetBiomeMapComponent>();
            if (storageProvider == null || shapeProvider == null || detailComp == null || biomeComp?.Definition == null ||
                _shapeOuterRadiusProp == null || _shapeRadiusProp == null || _shapeCenterProp == null || _shapeSampleMethod == null)
                continue;

            WorldTransform planetWorldTransform = planetEntity.Data.GetWorldTransform();
            Vector3D planetLocalPos = WorldTransform.GetRelativeTransform(new WorldTransform(playerWorldPos), planetWorldTransform).Position;

            float outerRadius = (float)_shapeOuterRadiusProp.GetValue(shapeProvider)!;
            float outerLimit = outerRadius + (float)enterRadius + 500f;
            if (planetLocalPos.LengthSquared() > (double)outerLimit * outerLimit)
                continue;

            committedTotal += SyncSinglePlanetBudgeted(
                gen,
                planet,
                planetEntity,
                storageProvider,
                shapeProvider,
                detailComp,
                biomeComp.Definition,
                oreConfig,
                envConfig,
                planetWorldTransform,
                planetLocalPos,
                enterRadius,
                exitRadius,
                commitStartTicks,
                MaxCommitSectorsPerTick - committedTotal,
                log);
        }

        CoopPerfDiagnostics.RecordDurationTicks(PerfMetricKind.OreSyncCommitMs, commitStartTicks, "OreSyncCommit");
    }

    private static int SyncSinglePlanetBudgeted(
        long sessionGen,
        VoxelPlanetComponent planet,
        Entity planetEntity,
        object planetStorageProvider,
        object shapeProvider,
        PlanetCompositeDetailComponent detailComp,
        PlanetBiomeMapDefinition biomeMapDef,
        OreSpawnConfiguration oreConfig,
        PlanetEnvironmentConfiguration envConfig,
        WorldTransform planetWorldTransform,
        Vector3D playerPlanetLocalPos,
        double enterRadius,
        double exitRadius,
        long totalBudgetStartTicks,
        int remainingSectorSlots,
        Action<string> log)
    {
        int planetHash = planetEntity.GetHashCode();
        var key = (sessionGen, planetHash);
        PlanetSyncState state;
        lock (_stateLock)
        {
            if (!_planetStates.TryGetValue(key, out state!))
            {
                state = new PlanetSyncState { SessionGen = sessionGen, PlanetSeed = planet.Seed };
                _planetStates[key] = state;
            }
        }

        int committedCount = 0;
        lock (state.SyncRoot)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            if (state.BackoffUntilTicks > nowTicks)
                return 0;

            object? provider = GetCompositionProvider(detailComp);
            if (provider == null)
                return 0;

            try
            {
                if (state.SectorStorage == null)
                {
                    if (_envSpawnerImplType == null || _sectorStorageCtor == null || _storageOreConfigProp == null ||
                        _shapeRadiusProp == null || _storageSurfaceField == null || _helpersGetSectorSizeMethod == null)
                    {
                        return 0;
                    }
                    ImmutableArray<SurfaceBiomeEnvironmentDefinition> surfEnvs = ImmutableArray<SurfaceBiomeEnvironmentDefinition>.Empty;
                    ImmutableArray<UndergroundBiomeEnvironmentDefinition> underEnvs = ImmutableArray<UndergroundBiomeEnvironmentDefinition>.Empty;

                    object spawner = Activator.CreateInstance(_envSpawnerImplType!, new object[] { surfEnvs, underEnvs })!;
                    Func<bool> isSyncLoading = static () => false;
                    object sectorStorage = _sectorStorageCtor!.Invoke(new object?[]
                    {
                        planet.Seed,
                        planetWorldTransform,
                        spawner,
                        planetStorageProvider,
                        biomeMapDef,
                        false, // buildSectorsAsync = false inside background worker only
                        false, // usePlanetEnvironmentEntities = false (we only need ore deposits, skip flora items)
                        isSyncLoading,
                        _nullDepsCallbackDelegate,
                        planet.Generator?.Version
                    });
                    _storageOreConfigProp!.SetValue(sectorStorage, oreConfig);

                    float shapeRadius = (float)_shapeRadiusProp!.GetValue(shapeProvider)!;
                    state.SectorStorage = sectorStorage;
                    state.SurfaceLayer = _storageSurfaceField!.GetValue(sectorStorage);
                    state.FaceSize = envConfig.FaceSize;
                    state.SectorSize = (float)_helpersGetSectorSizeMethod!.Invoke(null, new object[] { shapeRadius, envConfig.FaceSize })!;
                    state.SizeRatio = Math.Max(1, (int)(state.FaceSize / state.SectorSize));
                }

                if (state.SurfaceLayer == null)
                    return 0;

                bool modified = false;

                // 1. Drain completed background preparations for this planet within the shared commit budget
                var deferred = new List<PreparedSectorResult>();
                while (_completedPrepQueue.TryDequeue(out PreparedSectorResult? prep))
                {
                    if (prep.SessionGen != sessionGen)
                        continue;

                    if (prep.PlanetHash != planetHash)
                    {
                        deferred.Add(prep);
                        continue;
                    }

                    if (prep.Failed)
                    {
                        state.ConsecutiveFailures++;
                        if (state.ConsecutiveFailures >= MaxConsecutivePlanetFailures)
                        {
                            state.BackoffUntilTicks = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 30;
                            log($"[OreSync] Backing off planet {planet.Seed} for 30s after {state.ConsecutiveFailures} failures.");
                        }
                        continue;
                    }

                    state.ConsecutiveFailures = 0;
                    if (!state.LoadedSectors.ContainsKey(prep.PackedSectorId) &&
                        remainingSectorSlots > 0 &&
                        CoopPerfDiagnostics.TicksToMs(Stopwatch.GetTimestamp() - totalBudgetStartTicks) < CommitBudgetMs)
                    {
                        if (CommitPreparedSector(state, prep.PackedSectorId, prep.ApproxCenterLocal, prep.Deposits, provider))
                        {
                            modified = true;
                        }
                        committedCount++;
                        remainingSectorSlots--;
                    }
                }
                foreach (PreparedSectorResult d in deferred) _completedPrepQueue.Enqueue(d);

                // 2. Sample player surface sector & enqueue missing sectors (skip neighbor scan if cell/range unchanged)
                Vector3 localF = (Vector3)playerPlanetLocalPos;
                object?[] sampleArgs = new object?[] { localF, 0, default(SampledPlanetPosition) };
                _shapeSampleMethod!.Invoke(shapeProvider, sampleArgs);
                if (sampleArgs[2] is SampledPlanetPosition spp)
                {
                    RelativeTransform surfTransform = new RelativeTransform(spp.SurfacePosition, Quaternion.Identity);
                    object?[] clipArgs = new object?[] { surfTransform, default(Vector2D) };
                    object? centerClipmap = _layerComputeTargetClipmapMethod!.Invoke(state.SurfaceLayer, clipArgs);
                    if (centerClipmap != null && clipArgs[1] is Vector2D texCoords)
                    {
                        object centerSectorId = _clipmapGetCellIdMethod!.Invoke(centerClipmap, new object[] { texCoords })!;
                        byte centerFace = _sectorIdFaceGetter!(centerSectorId);
                        Vector2I centerOffset = _sectorIdOffsetGetter!(centerSectorId);

                        bool cellChanged = centerFace != state.LastCenterFace || centerOffset != state.LastCenterOffset || Math.Abs(enterRadius - state.LastEnterRadius) > 50.0;
                        if (cellChanged)
                        {
                            state.LastCenterFace = centerFace;
                            state.LastCenterOffset = centerOffset;
                            state.LastEnterRadius = enterRadius;

                            var targetLayers = new List<int>(4) { 0 };
                            if (_storageHeightRangesProp?.GetValue(state.SectorStorage) is IEnumerable heightRanges)
                            {
                                float playerRadial = localF.Length();
                                int layerIdx = 0;
                                FieldInfo? minField = null;
                                FieldInfo? maxField = null;
                                foreach (object? rangeObj in heightRanges)
                                {
                                    if (layerIdx > 0 && rangeObj != null)
                                    {
                                        minField ??= rangeObj.GetType().GetField("Min", BindingFlags.Public | BindingFlags.Instance);
                                        maxField ??= rangeObj.GetType().GetField("Max", BindingFlags.Public | BindingFlags.Instance);
                                        if (minField?.GetValue(rangeObj) is float minR && maxField?.GetValue(rangeObj) is float maxR &&
                                            playerRadial + enterRadius >= minR && playerRadial - enterRadius <= maxR)
                                        {
                                            targetLayers.Add(layerIdx);
                                        }
                                    }
                                    layerIdx++;
                                }
                            }

                            Vector3 shapeCenter = (Vector3)_shapeCenterProp!.GetValue(shapeProvider)!;
                            double maxEnterDistSq = (enterRadius + state.SectorSize) * (enterRadius + state.SectorSize);

                            // Prioritize center cell first, then surrounding cells sorted by distance
                            var candidates = new List<SectorPrepRequest>(16);
                            foreach (int layerIdx in targetLayers)
                            {
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    for (int dy = -1; dy <= 1; dy++)
                                    {
                                        object relOffsetId = _sectorIdCtor!.Invoke(new object[] { new Vector2I(dx, dy), centerFace, layerIdx });
                                        object neighborId = _helpersGetNeighborSectorMethod!.Invoke(null, new object[] { relOffsetId, centerOffset, state.SizeRatio })!;
                                        long packedId = (long)_helpersConvertCellIdMethod!.Invoke(null, new object[] { neighborId })!;
                                        if (state.LoadedSectors.ContainsKey(packedId))
                                            continue;

                                        BoundingBox2 projRange = (BoundingBox2)_helpersGetSectorProjRangeMethod!.Invoke(null, new object[] { neighborId, state.SectorSize, state.FaceSize })!;
                                        byte nFace = _sectorIdFaceGetter!(neighborId);
                                        Vector2 sphereDir = new Vector2((projRange.Min.X + projRange.Max.X) * 0.5f, (projRange.Min.Y + projRange.Max.Y) * 0.5f);
                                        Vector3 approxCenterLocal = CubemapCoordinates.GetSpherePositionFromProjection<Vector3, Vector2, float>((CubemapFace)nFace, sphereDir, spp.SurfaceDistance);
                                        double dSq = Vector3D.DistanceSquared((Vector3D)approxCenterLocal, playerPlanetLocalPos);
                                        if (dSq > maxEnterDistSq)
                                            continue;

                                        candidates.Add(new SectorPrepRequest
                                        {
                                            SessionGen = sessionGen,
                                            PlanetHash = planetHash,
                                            PlanetSeed = planet.Seed,
                                            PackedSectorId = packedId,
                                            SectorStorage = state.SectorStorage!,
                                            SectorId = neighborId,
                                            ProjRange = projRange,
                                            ShapeCenter = shapeCenter,
                                            ApproxCenterLocal = approxCenterLocal,
                                            DistSq = dSq
                                        });
                                    }
                                }
                            }

                            candidates.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
                            foreach (SectorPrepRequest cand in candidates)
                            {
                                if (TryGetCachedSector(cand.PlanetSeed, cand.PackedSectorId, out OreDepositSpec[] cachedSpecs))
                                {
                                    if (remainingSectorSlots > 0 &&
                                        CoopPerfDiagnostics.TicksToMs(Stopwatch.GetTimestamp() - totalBudgetStartTicks) < CommitBudgetMs)
                                    {
                                        if (CommitPreparedSector(state, cand.PackedSectorId, cand.ApproxCenterLocal, cachedSpecs, provider))
                                            modified = true;
                                        committedCount++;
                                        remainingSectorSlots--;
                                    }
                                }
                                else
                                {
                                    EnqueueSectorPrep(cand);
                                }
                            }
                        }
                    }
                }

                // 3. Budgeted unload of out-of-range sectors with hysteresis
                if (state.LoadedSectors.Count > 0 &&
                    CoopPerfDiagnostics.TicksToMs(Stopwatch.GetTimestamp() - totalBudgetStartTicks) < CommitBudgetMs)
                {
                    long unloadStart = Stopwatch.GetTimestamp();
                    double maxDistSq = (exitRadius + state.SectorSize) * (exitRadius + state.SectorSize);
                    int unloaded = 0;
                    var toUnload = new List<long>(MaxUnloadSectorsPerTick);
                    foreach (var kv in state.LoadedSectors)
                    {
                        if (Vector3D.DistanceSquared((Vector3D)kv.Value.ApproximateWorldCenter, playerPlanetLocalPos) > maxDistSq)
                        {
                            toUnload.Add(kv.Key);
                            if (toUnload.Count >= MaxUnloadSectorsPerTick)
                                break;
                        }
                    }

                    foreach (long sectorKey in toUnload)
                    {
                        if (state.LoadedSectors.TryGetValue(sectorKey, out SectorDepositEntry? oldEntry))
                        {
                            foreach (object cddBox in oldEntry.CompositeDepositBoxes)
                            {
                                _cddIntentField!.SetValue(cddBox, _intentRemoveBoxed!);
                                _compRemoveDepositMethod!.Invoke(provider, new object[] { cddBox });
                                modified = true;
                            }
                            state.LoadedSectors.Remove(sectorKey);
                            unloaded++;
                        }
                    }
                    if (unloaded > 0)
                    {
                        CoopPerfDiagnostics.RecordDurationTicks(PerfMetricKind.OreSyncUnloadMs, unloadStart);
                    }
                }

                if (modified)
                {
                    planetEntity.Data.GetWritePtr<WaitingCompositeData>().ActionsInQueue++;
                    detailComp.ForceSignalCheckPoint();
                }
            }
            catch (Exception ex)
            {
                state.ConsecutiveFailures++;
                if (state.ConsecutiveFailures >= MaxConsecutivePlanetFailures)
                {
                    state.BackoffUntilTicks = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 30;
                    log($"[OreSync] Planet {planet.Seed} hit {state.ConsecutiveFailures} consecutive errors; backing off 30s: {ex.Message}");
                }
                throw;
            }
        }
        return committedCount;
    }

    private static bool CommitPreparedSector(
        PlanetSyncState state,
        long packedId,
        Vector3 approxCenterLocal,
        OreDepositSpec[] specs,
        object compositionProvider)
    {
        var entry = new SectorDepositEntry { ApproximateWorldCenter = approxCenterLocal };
        bool addedAny = false;
        for (int i = 0; i < specs.Length; i++)
        {
            OreDepositSpec spec = specs[i];
            if (TryCreateCompositeDepositData(spec.DepositCenter, spec.Radius, spec.Material, out _, out object? cddBox) && cddBox != null)
            {
                _compAddDepositMethod!.Invoke(compositionProvider, new[] { cddBox });
                entry.CompositeDepositBoxes.Add(cddBox);
                addedAny = true;
            }
        }
        state.LoadedSectors[packedId] = entry;
        return addedAny;
    }

    internal static ClientOreDiagnosticsSnapshot CaptureAndMaybeLogDiagnostics(
        Session clientSession,
        Entity? localChar,
        Entity? activeDrill,
        CoopConfig config,
        Action<string> log)
    {
        if (!config.EnableOreDiagnostics)
            return default;

        int hudCount = 0;
        bool hasTag = false;
        bool detEnabled = false;
        float detRange = 0f;
        string drillName = string.Empty;

        if (activeDrill != null)
        {
            drillName = activeDrill.DebugName ?? activeDrill.ToString() ?? "Drill";
            hasTag = activeDrill.Data.Has<OreDetectionClientSessionComponent.DetectionEnabledTag>();
            OreDetectorComponent? det = activeDrill.TryGet<OreDetectorComponent>();
            if (det != null)
            {
                detEnabled = det.Enabled;
                detRange = det.Range;
            }
            OreDetectorLocalHUDComponent? hud = activeDrill.TryGet<OreDetectorLocalHUDComponent>();
            if (hud != null)
            {
                hudCount = hud.Markers.Count;
            }
        }

        int planetCount = 0;
        bool anyClientOnlyPlanet = false;
        int compDeposits = -1;
        foreach (Entity planetEntity in clientSession.GetEntitiesOfType<VoxelPlanetComponent>())
        {
            VoxelPlanetComponent? planet = planetEntity?.TryGet<VoxelPlanetComponent>();
            if (planet == null)
                continue;
            planetCount++;
            if (!IsSharingInProcess(planet))
            {
                anyClientOnlyPlanet = true;
                int cnt = GetCompositionDepositCount(planetEntity?.TryGet<PlanetCompositeDetailComponent>());
                if (cnt >= 0)
                {
                    compDeposits = compDeposits < 0 ? cnt : compDeposits + cnt;
                }
            }
        }

        int syncedSectors = 0;
        int syncedDeposits = 0;
        lock (_stateLock)
        {
            foreach (PlanetSyncState st in _planetStates.Values)
            {
                lock (st.SyncRoot)
                {
                    syncedSectors += st.LoadedSectors.Count;
                    foreach (SectorDepositEntry e in st.LoadedSectors.Values)
                        syncedDeposits += e.CompositeDepositBoxes.Count;
                }
            }
        }

        GPSMarkerRenderSessionComponent? gps = clientSession.TryGet<GPSMarkerRenderSessionComponent>();
        bool gpsEnabled = gps?.Enabled ?? false;
        int gpsTracked = 0;
        bool hasCam = false;
        bool hasCtrl = false;
        if (gps != null)
        {
            try
            {
                FieldInfo? detField = typeof(GPSMarkerRenderSessionComponent).GetField("_oreDetectors", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo? camField = typeof(GPSMarkerRenderSessionComponent).GetField("_cameraComponent", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo? ctrlField = typeof(GPSMarkerRenderSessionComponent).GetField("_playerControllerComponent", BindingFlags.NonPublic | BindingFlags.Instance);
                if (detField?.GetValue(gps) is ICollection col) gpsTracked = col.Count;
                hasCam = camField?.GetValue(gps) != null;
                hasCtrl = ctrlField?.GetValue(gps) != null;
            }
            catch
            {
            }
        }

        IPerPlayerDataClient? ppd = clientSession.TryGet<IPerPlayerDataClient>();
        var snap = new ClientOreDiagnosticsSnapshot(
            HasLocalCharacter: localChar != null,
            LocalCharId: localChar != null ? localChar.DEntity.ToString() : "none",
            EquippedDrillName: drillName,
            HasDetectionEnabledTag: hasTag,
            DetectorEnabled: detEnabled,
            DetectorRange: detRange,
            HudMarkersCount: hudCount,
            PlanetCount: planetCount,
            AnyClientOnlyPlanet: anyClientOnlyPlanet,
            SyncedSectors: syncedSectors,
            SyncedDeposits: syncedDeposits,
            CompositionDepositsCount: compDeposits,
            GpsTrackedDetectors: gpsTracked,
            GpsEnabled: gpsEnabled,
            PlayerDataReplicated: ppd?.IsReplicated ?? false,
            HasGpsCamera: hasCam,
            HasGpsController: hasCtrl);

        if (!_lastDiagSnapshot.HasValue || !_lastDiagSnapshot.Value.Equals(snap))
        {
            _lastDiagSnapshot = snap;
            log(snap.ToDiagnosticString());
        }

        return snap;
    }

    /// <summary>
    /// Compiles a fast typed getter for either a field or a property on a struct/class boxed as object.
    /// Returns null if the member is missing or its type does not match <typeparamref name="T"/>.
    /// </summary>
    private static Func<object, T>? BuildMemberGetter<T>(Type targetType, string memberName)
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        ParameterExpression objParam = Expression.Parameter(typeof(object), "instance");
        Expression typedInstance = targetType.IsValueType
            ? Expression.Unbox(objParam, targetType)
            : Expression.Convert(objParam, targetType);

        FieldInfo? field = targetType.GetField(memberName, anyInst);
        if (field != null)
        {
            if (field.FieldType != typeof(T))
                return null;
            return Expression.Lambda<Func<object, T>>(Expression.Field(typedInstance, field), objParam).Compile();
        }

        PropertyInfo? prop = targetType.GetProperty(memberName, anyInst);
        if (prop != null && prop.CanRead)
        {
            if (prop.PropertyType != typeof(T))
                return null;
            return Expression.Lambda<Func<object, T>>(Expression.Property(typedInstance, prop), objParam).Compile();
        }

        return null;
    }

    internal static bool VerifyReflectionReadinessForTest(Action<string>? log = null)
    {
        return EnsureReflectionInit(log);
    }

    internal static bool TryCreateAndReadSectorIdForTest(
        Vector2I offset,
        byte faceIndex,
        int layer,
        out byte outFace,
        out Vector2I outOffset,
        out int outLayer,
        out long packedNeighborId)
    {
        outFace = 0;
        outOffset = default;
        outLayer = 0;
        packedNeighborId = 0;

        if (!EnsureReflectionInit(null) || _sectorIdCtor == null || _sectorIdFaceGetter == null ||
            _sectorIdOffsetGetter == null || _sectorIdLayerGetter == null ||
            _helpersGetNeighborSectorMethod == null || _helpersConvertCellIdMethod == null)
        {
            return false;
        }

        object sectorId = _sectorIdCtor.Invoke(new object[] { offset, faceIndex, layer });
        outFace = _sectorIdFaceGetter(sectorId);
        outOffset = _sectorIdOffsetGetter(sectorId);
        outLayer = _sectorIdLayerGetter(sectorId);

        object relOffset = _sectorIdCtor.Invoke(new object[] { new Vector2I(1, 0), outFace, outLayer });
        object neighbor = _helpersGetNeighborSectorMethod.Invoke(null, new object[] { relOffset, outOffset, 4 })!;
        packedNeighborId = (long)_helpersConvertCellIdMethod.Invoke(null, new object[] { neighbor })!;
        return true;
    }

    internal static bool CheckReadinessWithMissingMemberForTest()
    {
        if (!EnsureReflectionInit(null))
            return false;

        var saved = _sectorIdFaceGetter;
        try
        {
            _sectorIdFaceGetter = null;
            _reflectionReady = _sectorIdFaceGetter != null && _sectorIdOffsetGetter != null && _sectorIdLayerGetter != null;
            return _reflectionReady;
        }
        finally
        {
            _sectorIdFaceGetter = saved;
            _reflectionReady = false;
            EnsureReflectionInit(null);
        }
    }
}

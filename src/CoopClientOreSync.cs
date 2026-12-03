using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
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
/// (!VoxelPlanetComponent.SharingInProcess) so Hand/Ship Ore Detectors and terrain voxels see the
/// exact server deposits without spawning server-only entities.
/// </summary>
internal static class CoopClientOreSync
{
    private sealed class PlanetSyncState
    {
        public readonly object SyncRoot = new();
        public long SessionGen;
        public object? SectorStorage;
        public object? SurfaceLayer;
        public float SectorSize;
        public float FaceSize;
        public int SizeRatio;
        public readonly Dictionary<long, SectorDepositEntry> LoadedSectors = new();
    }

    private sealed class SectorDepositEntry
    {
        public Vector3 ApproximateWorldCenter;
        public readonly List<object> CompositeDepositBoxes = new();
    }

    private const int MaxSectorsPerSyncPass = 4;
    private const double MinSyncEnterRadiusMeters = 800.0;
    private const double HysteresisMarginMeters = 500.0;

    private static readonly object _reflectionLock = new();
    private static readonly object _stateLock = new();
    private static readonly Dictionary<(long SessionGen, int PlanetHash), PlanetSyncState> _planetStates = new();
    private static readonly HashSet<Entity> _trackedClientDrills = new(ReferenceEqualityComparer.Instance);
    private static ClientOreDiagnosticsSnapshot? _lastDiagSnapshot;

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
    private static PropertyInfo? _sectorIdFaceProp;
    private static PropertyInfo? _sectorIdOffsetProp;
    private static PropertyInfo? _sectorIdLayerProp;

    private static Type? _sectorBuilderType;
    private static ConstructorInfo? _sectorBuilderCtor;
    private static PropertyInfo? _builderOresProp;
    private static MethodInfo? _builderDisposeMethod;
    private static FieldInfo? _orePositionField;
    private static FieldInfo? _oreRadiusField;
    private static FieldInfo? _oreMaterialField;
    private static Type? _sizeEstimatorDataType;

    private static Type? _envSpawnerImplType;
    private static MethodInfo? _getSurfaceEnvMethod;
    private static MethodInfo? _getUndergroundEnvMethod;
    private static MethodInfo? _requestPrefabMethod;

    internal static void ClearAll()
    {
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

                if ((_planetStorageProp == null && _planetProviderProp == null) ||
                    (_detailCompositionProp == null && _detailCompositionField == null) ||
                    providerType == null || _compositeDepositDataType == null || intentType == null ||
                    _sectorStorageType == null || layerType == null || clipmapType == null ||
                    _sectorHelpersType == null || _sectorIdType == null || _sectorBuilderType == null ||
                    genOreType == null || _sizeEstimatorDataType == null || iEnvSpawnerType == null)
                {
                    log?.Invoke(
                        $"[OreSync] Missing VRage.Voxels types: StorageProp={_planetStorageProp != null}, ProviderProp={_planetProviderProp != null}, Comp={(_detailCompositionProp != null || _detailCompositionField != null)}, " +
                        $"DetailProv={providerType != null}, CDD={_compositeDepositDataType != null}, Intent={intentType != null}, Storage={_sectorStorageType != null}, " +
                        $"Layer={layerType != null}, Clipmap={clipmapType != null}, Helpers={_sectorHelpersType != null}, SectorId={_sectorIdType != null}, " +
                        $"Builder={_sectorBuilderType != null}, GenOre={genOreType != null}, SizeEst={_sizeEstimatorDataType != null}, ISpawner={iEnvSpawnerType != null}");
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
                _sectorIdFaceProp = _sectorIdType.GetProperty("FaceIndex", anyInst);
                _sectorIdOffsetProp = _sectorIdType.GetProperty("SectorOffset", anyInst);
                _sectorIdLayerProp = _sectorIdType.GetProperty("Layer", anyInst);

                _sectorBuilderCtor = _sectorBuilderType.GetConstructors(anyInst)[0];
                _builderOresProp = _sectorBuilderType.GetProperty("Ores", anyInst);
                _builderDisposeMethod = _sectorBuilderType.GetMethod("Dispose", anyInst);
                _orePositionField = genOreType.GetField("Position", anyInst);
                _oreRadiusField = genOreType.GetField("Radius", anyInst);
                _oreMaterialField = genOreType.GetField("Material", anyInst);

                _envSpawnerImplType = BuildDynamicSpawnerType(voxelAsm, iEnvSpawnerType);

                _reflectionReady = _planetSharingInProcessProp != null && (_planetStorageProp != null || _planetProviderProp != null) &&
                    _compAddDepositMethod != null && _compRemoveDepositMethod != null &&
                    _sectorStorageCtor != null && _storageOreConfigProp != null && _storageSurfaceField != null &&
                    _layerComputeTargetClipmapMethod != null && _clipmapGetCellIdMethod != null &&
                    _helpersGetSectorSizeMethod != null && _helpersGetSectorProjRangeMethod != null &&
                    _helpersGetNeighborSectorMethod != null && _helpersConvertCellIdMethod != null &&
                    _sectorIdCtor != null && _sectorBuilderCtor != null && _builderOresProp != null &&
                    _orePositionField != null && _oreRadiusField != null && _oreMaterialField != null &&
                    _envSpawnerImplType != null;

                if (!_reflectionReady)
                {
                    log?.Invoke($"[OreSync] Incomplete VRage.Voxels reflection binding (add={_compAddDepositMethod != null}, rem={_compRemoveDepositMethod != null}, storCtor={_sectorStorageCtor != null}, oreCfg={_storageOreConfigProp != null}, surf={_storageSurfaceField != null}, sectorSize={_helpersGetSectorSizeMethod != null}, proj={_helpersGetSectorProjRangeMethod != null}, neighbor={_helpersGetNeighborSectorMethod != null}, conv={_helpersConvertCellIdMethod != null}, sidCtor={_sectorIdCtor != null}, bCtor={_sectorBuilderCtor != null}, ores={_builderOresProp != null}, orePos={_orePositionField != null}, clipmap={_clipmapGetCellIdMethod != null}, layer={_layerComputeTargetClipmapMethod != null}, spawner={_envSpawnerImplType != null}).");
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

        // Define System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute in the dynamic assembly
        // so CoreCLR allows implementing VRage.Voxels' internal IEnvironmentSpawner interface cleanly.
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
        Type attrType = attrBuilder.CreateType();

        string? voxelAsmName = voxelAsm.GetName().Name;
        if (!string.IsNullOrEmpty(voxelAsmName))
        {
            asmBuilder.SetCustomAttribute(new CustomAttributeBuilder(attrCtor, new object[] { voxelAsmName }));
        }

        // Also define attributeUsage optional, attribute is already recognized by runtime.
        _ = attrType;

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
            ParameterInfo[] parameters = ifaceMethod.GetParameters();
            Type[] paramTypes = new Type[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
                paramTypes[i] = parameters[i].ParameterType;

            MethodBuilder mb = tb.DefineMethod(
                ifaceMethod.Name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                ifaceMethod.ReturnType,
                paramTypes);

            ILGenerator il = mb.GetILGenerator();
            switch (ifaceMethod.Name)
            {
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
                case "RequestPrefab":
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ret);
                    break;
                case "CanSpawnInBounds":
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Ret);
                    break;
                default:
                    if (ifaceMethod.ReturnType == typeof(void))
                    {
                        il.Emit(OpCodes.Ret);
                    }
                    else if (ifaceMethod.ReturnType == typeof(bool))
                    {
                        il.Emit(OpCodes.Ldc_I4_0);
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

        Vector3D playerWorldPos = localChar.Data.GetWorldTransform().Position;
        long gen = CoopStabilityPatches.CurrentSessionGeneration;
        double enterRadius = Math.Max(detectorRangeMeters + 250.0, MinSyncEnterRadiusMeters);
        double exitRadius = enterRadius + HysteresisMarginMeters;

        foreach (Entity planetEntity in clientSession.GetEntitiesOfType<VoxelPlanetComponent>())
        {
            if (planetEntity == null || planetEntity.Scene == null)
                continue;

            VoxelPlanetComponent? planet = planetEntity.TryGet<VoxelPlanetComponent>();
            if (planet == null || IsSharingInProcess(planet))
                continue;

            object? storageProvider = TryGetPlanetStorageProvider(planet);
            object? shapeProvider = TryGetShapeProvider(storageProvider);
            PlanetCompositeDetailComponent? detailComp = planetEntity.TryGet<PlanetCompositeDetailComponent>();
            PlanetBiomeMapComponent? biomeComp = planetEntity.TryGet<PlanetBiomeMapComponent>();
            if (shapeProvider == null || detailComp == null || biomeComp?.Definition == null ||
                _shapeOuterRadiusProp == null || _shapeRadiusProp == null || _shapeCenterProp == null || _shapeSampleMethod == null)
                continue;

            WorldTransform planetWorldTransform = planetEntity.Data.GetWorldTransform();
            Vector3D planetLocalPos = WorldTransform.GetRelativeTransform(new WorldTransform(playerWorldPos), planetWorldTransform).Position;

            float outerRadius = (float)_shapeOuterRadiusProp.GetValue(shapeProvider)!;
            float outerLimit = outerRadius + (float)enterRadius + 500f;
            if (planetLocalPos.LengthSquared() > (double)outerLimit * outerLimit)
                continue;

            SyncSinglePlanet(
                gen,
                planet,
                planetEntity,
                storageProvider!,
                shapeProvider,
                detailComp,
                biomeComp.Definition,
                oreConfig,
                envConfig,
                planetWorldTransform,
                planetLocalPos,
                enterRadius,
                exitRadius,
                log);
        }
    }

    private static void SyncSinglePlanet(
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
        Action<string> log)
    {
        var key = (sessionGen, planetEntity.GetHashCode());
        PlanetSyncState state;
        lock (_stateLock)
        {
            if (!_planetStates.TryGetValue(key, out state!))
            {
                state = new PlanetSyncState { SessionGen = sessionGen };
                _planetStates[key] = state;
            }
        }

        lock (state.SyncRoot)
        {
            object? provider = GetCompositionProvider(detailComp);
            if (provider == null)
                return;

            if (state.SectorStorage == null)
            {
                PlanetEnvironmentDataComponent? envDataComp = planetEntity.TryGet<PlanetEnvironmentDataComponent>();
                ImmutableArray<SurfaceBiomeEnvironmentDefinition> surfEnvs =
                    envDataComp?.EnvironmentData?.SurfaceEnvironments ?? ImmutableArray<SurfaceBiomeEnvironmentDefinition>.Empty;
                ImmutableArray<UndergroundBiomeEnvironmentDefinition> underEnvs =
                    envDataComp?.EnvironmentData?.UndergroundEnvironments ?? ImmutableArray<UndergroundBiomeEnvironmentDefinition>.Empty;

                object spawner = Activator.CreateInstance(_envSpawnerImplType!, new object[] { surfEnvs, underEnvs })!;
                bool useEnvItems = !surfEnvs.IsEmpty || !underEnvs.IsEmpty;
                Func<bool> isSyncLoading = static () => true;
                object sectorStorage = _sectorStorageCtor!.Invoke(new object?[]
                {
                    planet.Seed,
                    planetWorldTransform,
                    spawner,
                    planetStorageProvider,
                    biomeMapDef,
                    false, // buildSectorsAsync = false
                    useEnvItems,
                    isSyncLoading,
                    null, // getDependenciesData only needed if InitializeSector is called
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
                return;

            Vector3 localF = (Vector3)playerPlanetLocalPos;
            object?[] sampleArgs = new object?[] { localF, 0, default(SampledPlanetPosition) };
            _shapeSampleMethod!.Invoke(shapeProvider, sampleArgs);
            if (sampleArgs[2] is not SampledPlanetPosition spp)
                return;
            RelativeTransform surfTransform = new RelativeTransform(spp.SurfacePosition, Quaternion.Identity);
            object?[] clipArgs = new object?[] { surfTransform, default(Vector2D) };
            object? centerClipmap = _layerComputeTargetClipmapMethod!.Invoke(state.SurfaceLayer, clipArgs);
            if (centerClipmap == null || clipArgs[1] is not Vector2D texCoords)
                return;

            object centerSectorId = _clipmapGetCellIdMethod!.Invoke(centerClipmap, new object[] { texCoords })!;
            byte centerFace = (byte)_sectorIdFaceProp!.GetValue(centerSectorId)!;
            Vector2I centerOffset = (Vector2I)_sectorIdOffsetProp!.GetValue(centerSectorId)!;

            // Collect height ranges to know which underground layers lie near player radius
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

            bool modified = false;
            Vector3 shapeCenter = (Vector3)_shapeCenterProp!.GetValue(shapeProvider)!;
            int generatedThisTick = 0;

            foreach (int layerIdx in targetLayers)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        if (generatedThisTick >= MaxSectorsPerSyncPass)
                            break;

                        object relOffsetId = _sectorIdCtor!.Invoke(new object[] { new Vector2I(dx, dy), centerFace, layerIdx });
                        object neighborId = _helpersGetNeighborSectorMethod!.Invoke(null, new object[] { relOffsetId, centerOffset, state.SizeRatio })!;
                        long packedId = (long)_helpersConvertCellIdMethod!.Invoke(null, new object[] { neighborId })!;
                        if (state.LoadedSectors.ContainsKey(packedId))
                            continue;

                        BoundingBox2 projRange = (BoundingBox2)_helpersGetSectorProjRangeMethod!.Invoke(null, new object[] { neighborId, state.SectorSize, state.FaceSize })!;
                        byte nFace = (byte)_sectorIdFaceProp!.GetValue(neighborId)!;
                        Vector2 sphereDir = new Vector2((projRange.Min.X + projRange.Max.X) * 0.5f, (projRange.Min.Y + projRange.Max.Y) * 0.5f);
                        Vector3 approxCenterLocal = CubemapCoordinates.GetSpherePositionFromProjection<Vector3, Vector2, float>((CubemapFace)nFace, sphereDir, spp.SurfaceDistance);
                        Vector3D approxWorld = WorldTransform.Transform((Vector3D)approxCenterLocal, in planetWorldTransform);
                        if (Vector3D.DistanceSquared(in approxWorld, WorldTransform.Transform(playerPlanetLocalPos, in planetWorldTransform)) > (enterRadius + state.SectorSize) * (enterRadius + state.SectorSize))
                            continue;

                        var entry = new SectorDepositEntry { ApproximateWorldCenter = approxCenterLocal };
                        GenerateSectorOresIntoComposition(planet, state.SectorStorage!, neighborId, projRange, shapeCenter, provider, entry);
                        state.LoadedSectors[packedId] = entry;
                        generatedThisTick++;
                        if (entry.CompositeDepositBoxes.Count > 0)
                            modified = true;
                    }
                }
            }

            // Dematerialize out-of-range sectors with hysteresis
            if (state.LoadedSectors.Count > 0)
            {
                double maxDistSq = (exitRadius + state.SectorSize) * (exitRadius + state.SectorSize);
                var toUnload = new List<long>();
                foreach (var kv in state.LoadedSectors)
                {
                    if (Vector3D.DistanceSquared((Vector3D)kv.Value.ApproximateWorldCenter, playerPlanetLocalPos) > maxDistSq)
                    {
                        toUnload.Add(kv.Key);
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
                    }
                }
            }

            if (modified)
            {
                planetEntity.Data.GetWritePtr<WaitingCompositeData>().ActionsInQueue++;
                detailComp.ForceSignalCheckPoint();
            }
        }
    }

    private static void GenerateSectorOresIntoComposition(
        VoxelPlanetComponent planet,
        object sectorStorage,
        object sectorId,
        BoundingBox2 projRange,
        Vector3 shapeCenter,
        object compositionProvider,
        SectorDepositEntry entry)
    {
        object sizeEstimator = Activator.CreateInstance(_sizeEstimatorDataType!, nonPublic: true)!;
        Action<Vector2I> onCleanUp = static _ => { };
        object builder = _sectorBuilderCtor!.Invoke(new object?[]
        {
            sectorId,
            projRange,
            (long)planet.Seed,
            sectorStorage,
            sizeEstimator,
            onCleanUp,
            null
        });

        try
        {
            if (_builderOresProp!.GetValue(builder) is IEnumerable ores)
            {
                foreach (object? oreObj in ores)
                {
                    if (oreObj == null) continue;
                    Vector3 pos = (Vector3)_orePositionField!.GetValue(oreObj)!;
                    float radius = (float)_oreRadiusField!.GetValue(oreObj)!;
                    VoxelMaterialDefinition? mat = _oreMaterialField!.GetValue(oreObj) as VoxelMaterialDefinition;
                    if (mat == null || radius <= 0f) continue;

                    Vector3 depositCenter = shapeCenter + pos;
                    if (TryCreateCompositeDepositData(depositCenter, radius, mat, out _, out object? cddBox) && cddBox != null)
                    {
                        _compAddDepositMethod!.Invoke(compositionProvider, new[] { cddBox });
                        entry.CompositeDepositBoxes.Add(cddBox);
                    }
                }
            }
        }
        finally
        {
            _builderDisposeMethod?.Invoke(builder, null);
        }
    }

    internal static ClientOreDiagnosticsSnapshot CaptureAndMaybeLogDiagnostics(
        Session clientSession,
        Entity? localChar,
        Entity? activeDrill,
        CoopConfig config,
        Action<string> log)
    {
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

        if (config.EnableOreDiagnostics && (!_lastDiagSnapshot.HasValue || !_lastDiagSnapshot.Value.Equals(snap)))
        {
            _lastDiagSnapshot = snap;
            log(snap.ToDiagnosticString());
        }

        return snap;
    }
}

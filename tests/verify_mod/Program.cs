using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Keen.Game2.Client.GameSystems.Colonization;
using Keen.Game2.Client.RuntimeSystems;
using Keen.Game2.Client.RuntimeSystems.Analytics.SessionComponents;
using Keen.Game2.Client.RuntimeSystems.Analytics.SessionComponents.Events;
using Keen.Game2.Client.UI.MapScreen;
using Keen.Game2.Game.Networking;
using Keen.Game2.Simulation.GameSystems.BlockPlacement.Projections;
using Keen.Game2.Simulation.GameSystems.Discoveries;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.VRage.Core;
using Keen.VRage.Core.Services.Data;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.Core.Services.Networking;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Internal;
using Keen.VRage.Library.Collections;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Reflection;
using Keen.VRage.Library.Serialization;
using Keen.VRage.Library.Serialization.Binary;
using Keen.VRage.Library.Serialization.Binary.TypeModel;
using Keen.VRage.Library.Serialization.Json;
using Keen.VRage.Library.UI;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.Replications;
using Keen.VRage.Physics.Components;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Definitions;
using Keen.VRage.Voxels.Storage.Planet;
using Keen.VRage.Voxels.Storage.Planet.Composite;
using SE2CoopMod;
using Steamworks;

static class Program
{
    private static string ResolveGameDir()
    {
        string? envDir = Environment.GetEnvironmentVariable("SE2_GAME_DIR");
        if (!string.IsNullOrWhiteSpace(envDir) && Directory.Exists(envDir))
            return envDir;

        string defaultDir = @"F:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2";
        if (Directory.Exists(defaultDir))
            return defaultDir;

        throw new DirectoryNotFoundException("SpaceEngineers2 Game2 directory not found. Set SE2_GAME_DIR.");
    }

    static void SetupResolve(string gameDir)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            string full = Path.Combine(gameDir, name);
            return File.Exists(full) ? Assembly.LoadFrom(full) : null;
        };
    }

    static int Main(string[] args)
    {
        string gameDir = args.Length > 0 && Directory.Exists(args[0]) ? args[0] : ResolveGameDir();
        SetupResolve(gameDir);
        return RunTests(gameDir);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunTests(string gameDir)
    {
        var logs = new List<string>();
        void LogMsg(string m) { logs.Add(m); Console.WriteLine(m); }

        var cfg = new CoopConfig { EnableCrashShield = true, FixExitCrashes = true };
        // Simulate exact SE2 startup sequence: Initialize BEFORE MetadataManager!
        CoopStabilityPatches.Initialize(cfg, LogMsg);

        var lib = typeof(SerializationHelper).Assembly;
        var core = typeof(WorldTransform).Assembly;
        var coreGame = typeof(Keen.VRage.Core.Game.Components.SessionComponent).Assembly;
        var dcs = typeof(Entity).Assembly;
        var phys = typeof(RigidBodyComponent).Assembly;
        var mp = typeof(ObservableObjectReplicationClientSessionComponent).Assembly;
        var cli = typeof(GameOptions).Assembly;
        var sim = typeof(PlayerCharacterData).Assembly;
        var game = typeof(GameServerNetworkingComponent).Assembly;
        var steam = Assembly.LoadFrom(Path.Combine(gameDir, "VRage.Steam.dll"));
        var voxels = Assembly.LoadFrom(Path.Combine(gameDir, "VRage.Voxels.dll"));
        var mm = Singleton<MetadataManager>.Instance;
        mm.PushContext(new[] { lib, core, coreGame, dcs, phys, mp, cli, sim, game, steam, voxels });

        var ts = lib.GetTypes().First(t => t.Name == "TypeSerializer");
        var canSer = ts.GetMethod("CanTypeNameBeSerialized", BindingFlags.Public | BindingFlags.Static)!;
        var iobs = typeof(ObservableObjectReplicationClientSessionComponent).GetInterfaces()
            .First(i => i.IsGenericType && i.GetGenericArguments().Length == 1 && i.GetGenericArguments()[0].Name == "IObservedCollection")
            .GetGenericArguments()[0];
        var dodType = mp.GetTypes().First(t => t.Name == "DestroyOperationData`1").MakeGenericType(typeof(ObservableObject));
        var rodType = mp.GetTypes().First(t => t.Name == "ReplicateOperationData`2")
            .MakeGenericType(iobs, mp.GetTypes().First(t => t.Name == "ObservableObjectReplicationData"));

        bool bInt = (bool)canSer.Invoke(null, new object[] { typeof(int) })!;
        bool bStr = (bool)canSer.Invoke(null, new object[] { typeof(string) })!;
        bool bEnt = (bool)canSer.Invoke(null, new object[] { typeof(Entity) })!;
        bool bObj = (bool)canSer.Invoke(null, new object[] { typeof(object) })!;
        bool bGameOpt = (bool)canSer.Invoke(null, new object[] { typeof(GameOptions) })!;
        Console.WriteLine($"BEFORE: int={bInt}, string={bStr}, Entity={bEnt}, object={bObj}, GameOptions={bGameOpt}");

        CoopStabilityPatches.OnMetadataReady();
        CoopStabilityPatches.EnsureFloraPhysicsDataTypesReserved();
        Console.WriteLine($"PatchesApplied={CoopStabilityPatches.RuntimePatchesApplied}");
        if (logs.Any(l => l.Contains("[DETOUR-FAIL]") || l.Contains("[PATCH-ERR]") ||
                         (l.Contains("[DETOUR-SKIP]") && !l.Contains("SteamPeerToPeerSession.") && !l.Contains("ClientObservedCollection.UpdateFromRemote") && !l.Contains("ToolToolbarHandlerComponent.StopHandling"))))
            return 1;
        if (logs.Any(l => l.Contains("[DETOUR-SKIP] ClientObservedCollection.UpdateFromRemote")) &&
            !logs.Any(l => l.Contains("[DETOUR-OK] ClientObservedCollection.UpdateFromRemote")))
            return 1;
        if (logs.Any(l => l.Contains("[DETOUR-SKIP] ToolToolbarHandlerComponent.StopHandling")) &&
            !logs.Any(l => l.Contains("[DETOUR-OK] ToolToolbarHandlerComponent.StopHandling")))
            return 1;

        bool aInt = (bool)canSer.Invoke(null, new object[] { typeof(int) })!;
        bool aStr = (bool)canSer.Invoke(null, new object[] { typeof(string) })!;
        bool aEnt = (bool)canSer.Invoke(null, new object[] { typeof(Entity) })!;
        bool aObj = (bool)canSer.Invoke(null, new object[] { typeof(object) })!;
        bool aGameOpt = (bool)canSer.Invoke(null, new object[] { typeof(GameOptions) })!;
        bool aDod = (bool)canSer.Invoke(null, new object[] { dodType })!;
        bool aRod = (bool)canSer.Invoke(null, new object[] { rodType })!;
        Console.WriteLine($"AFTER:  int={aInt}, string={aStr}, Entity={aEnt}, object={aObj}, GameOptions={aGameOpt}, DOD<Obs>={aDod}, ROD<IObs>={aRod}");
        if (aInt != bInt || aStr != bStr || aEnt != bEnt || aObj != bObj || aGameOpt != bGameOpt || !aDod || !aRod)
        {
            Console.WriteLine("FAIL: CanTypeNameBeSerialized mismatch!");
            return 2;
        }

        // Check GameOptions serializer untouched
        SerializationHelper.TryGetSerializer(typeof(GameOptions), false, false, out var goSer);
        Console.WriteLine($"GameOptions serializer: {goSer?.GetType().FullName}");
        if (goSer == null || !goSer.GetType().FullName!.Contains("GameOptions")) return 3;

        // Stress test 50,000 calls + PrepareMethod AFTER patching
        var cliTType = mp.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Client.OutOfProcessClientPeerTransport")!;
        var prdMethod = cliTType.GetMethod("ProcessReplicationDestruction", BindingFlags.Public | BindingFlags.Instance)!.MakeGenericMethod(typeof(Entity));
        RuntimeHelpers.PrepareMethod(prdMethod.MethodHandle);
        RuntimeHelpers.PrepareMethod(canSer.MethodHandle);
        var delCanSer = canSer.CreateDelegate<Func<Type, bool>>();
        for (int i = 0; i < 50000; i++)
        {
            if (!delCanSer(typeof(ObservableObject))) { Console.WriteLine($"FAIL Tier1 at {i}"); return 4; }
            if (i == 100) Thread.Sleep(50);
        }
        Thread.Sleep(200);
        if (!delCanSer(typeof(ObservableObject))) { Console.WriteLine("FAIL Tier1 post-sleep"); return 5; }
        Console.WriteLine("Tier1 50,000 calls + PrepareMethod post-patch: OK!");

        // Functional CrashShield tests
        var rcType = mp.GetTypes().First(t => t.Name == "ReplayContext");
        var rc = RuntimeHelpers.GetUninitializedObject(rcType);
        var f1 = rcType.GetField("_localToRemoteObjects", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var f2 = rcType.GetField("_remoteToLocalObjects", BindingFlags.NonPublic | BindingFlags.Instance)!;
        f1.SetValue(rc, Activator.CreateInstance(f1.FieldType));
        f2.SetValue(rc, Activator.CreateInstance(f2.FieldType));
        rcType.GetMethod("RemoveObjectPairing", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(rc, new object[] { new object() });

        var lcType = mp.GetTypes().First(t => t.Name == "LegacyClientSessionComponent");
        var lc = RuntimeHelpers.GetUninitializedObject(lcType);
        lcType.GetField("_pairingsToRemove", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(lc, new HashSet<Entity> { (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity)) });
        lcType.GetMethod("CollectPairedSubtree", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.Invoke(lc, new object?[] { null });
        lcType.GetMethod("RemovePendingPairings", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.Invoke(lc, null);

        var srvType = mp.GetTypes().First(t => t.Name == "OutOfProcessServerPeerTransport");
        var srv = RuntimeHelpers.GetUninitializedObject(srvType);
        srvType.GetField("_batchesInProgress", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(srv, new Dictionary<ulong, Keen.VRage.Library.Threading.TaskCompletionSource>());
        srvType.GetMethod("AbortPendingObjectReplications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(srv, null);

        var cliT = RuntimeHelpers.GetUninitializedObject(cliTType);
        var nidType = mp.GetTypes().First(t => t.Name == "NetworkId");
        var dodEntType = mp.GetTypes().First(t => t.Name == "DestroyOperationData`1").MakeGenericType(typeof(Entity));
        var msg = RuntimeHelpers.GetUninitializedObject(dodEntType);
        dodEntType.GetField("<ObjectsToDestroy>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(msg, Array.CreateInstance(nidType, 1));
        prdMethod.Invoke(cliT, new object[] { msg });

        // Test RuntimeTypeModel.InternTypeName with ObservableObject
        var rtm = new RuntimeTypeModel();
        NameIndex niObs = rtm.InternTypeName(typeof(ObservableObject));
        NameIndex niIObs = rtm.InternTypeName(iobs);
        if (niObs.Value < 512 || niIObs.Value < 512)
        {
            Console.WriteLine($"FAIL InternTypeName: obs={niObs}, iobs={niIObs}");
            return 6;
        }
        Console.WriteLine($"InternTypeName OK: ObservableObject={niObs.Value}, IObservedCollection={niIObs.Value}");

        // Test unpaired LocalReference RemoveObjectPairing
        var lrType = rcType.GetNestedType("LocalReference", BindingFlags.Public | BindingFlags.NonPublic)!;
        var lr = RuntimeHelpers.GetUninitializedObject(lrType);
        var lrObjField = lrType.GetField("_obj", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                      ?? lrType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).First(f => f.FieldType == typeof(object));
        lrObjField.SetValue(lr, "test_unpaired_obj");
        var remDict = rcType.GetField("_remoteToLocalObjects", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rc)!;
        var dictAdd = remDict.GetType().GetMethod("set_Item")!;
        object remoteKey = new object();
        dictAdd.Invoke(remDict, new[] { remoteKey, lr });
        rcType.GetMethod("RemoveObjectPairing", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(rc, new[] { remoteKey });
        Console.WriteLine("Unpaired LocalReference RemoveObjectPairing: OK");

        // Test ColonizationProgress fallback
        var colProg = (ColonizationProgressClientSessionComponent)RuntimeHelpers.GetUninitializedObject(typeof(ColonizationProgressClientSessionComponent));
        var progModel = colProg.GetProgressFor(default(IdentityId));
        var secProgModel = colProg.GetProgressFor(default(IdentityId), null!);
        if (progModel == null || progModel.Sectors == null || secProgModel == null || secProgModel.Stage == null || secProgModel.Stage.DebugNameShort == null)
        {
            Console.WriteLine("FAIL ColonizationProgress fallback / Stage null");
            return 7;
        }
        Console.WriteLine($"ColonizationProgress fallback OK (Sectors={progModel.Sectors.Count}, Stage={secProgModel.Stage.DebugNameShort})");

        // Test Analytics CrashShield
        var ana = (AnalyticsSessionComponent)RuntimeHelpers.GetUninitializedObject(typeof(AnalyticsSessionComponent));
        typeof(AnalyticsSessionComponent).GetField("_worldStartEvent", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(ana, new WorldStartEvent());
        typeof(AnalyticsSessionComponent).GetField("_colonizationProgress", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(ana, colProg);
        ana.ReportWorldEvent(new JetpackUsedEvent { TimeSpent = 5.0 });
        ana.ReportWorldEvent(
            new JetpackUsedEvent { TimeSpent = 7.0 },
            false,
            new Keen.VRage.Library.Mathematics.Vector3D(10.0, 20.0, 30.0),
            ("VerifyStage", 0.75f),
            true);
        Console.WriteLine("Analytics CrashShield OK");

        // Test RigidBodyComponent.Destroy & CharacterPhysicsComponent.Destroy CrashShield
        var rb = (RigidBodyComponent)RuntimeHelpers.GetUninitializedObject(typeof(RigidBodyComponent));
        typeof(RigidBodyComponent).GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(rb, true);
        typeof(RigidBodyComponent).GetMethod("Destroy", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!.Invoke(rb, null);
        var cpType = typeof(Keen.Game2.Simulation.WorldObjects.Characters.CharacterPhysicsEntityComponent);
        var cp = RuntimeHelpers.GetUninitializedObject(cpType);
        typeof(RigidBodyComponent).GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(cp, true);
        typeof(CharacterPhysicsComponent).GetMethod("Destroy", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!.Invoke(cp, null);
        Console.WriteLine("RigidBody & CharacterPhysics Destroy CrashShield OK");

        // Test MainMenuComponent.JoinViaCode CrashShield
        bool unhandledOnJoin = false;
        AppDomain.CurrentDomain.UnhandledException += (_, _) => unhandledOnJoin = true;
        var gsType = steam.GetType("Keen.VRage.Steam.GameSessions.SteamGameSessionsEngineComponent")!;
        var fakeSessions = (IGameSessionsService)RuntimeHelpers.GetUninitializedObject(gsType);
        var mainMenu = (MainMenuComponent)RuntimeHelpers.GetUninitializedObject(typeof(MainMenuComponent));
        typeof(MainMenuComponent).GetField("_gameSessions", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(mainMenu, fakeSessions);
        typeof(MainMenuComponent).GetField("_gameApp", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(mainMenu, new StubGameApp());
        if (!SessionJoinCode.TryParse("HVWYEEJY", out var joinCodeObj)) return 11;
        typeof(MainMenuComponent).GetMethod("JoinViaCode", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mainMenu, new object[] { joinCodeObj });
        Thread.Sleep(150);
        if (!logs.Any(l => l.Contains("[JoinCodeShield] Searching Steam lobby for join code 'HVWYEEJY'")) || unhandledOnJoin) return 12;
        Console.WriteLine("MainMenuComponent.JoinViaCode CrashShield OK");

        // Test GetPerPlayerData fallback
        var ppd = (InProcessPerPlayerDataClientSessionComponent)RuntimeHelpers.GetUninitializedObject(typeof(InProcessPerPlayerDataClientSessionComponent));
        var disc = ppd.GetPerPlayerData<DiscoveriesPlayerData>(default(IdentityId));
        var gps = ppd.GetPerPlayerData<GPSMarkersData>(default(IdentityId));
        if (disc == null || gps == null || disc.Discoveries == null || gps.GPSMarkers == null) return 8;
        Console.WriteLine("GetPerPlayerData fallback OK");

        // Test EvictStaleServerPeer
        var gns = (GameServerNetworkingComponent)RuntimeHelpers.GetUninitializedObject(typeof(GameServerNetworkingComponent));
        var dummyUser = new GameServiceUser(Guid.NewGuid());
        typeof(GameServerNetworkingComponent).GetField("_validatedPeers", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(gns, new HashSet<GameServiceUser> { dummyUser });
        typeof(GameServerNetworkingComponent).GetField("_pendingPeers", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(gns, new Dictionary<GameServiceUser, long>());
        typeof(GameServerNetworkingComponent).GetField("_pendingCloseDeadlines", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(gns, new Dictionary<GameServiceUser, long>());
        bool evicted = CoopStabilityPatches.EvictStaleServerPeer(gns, dummyUser, "verify_test");
        var snap = CoopStabilityPatches.GetValidatedServerPeersSnapshot(gns);
        if (!evicted || snap.Count != 0) return 9;
        Console.WriteLine("EvictStaleServerPeer OK");

        // Verify PlayersView.!XamlIlPopulate JIT
        MethodInfo? xamlPop = typeof(PlayersView).GetMethod("!XamlIlPopulate", BindingFlags.NonPublic | BindingFlags.Static);
        if (xamlPop != null) RuntimeHelpers.PrepareMethod(xamlPop.MethodHandle);

        // Test MotionInterpolation=false & SendIntervalFrames=1
        if (MotionInterpolationSettings.Instance.Interpolate ||
            Keen.VRage.Multiplayer.Sessions.ConstantDataSendFrequencyProvider.Instance.IntervalFrames != 1)
            return 14;
        Console.WriteLine("MotionInterpolation=false & SendIntervalFrames=1: OK");

        // Test ReconnectComponent.UnsubscribeFromNetworking
        var se2Asm = Assembly.LoadFrom(Path.Combine(gameDir, "SpaceEngineers2.dll"));
        var reconnType = se2Asm.GetType("Keen.Game2.ReconnectComponent")!;
        var gcnType = se2Asm.GetType("Keen.Game2.OutOfProcess.GameClientNetworkingComponent")!;
        var reconn = RuntimeHelpers.GetUninitializedObject(reconnType);
        var gcn = RuntimeHelpers.GetUninitializedObject(gcnType);
        var deadEntity = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));
        typeof(Component).GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance)!.SetValue(gcn, deadEntity);
        var rcSubField = reconnType.GetField("_subscribedNetworkingComponent", BindingFlags.NonPublic | BindingFlags.Instance)!;
        rcSubField.SetValue(reconn, gcn);
        reconnType.GetMethod("UnsubscribeFromNetworking", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(reconn, null);
        if (rcSubField.GetValue(reconn) != null) return 16;
        Console.WriteLine("ReconnectComponent.UnsubscribeFromNetworking OK");

        int extraRc = RunExtendedAuditTests(gameDir, mp, voxels, logs);
        if (extraRc != 0) return extraRc;

        // Test ControlPanelTreeViewModel.SortGrids bounds guard when mainEntity is missing from _grids
        {
            var cpTreeType = typeof(Keen.Game2.Client.UI.TerminalScreen.ControlPanel.ControlPanelTreeViewModel);
            var cpVm = RuntimeHelpers.GetUninitializedObject(cpTreeType);
            var gridsField = cpTreeType.GetField("_grids", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var gridsList = Activator.CreateInstance(gridsField.FieldType)!;
            var gridVmType = gridsField.FieldType.GetGenericArguments()[0];
            var g1 = RuntimeHelpers.GetUninitializedObject(gridVmType);
            var g2 = RuntimeHelpers.GetUninitializedObject(gridVmType);
            var nameField = gridVmType.GetField("_displayName", BindingFlags.NonPublic | BindingFlags.Instance)!;
            nameField.SetValue(g1, "Zulu Grid");
            nameField.SetValue(g2, "Alpha Grid");
            var addMethod = gridsField.FieldType.GetMethod("Add", new[] { gridVmType })!;
            addMethod.Invoke(gridsList, new[] { g1 });
            addMethod.Invoke(gridsList, new[] { g2 });
            gridsField.SetValue(cpVm, gridsList);

            var sortMethod = cpTreeType.GetMethod("SortGrids", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            sortMethod.Invoke(cpVm, new object[] { default(Keen.VRage.Multiplayer.SecureIds.EntityId) });

            var countProp = gridsField.FieldType.GetProperty("Count")!;
            if ((int)countProp.GetValue(gridsList)! != 2)
                return 21;
            var itemProp = gridsField.FieldType.GetProperty("Item")!;
            var firstName = nameField.GetValue(itemProp.GetValue(gridsList, new object[] { 0 })!) as string;
            if (firstName != "Alpha Grid")
                return 22;
            Console.WriteLine("ControlPanelTreeViewModel.SortGrids bounds guard: OK");
        }

        // Verify CoopDetour.ReapplyIfTierPromoted runs cleanly
        if (CoopDetour.ReapplyIfTierPromoted(logs.Add) < 0)
            return 23;
        Console.WriteLine("CoopDetour.ReapplyIfTierPromoted check: OK");

        // Test ControlPanelViewModel.AttachControlPanelModel x64 ABI & CrashShield
        {
            var cpVmType = typeof(Keen.Game2.Client.UI.TerminalScreen.ControlPanel.ControlPanelViewModel);
            var cpVmInst = RuntimeHelpers.GetUninitializedObject(cpVmType);
            var attachMethod = cpVmType.GetMethod("AttachControlPanelModel", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            long beforeCatches = CoopStabilityPatches.CrashShieldCaughtCount;
            var task = (Keen.VRage.Library.Threading.Task<Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelListModel>)
                attachMethod.Invoke(cpVmInst, new object?[] { null })!;
            if (task.GetAwaiter().GetResult() != null)
                return 24;
            if (CoopStabilityPatches.CrashShieldCaughtCount <= beforeCatches)
                return 25;
            Console.WriteLine("ControlPanelViewModel.AttachControlPanelModel x64 ABI & CrashShield: OK");
        }

        // Test PlanetDiscoverable.get_RawMaterials null-biome CrashShield
        {
            var pdType = typeof(Keen.Game2.Simulation.GameSystems.Discoveries.Discoverables.PlanetDiscoverable);
            var pd = (Keen.Game2.Simulation.GameSystems.Discoveries.Discoverables.PlanetDiscoverable)RuntimeHelpers.GetUninitializedObject(pdType);
            long beforeCatches = CoopStabilityPatches.CrashShieldCaughtCount;
            var mats = pd.RawMaterials;
            if (mats == null || mats.Count != 0)
                return 26;
            if (CoopStabilityPatches.CrashShieldCaughtCount <= beforeCatches)
                return 27;
            Console.WriteLine("PlanetDiscoverable.get_RawMaterials null-biome CrashShield: OK");
        }

        // Test ToolsRenderAdapterComponent.OnToolCreated shadow-caster double-spawn guard
        {
            var traType = typeof(Keen.Game2.Client.WorldObjects.Character.ToolsRenderAdapterComponent);
            var tra = RuntimeHelpers.GetUninitializedObject(traType);
            traType.GetField("_toolFirstPersonShadowCasterEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tra, true);
            var fakeTool = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));
            var onToolCreated = traType.GetMethod("OnToolCreated", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            var skipWrap = Activator.CreateInstance(
                typeof(Keen.VRage.Multiplayer.Replications.FailureStrategies.SkipOnReplicationFail<Entity>),
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                new object[] { fakeTool },
                null);
            long beforeCatches = CoopStabilityPatches.CrashShieldCaughtCount;
            onToolCreated.Invoke(tra, new[] { skipWrap });
            if (CoopStabilityPatches.CrashShieldCaughtCount <= beforeCatches)
                return 28;
            Console.WriteLine("ToolsRenderAdapterComponent.OnToolCreated shadow-caster guard: OK");
        }

        // Cockpit-Hotbar behavioral tests (1-6)
        {
            // 1. Controller resolution via PlayerControllerComponent.ControlledEntities (separate InputHandler entity)
            var pcc = (Keen.Game2.Client.GameSystems.PlayerControl.PlayerControllerComponent)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.GameSystems.PlayerControl.PlayerControllerComponent));
            typeof(Keen.Game2.Client.GameSystems.PlayerControl.PlayerControllerComponent)
                .GetField("<ControlledEntities>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(pcc, new List<(Keen.Game2.Client.GameSystems.PlayerControl.IControllable, Entity?)>());

            var charCtrl = (Keen.Game2.Client.GameSystems.PlayerControl.IControllable)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.WorldObjects.Character.CharacterControllableComponent));
            var charIh = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));
            var cockpitCtrl = (Keen.Game2.Client.WorldObjects.CubeBlocks.Cockpit.CockpitControllableComponent)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.WorldObjects.CubeBlocks.Cockpit.CockpitControllableComponent));
            var cockpitIh = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));

            pcc.ControlledEntities.Add((charCtrl, charIh));
            pcc.ControlledEntities.Add((cockpitCtrl, cockpitIh));

            var resolved = CoopStabilityPatches.ResolveActiveCockpitPair(pcc);
            if (resolved == null || !ReferenceEquals(resolved.Value.CockpitCtrl, cockpitCtrl) || !ReferenceEquals(resolved.Value.InputHandler, cockpitIh))
                return 29;

            // 2. Empty provider -> TryApplyCockpitToolbarModel + EnsureToolbarScreenSelectedPage (page 0, non-triggering)
            var btc = (Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent));
            typeof(Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent)
                .GetProperty("Tiles", BindingFlags.Public | BindingFlags.Instance)!
                .SetValue(btc, new System.Collections.ObjectModel.ObservableCollection<System.Collections.ObjectModel.ObservableCollection<Keen.Game2.Simulation.GameSystems.Toolbars.ToolbarTile?>>());

            var model = (Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel));
            var row0 = new System.Collections.ObjectModel.ObservableCollection<Keen.Game2.Simulation.GameSystems.Toolbars.ToolbarTile?> { new Keen.Game2.Simulation.GameSystems.Toolbars.EmptyToolbarTile() };
            var row1 = new System.Collections.ObjectModel.ObservableCollection<Keen.Game2.Simulation.GameSystems.Toolbars.ToolbarTile?> { new Keen.Game2.Simulation.GameSystems.Toolbars.EmptyToolbarTile() };
            typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel)
                .GetProperty("Tiles", BindingFlags.Public | BindingFlags.Instance)!
                .SetValue(model, new System.Collections.ObjectModel.ObservableCollection<System.Collections.ObjectModel.ObservableCollection<Keen.Game2.Simulation.GameSystems.Toolbars.ToolbarTile?>> { row0, row1 });

            int detachCount = 0;
            if (!CoopStabilityPatches.TryApplyCockpitToolbarModel(btc, model, stillValid: true, () => detachCount++))
                return 30;
            if (btc.Tiles.Count != 2 || detachCount != 0)
                return 31;

            var tbVm = (Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel));
            var tbVmType = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel);
            tbVmType.GetField("_toolbarStateHandler", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, btc);
            tbVmType.GetField("_toolbars", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, btc.Tiles);
            tbVmType.GetField("_curToolbarIndex", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, -1);
            tbVmType.GetField("_currentToolbarTiles", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, new System.Collections.ObjectModel.ObservableCollection<Keen.Game2.Simulation.GameSystems.Toolbars.ToolbarTile?>());
            tbVmType.GetField("_toolbarTileViewModels", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, new Avalonia.Collections.AvaloniaList<Keen.Game2.Client.UI.HUD.Toolbar.ToolbarTiles.ToolbarTileViewModel>());
            tbVmType.GetField("<ToolbarSelections>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, new Avalonia.Collections.AvaloniaList<Keen.Game2.Client.UI.HUD.Toolbar.ToolbarScreenViewModel.ToolbarPanelSelectionModel>());
            tbVmType.GetField("<Selection>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, new Avalonia.Controls.Selection.SelectionModel<Keen.Game2.Client.UI.HUD.Toolbar.ToolbarTiles.ToolbarTileViewModel>());

            // [Isolated data-binding test: RefreshToolbar inside SelectToolbar requires Scene/ViewModelFactory]
            try { CoopStabilityPatches.EnsureToolbarScreenSelectedPage(tbVm, btc); } catch (TargetInvocationException) { }
            int curPage = (int)tbVmType.GetField("_curToolbarIndex", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(tbVm)!;
            var curTiles = tbVmType.GetField("_currentToolbarTiles", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(tbVm);
            if (curPage != 0 || !ReferenceEquals(curTiles, row0))
                return 32;

            // 3. Preserves already valid page (e.g. page 1) when ToolbarTileViewModels is populated
            tbVmType.GetField("_curToolbarIndex", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, 1);
            tbVmType.GetField("_currentToolbarTiles", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, row1);
            var dummyTileVm = (Keen.Game2.Client.UI.HUD.Toolbar.ToolbarTiles.ToolbarTileViewModel)RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarTiles.ToolbarTileViewModel));
            tbVm.ToolbarTileViewModels.Add(dummyTileVm);
            if (CoopStabilityPatches.EnsureToolbarScreenSelectedPage(tbVm, btc))
                return 33;
            if ((int)tbVmType.GetField("_curToolbarIndex", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(tbVm)! != 1)
                return 34;

            // 4. Stale response after exit/switch/rejoin is discarded and refcount detached
            var btcStale = (Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent));
            typeof(Keen.Game2.Client.WorldObjects.CubeBlocks.Toolbar.BlockToolbarControllerComponent)
                .GetProperty("Tiles", BindingFlags.Public | BindingFlags.Instance)!
                .SetValue(btcStale, new System.Collections.ObjectModel.ObservableCollection<System.Collections.ObjectModel.ObservableCollection<Keen.Game2.Simulation.GameSystems.Toolbars.ToolbarTile?>>());
            if (CoopStabilityPatches.TryApplyCockpitToolbarModel(btcStale, model, stillValid: false, () => detachCount++))
                return 35;
            if (btcStale.Tiles.Count != 0 || detachCount != 1)
                return 36;

            // 5. Existing _toolbarModel with empty controller.Tiles connects rows idempotently & detaches extra fetchedModel ref
            btc.Tiles.Clear();
            if (!CoopStabilityPatches.TryApplyCockpitToolbarModel(btc, model, stillValid: true, () => detachCount++))
                return 37;
            if (btc.Tiles.Count != 2 || detachCount != 2)
                return 38;
            // Calling again when Tiles is already populated must not duplicate rows or skip detach
            var model2 = (Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel));
            if (CoopStabilityPatches.TryApplyCockpitToolbarModel(btc, model2, stillValid: true, () => detachCount++))
                return 40;
            if (btc.Tiles.Count != 2 || detachCount != 3)
                return 41;

            // 6. Character VM stateHandler is not mistaken for Cockpit BlockToolbarControllerComponent
            var charTbState = (Keen.Game2.Client.UI.HUD.Toolbar.ToolbarState.PlayerToolbarStateSessionComponent)
                RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarState.PlayerToolbarStateSessionComponent));
            tbVmType.GetField("_toolbarStateHandler", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tbVm, charTbState);
            if (CoopStabilityPatches.EnsureToolbarScreenSelectedPage(tbVm, btc))
                return 39;

            // 7. P1: Ready/completed VRage Task<T> (including null) & async completion/fault via AttachVrageTaskContinuation
            {
                int syncCalls = 0;
                Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel? syncRes = null;
                var syncTask = new Keen.VRage.Library.Threading.Task<Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel>(model);
                CoopStabilityPatches.AttachVrageTaskContinuation(syncTask, (r, e) => { syncCalls++; syncRes = r; });
                if (syncCalls != 1 || !ReferenceEquals(syncRes, model))
                    return 42;

                int nullCalls = 0;
                Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel? nullRes = model;
                var nullTask = new Keen.VRage.Library.Threading.Task<Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel>((Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel?)null!);
                CoopStabilityPatches.AttachVrageTaskContinuation(nullTask, (r, e) => { nullCalls++; nullRes = r; });
                if (nullCalls != 1 || nullRes != null)
                    return 43;

                var tcsOk = Keen.VRage.Library.Threading.TaskCompletionSource<Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel>.Create("testOk");
                int asyncCalls = 0;
                Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel? asyncRes = null;
                CoopStabilityPatches.AttachVrageTaskContinuation(tcsOk.Task, (r, e) => { asyncCalls++; asyncRes = r; });
                if (asyncCalls != 0)
                    return 44;
                tcsOk.SetResult(model);
                if (asyncCalls != 1 || !ReferenceEquals(asyncRes, model))
                    return 45;

                var tcsErr = Keen.VRage.Library.Threading.TaskCompletionSource<Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarModel>.Create("testErr");
                int errCalls = 0;
                Exception? gotErr = null;
                CoopStabilityPatches.AttachVrageTaskContinuation(tcsErr.Task, (r, e) => { errCalls++; gotErr = e; });
                tcsErr.SetException(new InvalidOperationException("simulated"));
                if (errCalls != 1 || gotErr == null)
                    return 46;
            }

            // 8. P1: Real HashSet<object> _blockers count & guard (0, 1, 2, unreadable)
            {
                var tbIhType = typeof(Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.ToolbarInputHandlerComponent);
                var tbIh = (Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.ToolbarInputHandlerComponent)
                    RuntimeHelpers.GetUninitializedObject(tbIhType);
                var blockersField = tbIhType.GetField("_blockers", BindingFlags.NonPublic | BindingFlags.Instance)!;

                if (CoopStabilityPatches.TryReadBlockersCount(tbIh, out int cNull) || cNull != -1)
                    return 47;

                var hs = new HashSet<object>();
                blockersField.SetValue(tbIh, hs);
                if (!CoopStabilityPatches.TryReadBlockersCount(tbIh, out int c0) || c0 != 0)
                    return 48;

                hs.Add("blocker1");
                if (!CoopStabilityPatches.TryReadBlockersCount(tbIh, out int c1) || c1 != 1)
                    return 49;

                hs.Add("blocker2");
                if (!CoopStabilityPatches.TryReadBlockersCount(tbIh, out int c2) || c2 != 2)
                    return 50;

                // 9. P1: ReconcileCockpitUiState respects blockers/inputkind & reopens wrapper when IsToolbarActive=true, Wrapper.IsOpen=true, VM=null or foreign
                var wrapper = (Keen.Game2.Client.UI.HUD.Toolbar.ToolbarWrapper)
                    RuntimeHelpers.GetUninitializedObject(typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarWrapper));
                typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolbarWrapper)
                    .GetField("_isOpen", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(wrapper, true);
                tbIhType.GetField("_toolbars", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(tbIh, new List<Keen.Game2.Client.UI.HUD.Toolbar.ToolbarWrapper> { wrapper });
                tbIhType.GetField("_currentToolbarIndex", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(tbIh, 0);
                tbIhType.GetField("_isToolbarActive", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(tbIh, true);

                int actCount = 0, openCount = 0, pageCount = 0;
                // Blocked by blocker -> must NOT activate or open
                if (CoopStabilityPatches.ReconcileCockpitUiState(tbIh, btc, () => null, hasInputKind: true, blockersCount: 1,
                        () => actCount++, () => openCount++, (v, b) => { pageCount++; return true; }))
                    return 51;
                if (actCount != 0 || openCount != 0)
                    return 52;

                // Missing InputKind -> must NOT activate or open
                if (CoopStabilityPatches.ReconcileCockpitUiState(tbIh, btc, () => null, hasInputKind: false, blockersCount: 0,
                        () => actCount++, () => openCount++, (v, b) => { pageCount++; return true; }))
                    return 53;
                if (actCount != 0 || openCount != 0)
                    return 54;

                // IsToolbarActive=true, Wrapper.IsOpen=true, activeVm=null -> must call openWrapperAction (NOT activateHandlerAction)
                if (!CoopStabilityPatches.ReconcileCockpitUiState(tbIh, btc, () => null, hasInputKind: true, blockersCount: 0,
                        () => actCount++, () => openCount++, (v, b) => { pageCount++; return true; }))
                    return 55;
                if (actCount != 0 || openCount != 1)
                    return 56;

                // IsToolbarActive=true, Wrapper.IsOpen=true, activeVm=CharacterVM (foreign StateHandler) -> must call openWrapperAction (NOT activateHandlerAction)
                if (!CoopStabilityPatches.ReconcileCockpitUiState(tbIh, btc, () => tbVm, hasInputKind: true, blockersCount: 0,
                        () => actCount++, () => openCount++, (v, b) => CoopStabilityPatches.EnsureToolbarScreenSelectedPage(v, b)))
                    return 57;
                if (actCount != 0 || openCount != 2)
                    return 58;
            }

            Console.WriteLine("Cockpit-Hotbar behavioral & regression tests (1-9): OK");
        }

        // Regression tests for DetailModelSetToolbarAction.ToString(), TryGetDetailModelType(null) & BuildingAnalytics.OnDeleteBlock
        {
            if (Keen.Game2.Simulation.WorldObjects.CubeBlocks.Toolbar.BlockToolbarServerComponent.TryGetDetailModelType(null!) != null)
                return 59;

            var dmSetType = typeof(Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelToolbarActionBase).Assembly
                .GetType("Keen.Game2.Simulation.GameSystems.Toolbars.Actions.DetailModelSetToolbarAction")!;
            var dmSetInst = RuntimeHelpers.GetUninitializedObject(dmSetType);
            string? str = dmSetInst.ToString();
            if (str == null || !str.Contains("pending"))
                return 60;

            var baType = typeof(Keen.Game2.Client.RuntimeSystems.Analytics.SessionComponents.BuildingAnalyticsSessionComponent);
            var baInst = RuntimeHelpers.GetUninitializedObject(baType);
            var onDel = baType.GetMethod("OnDeleteBlock", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            var delDataType = onDel.GetParameters()[1].ParameterType;
            onDel.Invoke(baInst, new object?[] { null, Activator.CreateInstance(delDataType) });

            var traType = typeof(Keen.Game2.Client.WorldObjects.Character.ToolsRenderAdapterComponent);
            var traInst = RuntimeHelpers.GetUninitializedObject(traType);
            var tryDespawn = traType.GetMethod("TryDespawnFirstPersonToolShadowCaster", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            tryDespawn.Invoke(traInst, new object?[] { null });

            var traRefField = traType.GetField("_firstPersonToolShadowCaster", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var weakRef = new Keen.VRage.Core.Game.Utils.WeakEntityReference();
            var weakRefEntityField = typeof(Keen.VRage.Core.Game.Utils.WeakEntityReference)
                .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                .First(f => f.FieldType == typeof(Keen.VRage.DCS.Components.Entity));
            weakRefEntityField.SetValue(weakRef, RuntimeHelpers.GetUninitializedObject(typeof(Keen.VRage.DCS.Components.Entity)));
            traRefField.SetValue(traInst, weakRef);
            tryDespawn.Invoke(traInst, new object?[] { null });
            if (traRefField.GetValue(traInst) == null)
                throw new Exception("TryDespawnFirstPersonToolShadowCaster nulled _firstPersonToolShadowCaster instead of preserving WeakEntityReference");

            var setEnabled = traType.GetMethod("SetFirstPersonToolShadowCasterEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            setEnabled.Invoke(traInst, new object?[] { true });
            setEnabled.Invoke(traInst, new object?[] { false });

            Console.WriteLine("DetailModelSetToolbarAction.ToString(), BuildingAnalytics.OnDeleteBlock & TryDespawnShadowCaster guards: OK");
        }

        Console.WriteLine($"ALL CHECKS PASSED! ShieldCatches={CoopStabilityPatches.CrashShieldCaughtCount}");
        return 0;
    }

    static int RunExtendedAuditTests(string gameDir, Assembly mpAsm, Assembly voxelsAsm, List<string> logs)
    {
        // 1. Flora Physics Pre-Reserve + Init guard + Rollback (prevents PlanetFloraSector_ServerComposition NRE & collider leak)
        Type? floraPhysType = voxelsAsm.GetType("Keen.VRage.Voxels.Components.Flora.PlanetFloraSectorPhysicsComponent", false);
        Type? floraObType = voxelsAsm.GetType("Keen.VRage.Voxels.Components.Flora.PlanetFloraSectorPhysicsComponentObjectBuilder", false);
        if (floraPhysType == null || floraObType == null) return 20;
        var asymType = typeof(RigidBodyComponent).Assembly.GetType("Keen.VRage.Physics.Data.AsymmetricDestructionData", false);
        var brkType = typeof(RigidBodyComponent).Assembly.GetType("Keen.VRage.Physics.Data.BreakableBodyMinVelocityOverride", false);
        RuntimeComponentInfo floraInfo = RuntimeComponentInfo.For(floraPhysType);
        if (asymType != null && brkType != null)
        {
            int asymId = RuntimeDataInfo.Of(asymType).TypeId;
            int brkId = RuntimeDataInfo.Of(brkType).TypeId;
            if (!floraInfo.ReservedTypeIds.Contains(asymId) || !floraInfo.ReservedTypeIds.Contains(brkId))
            {
                Console.WriteLine("FAIL: PlanetFloraSectorPhysicsComponent missing pre-reserved AsymmetricDestructionData/BreakableBodyMinVelocityOverride");
                return 21;
            }
        }
        var floraStatus = CoopDetour.GetPatchStatuses().FirstOrDefault(r => r.Label == "PlanetFloraSectorPhysicsComponent.Init");
        if (floraStatus.Status != CoopPatchStatus.Applied)
        {
            Console.WriteLine($"FAIL: PlanetFloraSectorPhysicsComponent.Init status={floraStatus.Status}");
            return 21;
        }
        object uninitFlora = RuntimeHelpers.GetUninitializedObject(floraPhysType);
        object floraOb = Activator.CreateInstance(floraObType)!;
        bool invalidCtxThrew = false;
        try
        {
            floraPhysType.GetMethod("Init", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { floraObType }, null)
                ?.Invoke(uninitFlora, new[] { floraOb });
        }
        catch (TargetInvocationException tie) when (tie.InnerException is InvalidOperationException)
        {
            invalidCtxThrew = true;
        }
        object? leakedCollider = floraPhysType.GetField("_floraCollider", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(uninitFlora);
        if (!invalidCtxThrew || leakedCollider != null)
        {
            Console.WriteLine($"FAIL: PlanetFloraSectorPhysicsComponent.Init invalid ctx threw={invalidCtxThrew}, leakedCollider={leakedCollider != null}");
            return 21;
        }
        Console.WriteLine("PlanetFloraSectorPhysicsComponent PreReserve, Init error contract & no-leak guard: OK");

        // 2. OutOfProcessPeerTransport.DispatchMessages detour + Signal outbound sanitization
        Type? oopBase = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.OutOfProcessPeerTransport", false);
        Type? seqCommType = oopBase?.GetNestedType("SequentialCommunication", BindingFlags.NonPublic);
        Type? recordedSigType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.RecordedSignal", false);
        Type? recArgType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.RecorderArg", false);
        if (oopBase == null || seqCommType == null || recordedSigType == null || recArgType == null) return 22;
        var statusRecs = CoopDetour.GetPatchStatuses();
        var oopStatus = statusRecs.FirstOrDefault(r => r.Label == "OutOfProcessPeerTransport.DispatchMessages");
        if (oopStatus.Status != CoopPatchStatus.Applied)
        {
            Console.WriteLine($"FAIL: OutOfProcessPeerTransport.DispatchMessages status={oopStatus.Status} ({oopStatus.Detail})");
            return 23;
        }
        // Check SequentialCommunication with unresolvable signal + OutOfProcessServerPeerTransport mapper rejection
        Type? oopCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.OutOfProcessPeerTransportSessionComponent", false);
        Type? srvTransportType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Server.OutOfProcessServerPeerTransport", false);
        Type? srvCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Server.OutOfProcessServerPeerTransportSessionComponent", false);
        Type? mapperType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.NetworkIdMapper", false);
        if (oopCompType == null || srvTransportType == null || srvCompType == null || mapperType == null) return 24;
        object oopSrv = RuntimeHelpers.GetUninitializedObject(srvTransportType);
        object srvComp = RuntimeHelpers.GetUninitializedObject(srvCompType);
        object netMapper = Activator.CreateInstance(mapperType, true)!;
        var compMapperFld = oopCompType.GetField("<NetworkIdMapper>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)
                         ?? oopCompType.GetField("NetworkIdMapper", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        compMapperFld!.SetValue(srvComp, netMapper);
        (oopBase.GetField("<SessionComponent>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? oopBase.GetField("SessionComponent", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))!.SetValue(oopSrv, srvComp);

        object seqComm = Activator.CreateInstance(seqCommType, nonPublic: true)!;
        oopBase.GetField("_sequentialCommunication", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(oopSrv, seqComm);
        var signalsList = (IList)seqCommType.GetField("_signals", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(seqComm)!;

        object badSig = Activator.CreateInstance(recordedSigType)!;
        var badEntity = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));
        // Make EntityAllocator.IsStub(badEntity) == false by assigning a non-null CompositionData
        var compDataField = typeof(Entity).GetField("<CompositionData>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        compDataField?.SetValue(badEntity, RuntimeHelpers.GetUninitializedObject(compDataField.FieldType));
        object badArg = Activator.CreateInstance(recArgType)!;
        recArgType.GetField("ObjectArg", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(badArg, badEntity);
        Type argListType = typeof(List<>).MakeGenericType(recArgType);
        var argList = (IList)Activator.CreateInstance(argListType)!;
        argList.Add(badArg);
        recordedSigType.GetField("Arguments", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(badSig, argList);

        object goodSig = Activator.CreateInstance(recordedSigType)!;
        signalsList.Add(badSig);
        signalsList.Add(goodSig);
        oopBase.GetMethod("DispatchMessages", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(oopSrv, null);
        if (signalsList.Count != 1)
        {
            Console.WriteLine($"FAIL: DispatchMessages expected 1 valid signal remaining, got {signalsList.Count}.");
            return 25;
        }
        Console.WriteLine("OutOfProcessPeerTransport.DispatchMessages outbound shield (dropped stale entity, preserved valid sibling): OK");

        // 3. ReconnectComponent.UnsubscribeFromNetworking advances session generation, clears fallbacks & guards stale entities
        var se2Asm = Assembly.LoadFrom(Path.Combine(gameDir, "SpaceEngineers2.dll"));
        var reconnType = se2Asm.GetType("Keen.Game2.ReconnectComponent")!;
        var unsubMethod = reconnType.GetMethod("UnsubscribeFromNetworking", BindingFlags.NonPublic | BindingFlags.Instance);
        var unsubStatus = statusRecs.FirstOrDefault(r => r.Label == "ReconnectComponent.UnsubscribeFromNetworking");
        if (unsubMethod == null || unsubStatus.Status != CoopPatchStatus.Applied) return 26;
        long genBefore = CoopStabilityPatches.CurrentSessionGeneration;
        var reconn2 = RuntimeHelpers.GetUninitializedObject(reconnType);
        unsubMethod.Invoke(reconn2, null);
        if (CoopStabilityPatches.CurrentSessionGeneration <= genBefore) return 27;
        Console.WriteLine("ReconnectComponent.UnsubscribeFromNetworking session generation & fallback reset: OK");

        // 4. TypeSerializer.CanTypeNameBeSerialized handles Nullable<T> & Enums
        var ts = typeof(SerializationHelper).Assembly.GetTypes().First(t => t.Name == "TypeSerializer");
        var canSer = ts.GetMethod("CanTypeNameBeSerialized", BindingFlags.Public | BindingFlags.Static)!;
        bool nullVec3 = (bool)canSer.Invoke(null, new object[] { typeof(Vector3?) })!;
        bool nullEnum = (bool)canSer.Invoke(null, new object[] { typeof(DayOfWeek?) })!;
        if (!nullVec3 || !nullEnum)
        {
            Console.WriteLine($"FAIL: TypeSerializer Nullable<Vector3>={nullVec3}, Nullable<DayOfWeek>={nullEnum}");
            return 28;
        }
        Console.WriteLine("TypeSerializer Nullable<T>/Enum serialization check: OK");

        // 5. StatCountingPeerToPeerSession _impl unwrapping in TryGetPeerSteamIdentity
        var testUser = new GameServiceUser(Guid.NewGuid());
        var innerMock = new WrappedIdentityMock(76561198000000123UL);
        var statWrapper = new StatCountingMockWrapper(innerMock);
        if (!CoopSessionBridge.TryGetPeerSteamIdentity(statWrapper, testUser, out SteamNetworkingIdentity unwrapped) ||
            unwrapped.GetSteamID64() != 76561198000000123UL)
        {
            Console.WriteLine("FAIL: TryGetPeerSteamIdentity failed to unwrap _impl.");
            return 29;
        }
        Console.WriteLine("TryGetPeerSteamIdentity _impl unwrap: OK");

        // 6. ProcessReplicationDestruction real handler/mapper/ACK & No-ACK on sync/async failure
        Type? cliTransportType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Client.OutOfProcessClientPeerTransport", false);
        Type? cliCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Client.OutOfProcessClientPeerTransportSessionComponent", false);
        Type? netIdType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.NetworkId", false);
        Type? iHandlerOpen = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.IReplicationHandler`1", false);
        if (cliTransportType == null || cliCompType == null || netIdType == null || iHandlerOpen == null) return 30;
        var destroyStatus = statusRecs.FirstOrDefault(r => r.Label == "OutOfProcessClientPeerTransport.ProcessReplicationDestruction<TObject>");
        if (destroyStatus.Status != CoopPatchStatus.Applied) return 31;

        var oopCli = RuntimeHelpers.GetUninitializedObject(cliTransportType);
        var cliComp = RuntimeHelpers.GetUninitializedObject(cliCompType);
        var cliNetMapper = Activator.CreateInstance(mapperType, true)!;
        compMapperFld!.SetValue(cliComp, cliNetMapper);
        cliTransportType.GetField("<Client>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(oopCli, cliComp);
        var cliSeqComm = Activator.CreateInstance(seqCommType, nonPublic: true)!;
        oopBase.GetField("_sequentialCommunication", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(oopCli, cliSeqComm);

        // Find BatchAck list on SequentialCommunication to verify whether DeferObjectBatchConfirmationAsync emits an ACK
        var ackListField = seqCommType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(f => typeof(IList).IsAssignableFrom(f.FieldType) && f.Name != "_signals" && f.Name != "_sequence");
        IList? ackList = ackListField?.GetValue(cliSeqComm) as IList;

        Type closedHandlerIface = iHandlerOpen.MakeGenericType(typeof(TestObsObj));
        var handlerProxy = DispatchProxy.Create(closedHandlerIface, typeof(MockDestroyHandlerProxy))!;
        var handlerCtl = (MockDestroyHandlerProxy)handlerProxy;

        // Wire _handlers dictionary on cliComp if present
        var handlersDictField = oopCompType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Concat(cliCompType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            .FirstOrDefault(f => typeof(IDictionary).IsAssignableFrom(f.FieldType) &&
                                 f.FieldType.IsGenericType &&
                                 f.FieldType.GetGenericArguments()[0] == typeof(Type));
        if (handlersDictField != null)
        {
            var dict = handlersDictField.GetValue(cliComp) as IDictionary ?? (IDictionary)Activator.CreateInstance(handlersDictField.FieldType)!;
            handlersDictField.SetValue(cliComp, dict);
            dict[typeof(TestObsObj)] = handlerProxy;
        }

        MethodInfo closedProcDest = cliTransportType.GetMethod("ProcessReplicationDestruction", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.MakeGenericMethod(typeof(TestObsObj));
        Type destroyMsgGeneric = closedProcDest.GetParameters()[0].ParameterType;
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var netIdCtor = netIdType.GetConstructor(anyInst, null, new[] { typeof(uint) }, null);
        object MakeNetId(uint v)
        {
            if (netIdCtor != null) return netIdCtor.Invoke(new object[] { v });
            object boxed = RuntimeHelpers.GetUninitializedObject(netIdType);
            var f = netIdType.GetFields(anyInst).FirstOrDefault(x => x.FieldType == typeof(uint) || x.FieldType == typeof(int));
            f?.SetValue(boxed, f.FieldType == typeof(uint) ? (object)v : (int)v);
            return boxed;
        }
        var mapperAdd = mapperType.GetMethods(anyInst).FirstOrDefault(m => m.Name.Contains("Add") && !m.IsGenericMethodDefinition && m.GetParameters().Length == 2);
        void AddToMapper(object nid, object obj)
        {
            if (mapperAdd == null) return;
            var ps = mapperAdd.GetParameters();
            if (ps[0].ParameterType == netIdType) mapperAdd.Invoke(cliNetMapper, new[] { nid, obj });
            else mapperAdd.Invoke(cliNetMapper, new[] { obj, nid });
        }
        var mapperTryGet = mapperType.GetMethod("TryGetObject", anyInst, null, new[] { netIdType }, null)!;

        // Helper to build a DestroyOperationData<TestObsObj>
        object MakeDestroyMsg(uint idVal, ulong batch)
        {
            object msg = RuntimeHelpers.GetUninitializedObject(destroyMsgGeneric);
            Array arr = Array.CreateInstance(netIdType, 1);
            arr.SetValue(MakeNetId(idVal), 0);
            destroyMsgGeneric.GetField("<ObjectsToDestroy>k__BackingField", anyInst)?.SetValue(msg, arr);
            destroyMsgGeneric.GetField("<BatchNumber>k__BackingField", anyInst)?.SetValue(msg, batch);
            return msg;
        }

        if (Keen.VRage.Library.Diagnostics.Log.Default == null)
        {
            var logType = typeof(Keen.VRage.Library.Diagnostics.Log);
            var logInst = Activator.CreateInstance(
                logType,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                new object[] { "verify_mod.log", new MemoryStream(), false, false, false },
                null);
            (logType.GetField("<Default>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static)
                ?? logType.GetField("_default", BindingFlags.NonPublic | BindingFlags.Static))?.SetValue(null, logInst);
            logType.GetProperty("Default", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, logInst);
        }

        // Case A: Sync failure -> NO ACK
        ackList?.Clear();
        var obsSyncFail = new TestObsObj();
        object nid1 = MakeNetId(1001u);
        AddToMapper(nid1, obsSyncFail);
        handlerCtl.Mode = MockDestroyHandlerProxy.RunMode.SyncThrow;
        closedProcDest.Invoke(oopCli, new[] { MakeDestroyMsg(1001u, 101UL) });
        if (ackList != null && ackList.Count != 0)
        {
            Console.WriteLine($"FAIL: ProcessReplicationDestruction emitted ACK on sync throw (count={ackList.Count}).");
            return 31;
        }

        // Case B: Async failure after await -> NO ACK
        ackList?.Clear();
        var obsAsyncFail = new TestObsObj();
        object nid2 = MakeNetId(1002u);
        AddToMapper(nid2, obsAsyncFail);
        handlerCtl.Mode = MockDestroyHandlerProxy.RunMode.AsyncFault;
        closedProcDest.Invoke(oopCli, new[] { MakeDestroyMsg(1002u, 102UL) });
        Thread.Sleep(40);
        if (ackList != null && ackList.Count != 0)
        {
            Console.WriteLine($"FAIL: ProcessReplicationDestruction emitted ACK on async fault (count={ackList.Count}).");
            return 31;
        }

        // Case C: Success -> mapper entry removed + DestroyObjectsAsync called
        var obsOk = new TestObsObj();
        object nid3 = MakeNetId(1003u);
        AddToMapper(nid3, obsOk);
        handlerCtl.Mode = MockDestroyHandlerProxy.RunMode.Success;
        handlerCtl.Calls = 0;
        closedProcDest.Invoke(oopCli, new[] { MakeDestroyMsg(1003u, 103UL) });
        if (handlersDictField != null && (handlerCtl.Calls != 1 || mapperTryGet.Invoke(cliNetMapper, new[] { nid3 }) != null))
        {
            Console.WriteLine($"FAIL: ProcessReplicationDestruction success path Calls={handlerCtl.Calls}, stillMapped={mapperTryGet.Invoke(cliNetMapper, new[] { nid3 }) != null}");
            return 31;
        }

        // Case D: Idempotent already-removed missing pairing -> skipped cleanly without throwing
        closedProcDest.Invoke(oopCli, new[] { MakeDestroyMsg(1004u, 104UL) });
        Console.WriteLine("ProcessReplicationDestruction real handler/mapper/no-ACK on sync+async failure: OK");

        // 7. CoopDetour status tracking & PatchedAddresses non-poisoning on VirtualProtect failure
        IntPtr badAddr = new IntPtr(0x1000);
        bool threw = false;
        try { CoopDetour.WriteAbsoluteJump(badAddr, badAddr); } catch (InvalidOperationException) { threw = true; }
        if (!threw || CoopDetour.IsAddressPatched(badAddr))
        {
            Console.WriteLine("FAIL: CoopDetour poisoned PatchedAddresses on failed VirtualProtect.");
            return 32;
        }
        int tier1Reapplied = CoopDetour.ReapplyIfTierPromoted(Console.WriteLine);
        if (tier1Reapplied < 0) return 33;
        Console.WriteLine($"CoopDetour status ({statusRecs.Count} entries) & rollback safety: OK");

        // 8. PerPlayerData session/component/identity scoping & cleanup
        var ppdA = (InProcessPerPlayerDataClientSessionComponent)RuntimeHelpers.GetUninitializedObject(typeof(InProcessPerPlayerDataClientSessionComponent));
        var ppdB = (InProcessPerPlayerDataClientSessionComponent)RuntimeHelpers.GetUninitializedObject(typeof(InProcessPerPlayerDataClientSessionComponent));
        long rawId1 = 101;
        long rawId2 = 202;
        IdentityId id1 = Unsafe.As<long, IdentityId>(ref rawId1);
        IdentityId id2 = Unsafe.As<long, IdentityId>(ref rawId2);
        var gpsA1 = ppdA.GetPerPlayerData<GPSMarkersData>(id1);
        var gpsA2 = ppdA.GetPerPlayerData<GPSMarkersData>(id2);
        var gpsB1 = ppdB.GetPerPlayerData<GPSMarkersData>(id1);
        if (ReferenceEquals(gpsA1, gpsA2) || ReferenceEquals(gpsA1, gpsB1))
        {
            Console.WriteLine("FAIL: PerPlayerData fallback shared across identities or sessions.");
            return 34;
        }
        CoopStabilityPatches.ClearSessionScopedFallbacks();
        var gpsA1AfterClear = ppdA.GetPerPlayerData<GPSMarkersData>(id1);
        if (ReferenceEquals(gpsA1, gpsA1AfterClear)) return 35;
        Console.WriteLine("PerPlayerData (Session, IdentityId, Type) isolation & clear: OK");

        // 9. FixedChildRefSerializer strict depth 0..3 validation + JSON bounds/duplicate rejection
        var validRef = new ProjectionSourceComponent.ChildRef(new int[] { 7, 13, 29 });
        using (var ms = new MemoryStream())
        {
            using var serCtx = new SerializationContext(ms, "childref_test.json") { LeaveStreamOpen = true };
            var jCtx = JsonSerializationContext.Create(serCtx, false);
            try
            {
                FixedChildRefSerializer.Instance.Serialize(ref jCtx, in validRef);
                jCtx.Writer.Flush();
            }
            finally
            {
                jCtx.Dispose();
            }
            byte[] jsonBytes = ms.ToArray();
            using var deCtx = new SerializationContext(new MemoryStream(jsonBytes), "childref_test.json");
            var jDe = new JsonDeserializationContext { Context = deCtx, Reader = new Utf8JsonReader(jsonBytes) };
            jDe.Reader.Read();
            var roundtrip = FixedChildRefSerializer.Instance.Deserialize(ref jDe);
            if (roundtrip.Depth != 3 || roundtrip[0] != 7 || roundtrip[2] != 29) return 36;
        }
        bool rejectedBadJson = false;
        try
        {
            byte[] badJson = Encoding.UTF8.GetBytes("{\"Depth\":5,\"H0\":1,\"H1\":2,\"H2\":3}");
            using var deCtx2 = new SerializationContext(new MemoryStream(badJson), "bad_depth.json");
            var jDe2 = new JsonDeserializationContext { Context = deCtx2, Reader = new Utf8JsonReader(badJson) };
            jDe2.Reader.Read();
            _ = FixedChildRefSerializer.Instance.Deserialize(ref jDe2);
        }
        catch (SerializationException) { rejectedBadJson = true; }
        bool rejectedDupJson = false;
        try
        {
            byte[] dupJson = Encoding.UTF8.GetBytes("{\"Depth\":1,\"H0\":1,\"H0\":2}");
            using var deCtx3 = new SerializationContext(new MemoryStream(dupJson), "dup_key.json");
            var jDe3 = new JsonDeserializationContext { Context = deCtx3, Reader = new Utf8JsonReader(dupJson) };
            jDe3.Reader.Read();
            _ = FixedChildRefSerializer.Instance.Deserialize(ref jDe3);
        }
        catch (SerializationException) { rejectedDupJson = true; }
        if (!rejectedBadJson || !rejectedDupJson) return 37;
        Console.WriteLine("FixedChildRefSerializer valid roundtrip & corrupt rejection: OK");

        // 10. CoopClientOreSync dynamic spawner + PlanetCompositeOreDeposit + honest snapshot
        CoopClientOreSync.EnsureReflectionInit(Console.WriteLine);
        object? spawner = CoopClientOreSync.CreateDynamicSpawnerForTest(
            System.Collections.Immutable.ImmutableArray<SurfaceBiomeEnvironmentDefinition>.Empty,
            System.Collections.Immutable.ImmutableArray<UndergroundBiomeEnvironmentDefinition>.Empty);
        if (spawner == null)
        {
            Console.WriteLine("FAIL: CoopClientOreSync.CreateDynamicSpawnerForTest returned null.");
            return 38;
        }
        var dummyMat = new VoxelMaterialDefinition();
        if (!CoopClientOreSync.TryCreateCompositeDepositData(new Vector3(10, 20, 30), 6.5f, dummyMat, out PlanetCompositeOreDeposit? oreDep, out object? cddBox) ||
            oreDep == null || cddBox == null)
        {
            return 39;
        }
        var testDiag = new ClientOreDiagnosticsSnapshot(true, "1", "HandDrill", true, true, 75f, 3, 1, true, 4, 12, 12, 1, true, true, true, true);
        if (!testDiag.ToDiagnosticString().Contains("HUDMarkers=3") || !testDiag.ToDiagnosticString().Contains("CompDeposits=12"))
            return 40;
        Console.WriteLine("CoopClientOreSync dynamic spawner, composite deposit & honest diagnostics: OK");

        // 11. CoopUpdater offline vs UpToDate, exact asset match, & SHA256 enforcement
        UpdateStatus offlineRes = CoopUpdater.EvaluateRemoteInfo(null, null, ModInfo.Version, ModInfo.DefaultRepo, isGerman: true);
        if (offlineRes.State != UpdateCheckState.Error)
        {
            Console.WriteLine($"FAIL: Offline check reported {offlineRes.State} instead of Error.");
            return 41;
        }
        using JsonDocument doc = JsonDocument.Parse("{\"assets\":[{\"name\":\"other-stuff.zip\",\"browser_download_url\":\"https://x/other.zip\"},{\"name\":\"SE2-Coop4P-Freunde-v9.9.9.zip\",\"browser_download_url\":\"https://x/good.zip\"}]}");
        string pickedUrl = CoopUpdater.SelectMatchingReleaseAssetUrl(doc.RootElement.GetProperty("assets"), "9.9.9");
        if (pickedUrl != "https://x/good.zip")
        {
            Console.WriteLine($"FAIL: SelectMatchingReleaseAssetUrl picked '{pickedUrl}'.");
            return 42;
        }
        var noHashInfo = new CoopUpdater.RemoteReleaseInfo { Version = "9.9.9", DownloadUrl = "https://x/good.zip", ZipSha256 = "" };
        UpdateStatus missingShaStatus = CoopUpdater.EvaluateRemoteInfo(noHashInfo, null, ModInfo.Version, ModInfo.DefaultRepo);
        if (missingShaStatus.State != UpdateCheckState.Error)
        {
            Console.WriteLine("FAIL: EvaluateRemoteInfo allowed update without SHA256.");
            return 43;
        }
        var goodInfo = new CoopUpdater.RemoteReleaseInfo { Version = "9.9.9", DownloadUrl = "https://x/good.zip", ZipSha256 = new string('a', 64) };
        UpdateStatus okUpdate = CoopUpdater.EvaluateRemoteInfo(goodInfo, null, ModInfo.Version, ModInfo.DefaultRepo);
        if (okUpdate.State != UpdateCheckState.UpdateAvailable) return 44;
        Console.WriteLine("CoopUpdater offline/UpToDate, asset match & mandatory SHA256: OK");

        // 12. 30s Hello-Timeout -> synchronous session disposal -> Poll / Destroy / SteamPeerToPeerSession.CloseConnection safety
        Type gcnType = se2Asm.GetType("Keen.Game2.OutOfProcess.GameClientNetworkingComponent", true)!;
        var gcnPollStatus = statusRecs.FirstOrDefault(r => r.Label == "GameClientNetworkingComponent.Poll");
        var gcnDestroyStatus = statusRecs.FirstOrDefault(r => r.Label == "GameClientNetworkingComponent.Destroy");
        var steamCloseStatus = statusRecs.FirstOrDefault(r => r.Label == "SteamPeerToPeerSession.CloseConnection");
        if (gcnPollStatus.Status != CoopPatchStatus.Applied || gcnDestroyStatus.Status != CoopPatchStatus.Applied)
        {
            Console.WriteLine($"FAIL: GameClientNetworkingComponent patches not applied (Poll={gcnPollStatus.Status}, Destroy={gcnDestroyStatus.Status}).");
            return 45;
        }
        object gcn = RuntimeHelpers.GetUninitializedObject(gcnType);
        var mockSession = new DisposableHandshakeMockSession();
        var serverUser = new GameServiceUser(Guid.NewGuid());
        var readyTcs = Keen.VRage.Library.Threading.TaskCompletionSource.Create("verify_handshake_timeout");
        gcnType.GetField("_comms", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(gcn, mockSession);
        gcnType.GetField("_server", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(gcn, serverUser);
        gcnType.GetField("_readyForSnapshotRequest", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(gcn, readyTcs);
        gcnType.GetField("_handshakeStartTick", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(gcn, Environment.TickCount64 - 60_000L);

        // Simulate PullDataFromServerAsync failing synchronously on FaultPendingHandshake and disposing the comms session immediately
        readyTcs.Task.GetAwaiter().OnCompleted(() => mockSession.Dispose());

        CoopStabilityPatches.DetourGameClientPoll(gcn);
        // Must have closed connection ONCE while live, ZERO times after disposal, and cleared _comms
        if (mockSession.CloseCount != 1 || mockSession.CloseAfterDisposeCount != 0 || !mockSession.IsDisposed ||
            gcnType.GetField("_comms", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(gcn) != null)
        {
            Console.WriteLine($"FAIL: Handshake timeout disposal race: CloseCount={mockSession.CloseCount}, CloseAfterDispose={mockSession.CloseAfterDisposeCount}, IsDisposed={mockSession.IsDisposed}");
            return 46;
        }
        // Subsequent Poll & Destroy must remain idempotent and never touch disposed session
        CoopStabilityPatches.DetourGameClientPoll(gcn);
        CoopStabilityPatches.DetourGameClientDestroy(gcn);
        if (mockSession.CloseCount != 1 || mockSession.CloseAfterDisposeCount != 0)
        {
            Console.WriteLine($"FAIL: Late Poll/Destroy touched disposed session (CloseCount={mockSession.CloseCount}).");
            return 47;
        }
        if (steamCloseStatus.Status == CoopPatchStatus.Applied)
        {
            Assembly steamAsm = AppDomain.CurrentDomain.GetAssemblies().First(a => string.Equals(a.GetName().Name, "VRage.Steam", StringComparison.OrdinalIgnoreCase));
            Type p2pType = steamAsm.GetType("Keen.VRage.Steam.Networking.SteamPeerToPeerSession")!;
            object disposedP2P = RuntimeHelpers.GetUninitializedObject(p2pType);
            p2pType.GetField("_isDisposed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(disposedP2P, true);
            p2pType.GetMethod("CloseConnection", BindingFlags.Public | BindingFlags.Instance)!.Invoke(disposedP2P, new object[] { serverUser });
        }
        Console.WriteLine("GameClientNetworkingComponent 30s hello-timeout, sync disposal & Steam CloseConnection idempotence: OK");

        // 13) CoopPerfDiagnostics disabled-zero-overhead, percentile math & control-state tracking
        CoopPerfDiagnostics.Reset();
        CoopPerfDiagnostics.Enabled = false;
        CoopPerfDiagnostics.RecordSample(PerfMetricKind.FrameGapMs, 42.0);
        PerfSummarySnapshot disabledSnap = CoopPerfDiagnostics.GetSummary(PerfMetricKind.FrameGapMs);
        if (disabledSnap.SampleCount != 0)
        {
            Console.WriteLine($"FAIL: CoopPerfDiagnostics recorded sample while disabled (SampleCount={disabledSnap.SampleCount}).");
            return 48;
        }
        CoopPerfDiagnostics.Enabled = true;
        for (int i = 1; i <= 100; i++)
        {
            CoopPerfDiagnostics.RecordSample(PerfMetricKind.FrameGapMs, i);
        }
        PerfSummarySnapshot enabledSnap = CoopPerfDiagnostics.GetSummary(PerfMetricKind.FrameGapMs);
        if (enabledSnap.SampleCount != 100 || Math.Abs(enabledSnap.Max - 100.0) > 0.01 || enabledSnap.P50 < 49.0 || enabledSnap.P50 > 51.0 || enabledSnap.P95 < 94.0 || enabledSnap.P95 > 96.0 || enabledSnap.P99 < 98.0 || enabledSnap.P99 > 100.0)
        {
            Console.WriteLine($"FAIL: CoopPerfDiagnostics percentile mismatch: count={enabledSnap.SampleCount}, p50={enabledSnap.P50}, p95={enabledSnap.P95}, p99={enabledSnap.P99}, max={enabledSnap.Max}");
            CoopPerfDiagnostics.Enabled = false;
            CoopPerfDiagnostics.Reset();
            return 49;
        }
        CoopPerfDiagnostics.RecordControlState(isNeutral: true, System.Diagnostics.Stopwatch.GetTimestamp());
        if (!CoopPerfDiagnostics.LastObservedMoveNeutral)
        {
            Console.WriteLine("FAIL: CoopPerfDiagnostics.LastObservedMoveNeutral was not updated.");
            CoopPerfDiagnostics.Enabled = false;
            CoopPerfDiagnostics.Reset();
            return 50;
        }
        CoopPerfDiagnostics.Enabled = false;
        CoopPerfDiagnostics.Reset();
        Console.WriteLine("CoopPerfDiagnostics disabled-zero-overhead, percentiles & control-state: OK");

        // 14) CoopClientOreSync cache stats & disabled EnableOreDiagnostics fast-exit
        CoopClientOreSync.ClearCacheForTest();
        var cacheStats = CoopClientOreSync.GetCacheStats();
        if (cacheStats.Hits != 0 || cacheStats.Misses != 0 || cacheStats.DedupSkipped != 0 || cacheStats.CachedCount != 0)
        {
            Console.WriteLine($"FAIL: CoopClientOreSync.ClearCacheForTest left non-zero stats: {cacheStats}");
            return 51;
        }
        var disabledDiagConfig = new CoopConfig { EnableOreDiagnostics = false };
        var diagSnap = CoopClientOreSync.CaptureAndMaybeLogDiagnostics(null!, null, null, disabledDiagConfig, _ => { });
        if (diagSnap.PlanetCount != 0 || diagSnap.SyncedSectors != 0 || diagSnap.SyncedDeposits != 0)
        {
            Console.WriteLine($"FAIL: Disabled CaptureAndMaybeLogDiagnostics returned non-empty snapshot: {diagSnap}");
            return 52;
        }
        Console.WriteLine("CoopClientOreSync cache stats & disabled diagnostics fast-exit: OK");

        // 15) DetourOopProcessFromRemote & deferred packet queue guard on uninitialized component
        Type? oopCompTypePerf = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Server.OutOfProcessServerPeerTransportSessionComponent");
        if (oopCompTypePerf == null)
        {
            Console.WriteLine("FAIL: OutOfProcessServerPeerTransportSessionComponent type not found.");
            return 53;
        }
        object uninitOopComp = RuntimeHelpers.GetUninitializedObject(oopCompTypePerf);
        CoopStabilityPatches.ClearDeferredPackets(uninitOopComp);
        CoopStabilityPatches.DetourOopProcessFromRemote(uninitOopComp);
        int deferredAfter = CoopStabilityPatches.GetDeferredPacketCount(uninitOopComp);
        if (deferredAfter != 0)
        {
            Console.WriteLine($"FAIL: Expected 0 deferred packets on uninitialized component, got {deferredAfter}.");
            return 54;
        }
        Console.WriteLine("DetourOopProcessFromRemote & deferred queue uninitialized guard: OK");

        // 16) TerminalInventoryInteraction.TransferItemAsync x64 struct-return ABI & CrashShield
        var tiiType = typeof(Keen.Game2.Client.UI.TerminalScreen.TerminalInventoryInteraction);
        var termInvField = tiiType.GetField("_terminalInventory", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var createProxyMethod = typeof(DispatchProxy).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == nameof(DispatchProxy.Create) && m.GetGenericArguments().Length == 2)
            .MakeGenericMethod(termInvField.FieldType, typeof(MockTerminalInventoryProxy));
        object mockInv = createProxyMethod.Invoke(null, null)!;
        var mockInvCtrl = (MockTerminalInventoryProxy)mockInv;
        var tii = (Keen.Game2.Client.UI.TerminalScreen.TerminalInventoryInteraction)RuntimeHelpers.GetUninitializedObject(tiiType);
        termInvField.SetValue(tii, mockInv);
        tiiType.GetField("_lifetime", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tii, new object());

        mockInvCtrl.ShouldThrow = false;
        var okTransfer = tii.TransferItemAsync(null!, null!, Keen.VRage.Library.Mathematics.FixedPoint.One, 0).GetAwaiter().GetResult();
        if (!okTransfer.HasValue || okTransfer.Value.Amount != Keen.VRage.Library.Mathematics.FixedPoint.One)
        {
            Console.WriteLine($"FAIL: TransferItemAsync success path returned unexpected result: {okTransfer}");
            return 55;
        }

        mockInvCtrl.ShouldThrow = true;
        var shieldedTransfer = tii.TransferItemAsync(null!, null!, Keen.VRage.Library.Mathematics.FixedPoint.One, 0).GetAwaiter().GetResult();
        if (shieldedTransfer.HasValue)
        {
            Console.WriteLine($"FAIL: TransferItemAsync fault path should have returned null, got: {shieldedTransfer}");
            return 56;
        }
        Console.WriteLine("TerminalInventoryInteraction.TransferItemAsync x64 ABI & CrashShield: OK");

        // 17) ClientObservedCollection.UpdateFromRemote OOB Remove CrashShield
        Type? cocType = typeof(Keen.VRage.Multiplayer.Replications.ObservableObjectReplicationSessionComponent)
            .GetNestedType("ClientObservedCollection", BindingFlags.Public | BindingFlags.NonPublic);
        if (cocType == null)
        {
            Console.WriteLine("FAIL: ClientObservedCollection type not found.");
            return 57;
        }
        object cocInst = RuntimeHelpers.GetUninitializedObject(cocType);
        var obsList = new System.Collections.ObjectModel.ObservableCollection<string> { "a", "b" };
        cocType.GetProperty("Source", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(cocInst, obsList);
        MethodInfo updateFromRemote = cocType.GetMethod("UpdateFromRemote", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
        updateFromRemote.Invoke(cocInst, new object[] { Keen.VRage.Multiplayer.Replications.ReplicatedCollectionChange.Remove(5, 1) });
        if (obsList.Count != 2)
        {
            Console.WriteLine($"FAIL: OOB Remove modified list unexpectedly (count={obsList.Count}).");
            return 58;
        }
        updateFromRemote.Invoke(cocInst, new object[] { Keen.VRage.Multiplayer.Replications.ReplicatedCollectionChange.Remove(0, 1) });
        if (obsList.Count != 1 || obsList[0] != "b")
        {
            Console.WriteLine($"FAIL: Valid Remove did not update list properly (count={obsList.Count}).");
            return 59;
        }
        Console.WriteLine("ClientObservedCollection.UpdateFromRemote OOB guard & CrashShield: OK");

        // 18) ToolToolbarHandlerComponent.StopHandling x64 ABI & null/deadlock guard
        var tthType = typeof(Keen.Game2.Client.UI.HUD.Toolbar.ToolToolbarHandlerComponent);
        var tthInst = (Keen.Game2.Client.UI.HUD.Toolbar.ToolToolbarHandlerComponent)RuntimeHelpers.GetUninitializedObject(tthType);
        tthInst.StopHandling(true, false).GetAwaiter().GetResult();
        tthType.GetField("_currentTile", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(tthInst, new Keen.Game2.Simulation.GameSystems.Toolbars.ToolToolbarTile());
        tthInst.StopHandling(true, false).GetAwaiter().GetResult();
        Console.WriteLine("ToolToolbarHandlerComponent.StopHandling ABI & deadlock guard: OK");

        CoopStabilityPatches.DetourOopDispatchDataToRemote(uninitOopComp);
        Console.WriteLine("OutOfProcessPeerTransportSessionComponent.DispatchDataToRemote guard: OK");

        // 19) Real SectorId field binding, neighbor sector calc & readiness check failure
        if (!CoopClientOreSync.VerifyReflectionReadinessForTest(Console.WriteLine))
        {
            Console.WriteLine("FAIL: CoopClientOreSync.VerifyReflectionReadinessForTest returned false.");
            return 86;
        }
        if (!CoopClientOreSync.TryCreateAndReadSectorIdForTest(new Vector2I(2, -3), 4, 1, out byte sFace, out Vector2I sOff, out int sLayer, out long sPacked) ||
            sFace != 4 || sOff != new Vector2I(2, -3) || sLayer != 1 || sPacked == 0)
        {
            Console.WriteLine($"FAIL: SectorId field binding mismatch (face={sFace}, off={sOff}, layer={sLayer}, packed={sPacked}).");
            return 87;
        }
        if (CoopClientOreSync.CheckReadinessWithMissingMemberForTest())
        {
            Console.WriteLine("FAIL: Readiness check should fail when SectorId FaceIndex getter is missing.");
            return 88;
        }
        Console.WriteLine("CoopClientOreSync real SectorId field binding & readiness check: OK");

        // 20) Real ControlData InvocationStub hook & MotionArrival/PoseDelta telemetry
        unsafe
        {
            CoopPerfDiagnostics.Reset();
            CoopPerfDiagnostics.Enabled = true;
            var cmcType = typeof(Keen.Game2.Client.WorldObjects.Character.CharacterMovementControlComponent);
            MethodInfo? applyStub = cmcType.GetMethod("ApplyControlData_InvocationStub", BindingFlags.NonPublic | BindingFlags.Static);
            if (applyStub == null)
            {
                Console.WriteLine("FAIL: ApplyControlData_InvocationStub not found.");
                return 89;
            }
            var lookOffsetType = cmcType.GetMethod("ApplyControlData", BindingFlags.NonPublic | BindingFlags.Static)!.GetParameters()[1].ParameterType.GetGenericArguments()[0];
            byte* lookBuf = stackalloc byte[64];
            new Span<byte>(lookBuf, 64).Clear();
            byte dirty = 0;
            var cd = new Keen.Game2.Simulation.WorldObjects.Movement.ControlData { Movement = new Vector3(1, 0, 0), Rotation = new Vector3(0.05f, 0, 0) };
            byte* dummyEnt = stackalloc byte[32];
            int* strides = stackalloc int[4] { 0, 0, 0, 0 };
            byte** ptrBlock = stackalloc byte*[5];
            ptrBlock[0] = (byte*)strides;
            ptrBlock[1] = dummyEnt;
            ptrBlock[2] = (byte*)&cd;
            ptrBlock[3] = lookBuf;
            ptrBlock[4] = &dirty;
            applyStub.Invoke(null, new object?[] { (IntPtr)(ptrBlock + 1), 1, null!, null! });
            if (CoopPerfDiagnostics.LastObservedMoveNeutral)
            {
                Console.WriteLine("FAIL: Non-neutral ControlData should set LastObservedMoveNeutral = false.");
                CoopPerfDiagnostics.Enabled = false;
                CoopPerfDiagnostics.Reset();
                return 90;
            }
            cd = default;
            applyStub.Invoke(null, new object?[] { (IntPtr)(ptrBlock + 1), 1, null!, null! });
            if (!CoopPerfDiagnostics.LastObservedMoveNeutral || CoopPerfDiagnostics.GetSummary(PerfMetricKind.ControlStateAgeMs).SampleCount < 1)
            {
                Console.WriteLine("FAIL: Key-up neutral ControlData did not update telemetry.");
                CoopPerfDiagnostics.Enabled = false;
                CoopPerfDiagnostics.Reset();
                return 91;
            }
            CoopPerfDiagnostics.RecordMotionArrivalAndPoseDelta(0.25, 1.5, System.Diagnostics.Stopwatch.GetTimestamp());
            CoopPerfDiagnostics.RecordMotionArrivalAndPoseDelta(0.50, 2.0, System.Diagnostics.Stopwatch.GetTimestamp() + 1000);
            if (CoopPerfDiagnostics.GetSummary(PerfMetricKind.PoseCorrectionDistM).Max < 0.49 ||
                CoopPerfDiagnostics.GetSummary(PerfMetricKind.PoseCorrectionAngleDeg).Max < 1.99)
            {
                Console.WriteLine("FAIL: MotionArrival/PoseDelta telemetry mismatch.");
                CoopPerfDiagnostics.Enabled = false;
                CoopPerfDiagnostics.Reset();
                return 92;
            }
            CoopPerfDiagnostics.Enabled = false;
            CoopPerfDiagnostics.Reset();
            Console.WriteLine("Real ControlData InvocationStub & MotionArrival/PoseDelta telemetry: OK");
        }

        int pumpRc = RunPacketPumpBehavioralTests();
        if (pumpRc != 0) return pumpRc;

        return 0;
    }

    private sealed class TestObsObj { }

    private sealed class FakePacketSource : IPacketPumpSource
    {
        public readonly Queue<(GameServiceUser Peer, byte[] Data, Action? OnDispose)> Packets = new();
        public int DisposedCount { get; private set; }

        public void Enqueue(GameServiceUser peer, byte[] data, Action? onDispose = null)
        {
            Packets.Enqueue((peer, data, onDispose));
        }

        public bool TryReadNext(PacketSpanCallback onPacket)
        {
            if (Packets.Count == 0)
                return false;

            var (peer, data, onDispose) = Packets.Dequeue();
            try
            {
                onPacket(peer, data);
            }
            finally
            {
                // Immediately wipe/invalidate source buffer after callback returns to prove zero span escape
                Array.Fill(data, (byte)0xFF);
                onDispose?.Invoke();
                DisposedCount++;
            }
            return true;
        }
    }

    private sealed class FakeClock
    {
        public long NowMs;
        public long GetTicks() => NowMs * 1000L; // 1 tick = 1 microsecond, ticksPerSecond = 1_000_000
    }

    private static int RunPacketPumpBehavioralTests()
    {
        const long TicksPerSec = 1_000_000L;
        var peerA = new GameServiceUser(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var peerB = new GameServiceUser(Guid.Parse("22222222-2222-2222-2222-222222222222"));

        // 1) Empty input, single packet, and normal burst: exact once & FIFO
        {
            var clock = new FakeClock { NowMs = 100 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(10.0, 8, 1024), clock.GetTicks, TicksPerSec);
            var src = new FakePacketSource();
            var seen = new List<byte>();

            var r0 = pump.Pump(src, (_, d) => { seen.Add(d[0]); return 1; });
            if (r0.PacketsProcessed != 0 || r0.QueuedPacketsRemaining != 0)
            {
                Console.WriteLine("FAIL [Pump#1a]: Empty input should process 0 packets.");
                return 60;
            }

            src.Enqueue(peerA, new byte[] { 10 });
            var r1 = pump.Pump(src, (_, d) => { seen.Add(d[0]); return 2; });
            if (r1.PacketsProcessed != 1 || r1.ChunksProcessed != 2 || seen.Count != 1 || seen[0] != 10)
            {
                Console.WriteLine("FAIL [Pump#1b]: Single packet mismatch.");
                return 61;
            }

            src.Enqueue(peerA, new byte[] { 11 });
            src.Enqueue(peerA, new byte[] { 12 });
            src.Enqueue(peerA, new byte[] { 13 });
            var rBurst = pump.Pump(src, (_, d) => { seen.Add(d[0]); return 1; });
            if (rBurst.PacketsProcessed != 3 || !seen.SequenceEqual(new byte[] { 10, 11, 12, 13 }))
            {
                Console.WriteLine("FAIL [Pump#1c]: Burst FIFO order mismatch.");
                return 62;
            }
        }

        // 2) More packets than capacity limit: no overtaking, no loss, stops intake and resumes
        {
            var clock = new FakeClock { NowMs = 200 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(10.0, MaxQueuedPackets: 2, MaxQueuedBytes: 1024), clock.GetTicks, TicksPerSec);
            var src = new FakePacketSource();
            var seen = new List<byte>();

            if (!pump.TryEnqueueDeferred(peerA, new byte[] { 1 }) ||
                !pump.TryEnqueueDeferred(peerA, new byte[] { 2 }) ||
                pump.TryEnqueueDeferred(peerA, new byte[] { 3 }))
            {
                Console.WriteLine("FAIL [Pump#2a]: Capacity limit of 2 packets was not enforced.");
                return 63;
            }
            src.Enqueue(peerA, new byte[] { 3 });
            src.Enqueue(peerA, new byte[] { 4 });

            // Budget 1ms, each packet takes 2ms -> processes 1 packet from backlog, stops before 2nd, does NOT read src
            var r1 = pump.Pump(src, (_, d) => { clock.NowMs += 11; seen.Add(d[0]); return 1; });
            if (r1.PacketsProcessed != 1 || r1.QueuedPacketsRemaining != 1 || src.Packets.Count != 2)
            {
                Console.WriteLine($"FAIL [Pump#2b]: Expected 1 processed and 2 unread in source, got proc={r1.PacketsProcessed}, rem={r1.QueuedPacketsRemaining}, src={src.Packets.Count}.");
                return 64;
            }
            var r2 = pump.Pump(src, (_, d) => { seen.Add(d[0]); return 1; });
            if (r2.PacketsProcessed != 3 || !seen.SequenceEqual(new byte[] { 1, 2, 3, 4 }))
            {
                Console.WriteLine("FAIL [Pump#2c]: Resumed order/completeness mismatch.");
                return 65;
            }
        }

        // 3) Sustained input across multiple ticks: budget stop returns to engine instead of draining forever
        {
            var clock = new FakeClock { NowMs = 300 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(5.0, 16, 4096), clock.GetTicks, TicksPerSec);
            var src = new FakePacketSource();
            for (byte i = 1; i <= 6; i++) src.Enqueue(peerA, new[] { i });

            var seen = new List<byte>();
            var t1 = pump.Pump(src, (_, d) => { clock.NowMs += 3; seen.Add(d[0]); return 1; }); // 2 pkts -> 6ms >= 5ms -> stops
            if (!t1.StoppedByBudget || t1.PacketsProcessed != 2 || src.Packets.Count != 4)
            {
                Console.WriteLine($"FAIL [Pump#3a]: Expected budget stop after 2 pkts, got proc={t1.PacketsProcessed}, stop={t1.StoppedByBudget}, src={src.Packets.Count}.");
                return 66;
            }
            var t2 = pump.Pump(src, (_, d) => { clock.NowMs += 3; seen.Add(d[0]); return 1; });
            var t3 = pump.Pump(src, (_, d) => { clock.NowMs += 3; seen.Add(d[0]); return 1; });
            if (!seen.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6 }) || t2.PacketsProcessed != 2 || t3.PacketsProcessed != 2)
            {
                Console.WriteLine("FAIL [Pump#3b]: Multi-tick drain mismatch.");
                return 67;
            }
        }

        // 4) Existing backlog + new packets: older data stays in front across multiple calls
        {
            var clock = new FakeClock { NowMs = 400 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(5.0, 8, 1024), clock.GetTicks, TicksPerSec);
            pump.TryEnqueueDeferred(peerA, new byte[] { 10 });
            clock.NowMs += 7;
            pump.TryEnqueueDeferred(peerA, new byte[] { 20 });

            var src = new FakePacketSource();
            src.Enqueue(peerA, new byte[] { 30 });
            var seen = new List<byte>();

            var r1 = pump.Pump(src, (_, d) => { clock.NowMs += 6; seen.Add(d[0]); return 1; });
            if (r1.PacketsProcessed != 1 || r1.OldestQueuedAgeMs <= 0 || src.Packets.Count != 1)
            {
                Console.WriteLine("FAIL [Pump#4a]: Backlog should stay ahead of source and report age.");
                return 68;
            }
            var r2 = pump.Pump(src, (_, d) => { seen.Add(d[0]); return 1; });
            if (!seen.SequenceEqual(new byte[] { 10, 20, 30 }) || r2.QueuedPacketsRemaining != 0)
            {
                Console.WriteLine("FAIL [Pump#4b]: Backlog+new order mismatch.");
                return 69;
            }
        }

        // 5) Byte limit, varying packet sizes, and valid oversized single packet
        {
            var clock = new FakeClock { NowMs = 500 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(10.0, 16, MaxQueuedBytes: 10), clock.GetTicks, TicksPerSec);
            if (!pump.TryEnqueueDeferred(peerA, new byte[6]) ||
                pump.TryEnqueueDeferred(peerA, new byte[6])) // 6+6 > 10 -> must reject
            {
                Console.WriteLine("FAIL [Pump#5a]: Byte limit was not enforced.");
                return 70;
            }
            if (!pump.TryEnqueueDeferred(peerA, new byte[4])) // 6+4 == 10 -> allowed
            {
                Console.WriteLine("FAIL [Pump#5b]: Exact byte boundary should fit.");
                return 71;
            }
            pump.InvalidateSession();

            // Single valid oversized packet (> MaxQueuedBytes=10) when queue empty is accepted once without truncation
            var big = new byte[25];
            big[0] = 0xAB;
            big[24] = 0xCD;
            if (!pump.TryEnqueueDeferred(peerA, big) || pump.TryEnqueueDeferred(peerA, new byte[1]))
            {
                Console.WriteLine("FAIL [Pump#5c]: Single oversized rule failed.");
                return 72;
            }
            var src = new FakePacketSource();
            int gotLen = 0;
            byte first = 0, last = 0;
            var r = pump.Pump(src, (_, d) => { gotLen = d.Length; first = d[0]; last = d[^1]; return 1; });
            if (gotLen != 25 || first != 0xAB || last != 0xCD || r.OversizedSinglePackets != 0) // counted on enqueue
            {
                Console.WriteLine("FAIL [Pump#5d]: Oversized single packet corrupted.");
                return 73;
            }
            if (pump.GetDiagnosticCounters().OversizedSinglePackets != 1)
            {
                Console.WriteLine("FAIL [Pump#5e]: OversizedSinglePackets counter mismatch.");
                return 74;
            }
        }

        // 6) One expensive atomic packet: no partial dispatch, duration overrun measured, further work deferred
        {
            var clock = new FakeClock { NowMs = 600 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(5.0, 8, 1024), clock.GetTicks, TicksPerSec);
            var src = new FakePacketSource();
            src.Enqueue(peerA, new byte[] { 1 });
            src.Enqueue(peerA, new byte[] { 2 });
            var seen = new List<byte>();

            var r1 = pump.Pump(src, (_, d) => { clock.NowMs += 25; seen.Add(d[0]); return 3; });
            if (r1.PacketsProcessed != 1 || r1.ChunksProcessed != 3 || !r1.StoppedByBudget ||
                Math.Abs(r1.MaxSinglePacketMs - 25.0) > 0.01 || src.Packets.Count != 1)
            {
                Console.WriteLine($"FAIL [Pump#6]: Expensive atomic packet handling mismatch (proc={r1.PacketsProcessed}, max={r1.MaxSinglePacketMs}).");
                return 75;
            }
        }

        // 7) Message dispose immediately after intake: deferred payload remains valid; buffers returned on success/clear
        {
            var clock = new FakeClock { NowMs = 700 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(10.0, 8, 1024), clock.GetTicks, TicksPerSec);
            byte[] original = { 42, 43, 44 };
            pump.TryEnqueueDeferred(peerA, original);
            Array.Fill(original, (byte)0x00); // Simulate caller/message disposal immediately after intake

            byte[]? observed = null;
            pump.Pump(new FakePacketSource(), (_, d) => { observed = d.ToArray(); return 1; });
            if (observed == null || !observed.SequenceEqual(new byte[] { 42, 43, 44 }) || pump.QueuedByteCount != 0)
            {
                Console.WriteLine("FAIL [Pump#7]: Deferred payload did not survive caller buffer mutation/dispose.");
                return 76;
            }
        }

        // 8) Decoder/handler error: failing packet does not kill remaining queue; ProcessErrors tracked
        {
            var clock = new FakeClock { NowMs = 800 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(10.0, 8, 1024), clock.GetTicks, TicksPerSec);
            var src = new FakePacketSource();
            src.Enqueue(peerA, new byte[] { 1 });
            src.Enqueue(peerA, new byte[] { 99 }); // fails
            src.Enqueue(peerA, new byte[] { 2 });

            var ok = new List<byte>();
            var errs = 0;
            var r = pump.Pump(
                src,
                (_, d) =>
                {
                    if (d[0] == 99) throw new InvalidDataException("corrupt");
                    ok.Add(d[0]);
                    return 1;
                },
                _ => errs++);
            if (r.ProcessErrors != 1 || errs != 1 || !ok.SequenceEqual(new byte[] { 1, 2 }) || pump.QueuedPacketCount != 0)
            {
                Console.WriteLine("FAIL [Pump#8]: Handler error handling mismatch.");
                return 77;
            }
        }

        // 9) Session/transport change during backlog & rejoin of same peer: old packets never applied to new session
        {
            var clock = new FakeClock { NowMs = 900 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(10.0, 8, 1024), clock.GetTicks, TicksPerSec);
            long gen1 = pump.CurrentGeneration;
            pump.TryEnqueueDeferred(peerA, new byte[] { 77 }, gen1);
            int dropped = pump.InvalidateSession();
            long gen2 = pump.CurrentGeneration;
            if (dropped != 1 || gen2 <= gen1 || pump.QueuedPacketCount != 0 || pump.QueuedByteCount != 0)
            {
                Console.WriteLine("FAIL [Pump#9a]: InvalidateSession did not drop old backlog.");
                return 78;
            }
            if (pump.TryEnqueueDeferred(peerA, new byte[] { 88 }, expectedGeneration: gen1))
            {
                Console.WriteLine("FAIL [Pump#9b]: Stale generation enqueue should be rejected.");
                return 79;
            }
            var src = new FakePacketSource();
            src.Enqueue(peerA, new byte[] { 99 });
            var seen = new List<byte>();
            pump.Pump(src, (_, d) => { seen.Add(d[0]); return 1; });
            if (!seen.SequenceEqual(new byte[] { 99 }))
            {
                Console.WriteLine("FAIL [Pump#9c]: Old session packets leaked into new session.");
                return 80;
            }
        }

        // 10) Multiple peers: InvalidatePeer drops only evicted peer, preserves other peers' FIFO backlog
        {
            var clock = new FakeClock { NowMs = 1000 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(10.0, 8, 1024), clock.GetTicks, TicksPerSec);
            pump.TryEnqueueDeferred(peerA, new byte[] { 1 });
            pump.TryEnqueueDeferred(peerB, new byte[] { 2 });
            pump.TryEnqueueDeferred(peerA, new byte[] { 3 });
            pump.TryEnqueueDeferred(peerB, new byte[] { 4 });

            int dropped = pump.InvalidatePeer(peerA);
            if (dropped != 2 || pump.QueuedPacketCount != 2)
            {
                Console.WriteLine("FAIL [Pump#10a]: InvalidatePeer count mismatch.");
                return 81;
            }
            var seen = new List<(GameServiceUser, byte)>();
            pump.Pump(new FakePacketSource(), (p, d) => { seen.Add((p, d[0])); return 1; });
            if (seen.Count != 2 || !seen[0].Equals((peerB, (byte)2)) || !seen[1].Equals((peerB, (byte)4)))
            {
                Console.WriteLine("FAIL [Pump#10b]: Valid peer backlog corrupted.");
                return 82;
            }
        }

        // 11) Replication-dependent sequence (Create -> Update -> Destroy) across budget split
        {
            var clock = new FakeClock { NowMs = 1100 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(4.0, 8, 1024), clock.GetTicks, TicksPerSec);
            var src = new FakePacketSource();
            src.Enqueue(peerA, new byte[] { 1 }); // Create
            src.Enqueue(peerA, new byte[] { 2 }); // Update
            src.Enqueue(peerA, new byte[] { 3 }); // Destroy

            var log = new List<string>();
            bool created = false, destroyed = false;
            int Handler(GameServiceUser _, ReadOnlySpan<byte> d)
            {
                clock.NowMs += 5; // triggers budget stop after every single packet
                switch (d[0])
                {
                    case 1: created = true; log.Add("C"); break;
                    case 2:
                        if (!created || destroyed) throw new InvalidOperationException("Update out of order");
                        log.Add("U");
                        break;
                    case 3:
                        if (!created) throw new InvalidOperationException("Destroy before Create");
                        destroyed = true;
                        log.Add("D");
                        break;
                }
                return 1;
            }

            pump.Pump(src, Handler);
            pump.Pump(src, Handler);
            pump.Pump(src, Handler);
            if (!log.SequenceEqual(new[] { "C", "U", "D" }))
            {
                Console.WriteLine($"FAIL [Pump#11]: Dependency order broken: {string.Join(",", log)}");
                return 83;
            }
        }

        // 12) Diagnostics disabled vs enabled on real pump reports
        {
            CoopPerfDiagnostics.Reset();
            CoopPerfDiagnostics.Enabled = false;
            var clock = new FakeClock { NowMs = 1200 };
            using var pump = new CoopPacketPump(new PacketPumpOptions(10.0, 8, 1024), clock.GetTicks, TicksPerSec);
            var src = new FakePacketSource();
            src.Enqueue(peerA, new byte[] { 5, 6, 7 });
            var repDisabled = pump.Pump(src, (_, d) => { clock.NowMs += 2; return 2; });
            CoopPerfDiagnostics.RecordPacketPumpRun(in repDisabled);
            if (CoopPerfDiagnostics.GetSummary(PerfMetricKind.NetProcessFromRemoteMs).SampleCount != 0)
            {
                Console.WriteLine("FAIL [Pump#12a]: Disabled diagnostics recorded samples.");
                return 84;
            }

            CoopPerfDiagnostics.Enabled = true;
            src.Enqueue(peerA, new byte[] { 8, 9 });
            var repEnabled = pump.Pump(src, (_, d) => { clock.NowMs += 4; return 3; });
            CoopPerfDiagnostics.RecordPacketPumpRun(in repEnabled);
            var sum = CoopPerfDiagnostics.GetSummary(PerfMetricKind.NetProcessFromRemoteMs);
            var singleSum = CoopPerfDiagnostics.GetSummary(PerfMetricKind.PumpMaxSinglePacketMs);
            CoopPerfDiagnostics.Enabled = false;
            CoopPerfDiagnostics.Reset();
            if (sum.SampleCount != 1 || singleSum.SampleCount != 1 || singleSum.Max < 3.9)
            {
                Console.WriteLine($"FAIL [Pump#12b]: Enabled diagnostics mismatch (count={sum.SampleCount}, singleMax={singleSum.Max}).");
                return 85;
            }
        }

        Console.WriteLine("CoopPacketPump 12/12 deterministic behavioral tests: OK");
        return 0;
    }

    public class MockTerminalInventoryProxy : DispatchProxy
    {
        public bool ShouldThrow { get; set; }

        private static async Keen.VRage.Library.Threading.Task<(Keen.Game2.Simulation.WorldObjects.Items.ItemTransferResult Reason, Keen.VRage.Library.Mathematics.FixedPoint Amount, Keen.VRage.Library.Mathematics.FixedPoint Total)> RunTransferAsync(bool shouldThrow)
        {
            if (shouldThrow)
                throw new InvalidOperationException("Simulated NetworkStoryRemoteFaultException");

            return (default, Keen.VRage.Library.Mathematics.FixedPoint.One, Keen.VRage.Library.Mathematics.FixedPoint.One);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "TransferAsync")
            {
                return RunTransferAsync(ShouldThrow);
            }
            return null;
        }
    }

    public class MockDestroyHandlerProxy : DispatchProxy
    {
        public enum RunMode { Success, SyncThrow, AsyncFault }
        public RunMode Mode { get; set; }
        public int Calls { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "DestroyObjectsAsync")
            {
                Calls++;
                if (Mode == RunMode.SyncThrow)
                    throw new InvalidOperationException("Simulated sync DestroyObjectsAsync failure");
                if (Mode == RunMode.AsyncFault)
                {
                    var tcs = Keen.VRage.Library.Threading.TaskCompletionSource.Create("verify_async_fault");
                    System.Threading.Tasks.Task.Run(async () =>
                    {
                        await System.Threading.Tasks.Task.Delay(10);
                        tcs.SetException(new InvalidOperationException("Simulated async DestroyObjectsAsync fault"));
                    });
                    return tcs.Task;
                }
                return default(Keen.VRage.Library.Threading.Task);
            }
            return targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }

    private sealed class DisposableHandshakeMockSession : IPeerToPeerSession
    {
        public bool IsDisposed { get; private set; }
        public int CloseCount { get; private set; }
        public int CloseAfterDisposeCount { get; private set; }
        public event Action<GameServiceUser>? ConnectionRequested { add { } remove { } }
        public event Action<GameServiceUser, ConnectionFailureReason>? PeerConnectionFailed { add { } remove { } }
        public bool SendMessage(GameServiceUser peer, ReadOnlySpan<byte> data, byte channel, MessageReliability reliability) => false;
        public bool TryReadNextMessage(byte channel, out IPeerToPeerSession.Message message) { message = default; return false; }
        public void DisposeMessage(nint messagePtr) { }
        public bool AcceptConnection(GameServiceUser peer) => false;
        public void CloseConnection(GameServiceUser peer)
        {
            CloseCount++;
            if (IsDisposed) CloseAfterDisposeCount++;
        }
        public void Dispose() => IsDisposed = true;
    }

    private sealed class WrappedIdentityMock
    {
        private readonly ulong _steamId;
        public WrappedIdentityMock(ulong steamId) => _steamId = steamId;
        public bool TryGetIdentity(GameServiceUser user, out SteamNetworkingIdentity id)
        {
            id = default;
            id.SetSteamID(new CSteamID(_steamId));
            return true;
        }
    }

    private sealed class StatCountingMockWrapper : IPeerToPeerSession
    {
        private readonly object _impl;
        public StatCountingMockWrapper(object inner) => _impl = inner;
        public event Action<GameServiceUser>? ConnectionRequested { add { } remove { } }
        public event Action<GameServiceUser, ConnectionFailureReason>? PeerConnectionFailed { add { } remove { } }
        public bool SendMessage(GameServiceUser peer, ReadOnlySpan<byte> data, byte channel, MessageReliability reliability) => false;
        public bool TryReadNextMessage(byte channel, out IPeerToPeerSession.Message message) { message = default; return false; }
        public void DisposeMessage(nint messagePtr) { }
        public bool AcceptConnection(GameServiceUser peer) => false;
        public void CloseConnection(GameServiceUser peer) { }
        public void Dispose() { }
    }

    private sealed class StubGameApp : IGameApp
    {
        public Keen.VRage.Library.Threading.Task LoadGameAsync(WorldLoadArgs args) => default;
        public Keen.VRage.Library.Threading.Task LoadDedicatedServerAsync(WorldLoadArgs args) => default;
        public Keen.VRage.Library.Threading.Task LoadNetworkClientAsync(GameSessionID sessionId) => default;
        public void Disconnect() { }
        public void Unload() { }
        public void ExitGame() { }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using SoftReferenceableAssets;
using UnityEngine;

namespace EpicLootProgressionFix
{
    internal static class DungeonInteriors
    {
        internal const string ResetKey = "epicloot_progression_interior_reset";
        internal const float InteriorHeight = 3000f;
        // Morkhalla's Malicious Ice, whose destruction starts the persistent Jotun invasion.
        private static readonly int InvasionTrigger = "BlackIce_Start".GetStableHashCode();
        internal static readonly AccessTools.FieldRef<ZoneSystem, Dictionary<Vector2s, ZoneSystem.LocationInstance>> Locations =
            AccessTools.FieldRefAccess<ZoneSystem, Dictionary<Vector2s, ZoneSystem.LocationInstance>>("m_locationInstances");
        private static readonly AccessTools.FieldRef<ZoneSystem, HashSet<Vector2s>> GeneratedZones =
            AccessTools.FieldRefAccess<ZoneSystem, HashSet<Vector2s>>("m_generatedZones");
        private static readonly Func<ZoneSystem, ZoneSystem.ZoneLocation, int, Vector3, Quaternion, ZoneSystem.SpawnMode, List<GameObject>, bool, GameObject> Spawn =
            AccessTools.MethodDelegate<Func<ZoneSystem, ZoneSystem.ZoneLocation, int, Vector3, Quaternion, ZoneSystem.SpawnMode, List<GameObject>, bool, GameObject>>(
                AccessTools.Method(typeof(ZoneSystem), "SpawnLocation"));
        private static ManualLogSource logger;
        private static MethodInfo findEntry, entryForDistance, entryIsDue, captureConfig, rateFor;
        private static FieldInfo entryEnabled, entryGroup, entrySeconds;
        private static FieldInfo worldReady;
        private static MonoBehaviour runner;
        private static bool running;
        private static float nextSweep;
        private static Func<Vector2s, int, ZDO> findProxy;
        private static Action<Vector2s, List<ZDO>> findObjects;
        private static Action<ZDO> destroy;
        private static Operation operation;
        private static readonly HashSet<Vector2s> occupied = new HashSet<Vector2s>();
        private static readonly HashSet<Vector2s> failed = new HashSet<Vector2s>();
        private static readonly Dictionary<Vector2s, Bounds> interiors = new Dictionary<Vector2s, Bounds>();
        private static readonly Dictionary<Vector2s, ZDOID> interiorProxies = new Dictionary<Vector2s, ZDOID>();
        private static readonly Dictionary<ZDOID, Vector2s> playerDungeons = new Dictionary<ZDOID, Vector2s>();
        // Each location's entrance record, found once by a sector scan: it never moves, and is looked up again only once gone.
        private static readonly Dictionary<Vector2s, ZDOID> entrances = new Dictionary<Vector2s, ZDOID>();
        // A player inside no configured dungeon, such as a boss room, is looked for again a few times a second, not every frame.
        private const float EntryRecheck = .25f;
        private static readonly Dictionary<ZDOID, float> entryRecheck = new Dictionary<ZDOID, float>();
        private static List<KeyValuePair<Vector2s, ZoneSystem.LocationInstance>> sweepBuffer;
        // What locating an interior needs from a location's or room's prefab, taken once per server run. Loading a prefab
        // stops the server for up to half a second, so an entry check loads missing ones in the background and decides
        // once they are in, with the time it first saw the player.
        private static readonly Dictionary<int, LocationShape> locationShapes = new Dictionary<int, LocationShape>();
        private static readonly Dictionary<int, RoomShape> roomShapes = new Dictionary<int, RoomShape>();
        private static readonly Dictionary<int, SoftReference<GameObject>> loadingLocations = new Dictionary<int, SoftReference<GameObject>>();
        private static readonly Dictionary<int, SoftReference<GameObject>> loadingRooms = new Dictionary<int, SoftReference<GameObject>>();
        private static readonly Dictionary<ZDOID, long> entrySeen = new Dictionary<ZDOID, long>();
        // A regeneration loads its location and every room its dungeon could use. A reset due within PreloadSeconds holds them,
        // loaded in the background, so the sweep regenerates on the same pass as before without stopping the server to load.
        private const long PreloadSeconds = 60;
        private static readonly Dictionary<Vector2s, List<SoftReference<GameObject>>> rebuildAssets = new Dictionary<Vector2s, List<SoftReference<GameObject>>>();
        private static readonly int RoomData = "roomData".GetStableHashCode();
        private static readonly int ResetHash = ResetKey.GetStableHashCode();
        private static readonly int OwnerHash = "SLS_LOC_OWNER".GetStableHashCode();
        private static readonly int CreatorHash = "creator".GetStableHashCode();
        private static readonly int ZoneControl = "_ZoneCtrl".GetStableHashCode();
        private static readonly int TerrainCompiler = "_TerrainCompiler".GetStableHashCode();
        // Surface sites, such as Charred fortresses, have no interior: the whole site above ground is rebuilt.
        private static readonly Dictionary<Vector2s, float> heldUntil = new Dictionary<Vector2s, float>();
        private static readonly Dictionary<ZDOID, float> surfaceRecheck = new Dictionary<ZDOID, float>();
        // Whether a location type is a configured surface site, decided again on every sweep so a configuration change applies.
        private static readonly Dictionary<int, bool> surfaceTypes = new Dictionary<int, bool>();
        private static HashSet<int> baseBlockers;
        // A held site's player base is looked for again once a minute, not on every sweep.
        private const float HeldRecheck = 60f;
        // Zones beyond a player's simulation distance that still count as near: the game's ghost zones around that distance,
        // and the zones the site itself spans.
        private const int NearMargin = 2;
        private static bool creatingProxy;
        private static ZDO createdProxy;

        private sealed class LocationShape
        {
            internal bool Generator, Custom, Surface;
            internal int GeneratorPrefab;
            internal Room.Theme Themes;
            internal Vector3 GeneratorLocal, GeneratorOriginal, InteriorOffset, ZoneSize;
            internal Vector3[] Views;
            internal int[] ViewPrefabs;
            // A surface site's farthest network object from its centre, across every random variant.
            internal float Reach;
        }

        private sealed class RoomShape
        {
            internal Vector3 Half;
            internal Vector3[] Points;
        }

        private sealed class Operation
        {
            internal Vector2s Zone;
            internal Vector3 Entrance;
            internal bool Surface;
            internal readonly List<ZDO> Created = new List<ZDO>();
            internal readonly List<ZNetView> Views = new List<ZNetView>();
        }

        internal static bool Enabled => StarLevelSystem.Installed && Plugin.DungeonInteriorResets.Value;
        internal static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        internal static void Initialize(IntegrationPatches harmony, ManualLogSource log, MonoBehaviour host)
        {
            logger = log;
            runner = host;
            if (!StarLevelSystem.Installed) return;
            var assembly = StarLevelSystem.Assembly;
            var data = assembly.GetType("StarLevelSystem.Data.LocationResetData", true);
            var entry = data.GetNestedType("ResolvedResetEntry", BindingFlags.Public | BindingFlags.NonPublic);
            var targets = assembly.GetType("StarLevelSystem.modules.LocationReset.ResetTargets", true);
            worldReady = AccessTools.Field(assembly.GetType("StarLevelSystem.modules.LocationReset.LocationResetControl", true), "Ready");
            findEntry = AccessTools.Method(data, "TryGetLocationEntry");
            entryForDistance = AccessTools.Method(entry, "ForDistance");
            entryIsDue = AccessTools.Method(entry, "IsDue");
            entryEnabled = AccessTools.Field(entry, "Enabled");
            entryGroup = AccessTools.Field(entry, "GroupName");
            entrySeconds = AccessTools.Field(entry, "ResetSeconds");
            captureConfig = AccessTools.Method(assembly.GetType("StarLevelSystem.modules.LocationReset.LocationResetConfigSnapshot", true), "Capture");
            rateFor = AccessTools.Method(assembly.GetType("StarLevelSystem.modules.LocationReset.ZoneRates", true), "MultiplierFor");
            findProxy = AccessTools.MethodDelegate<Func<Vector2s, int, ZDO>>(AccessTools.Method(targets, "FindLocationProxy", new[] { typeof(Vector2s), typeof(int) }));
            findObjects = AccessTools.MethodDelegate<Action<Vector2s, List<ZDO>>>(AccessTools.Method(assembly.GetType("StarLevelSystem.modules.LocationReset.ZoneObjects", true), "FindObjects"));
            destroy = AccessTools.MethodDelegate<Action<ZDO>>(AccessTools.Method(targets, "DestroyZdo"));
            if (findEntry == null || entryForDistance == null || entryIsDue == null || entryEnabled == null || entryGroup == null || entrySeconds == null || captureConfig == null || rateFor == null || worldReady == null)
                throw new InvalidOperationException("StarLevelSystem's dungeon reset configuration changed.");
            harmony.Patch(AccessTools.Method(typeof(ZoneSystem), "SpawnLocation"), transpiler: new HarmonyMethod(typeof(DungeonInteriors), nameof(FilterExteriorSpawns)));
            harmony.Patch(AccessTools.Method(typeof(ZoneSystem), "CreateLocationProxy"), prefix: new HarmonyMethod(typeof(DungeonInteriors), nameof(KeepEntrance)));
            harmony.Patch(AccessTools.Method(typeof(ZoneSystem), "CreateLocationProxy"), prefix: new HarmonyMethod(typeof(DungeonInteriors), nameof(NoteProxy)),
                postfix: new HarmonyMethod(typeof(DungeonInteriors), nameof(StampProxy)));
            harmony.Patch(AccessTools.Method(typeof(ZDOMan), "CreateNewZDO", new[] { typeof(Vector3), typeof(int) }), postfix: new HarmonyMethod(typeof(DungeonInteriors), nameof(RecordCreated)));
            harmony.Patch(AccessTools.Method(typeof(ZNetView), "Awake"), postfix: new HarmonyMethod(typeof(DungeonInteriors), nameof(RecordView)));
            harmony.Patch(AccessTools.Method(typeof(ZNet), "Shutdown"), postfix: new HarmonyMethod(typeof(DungeonInteriors), nameof(ClearWorld)));
        }

        internal static void Tick()
        {
            if (!Enabled || worldReady == null || ZNet.instance == null || !ZNet.instance.IsServer() || !(bool)worldReady.GetValue(null) || ZoneSystem.instance == null || ZDOMan.instance == null) return;
            var host = Player.m_localPlayer;
            if (host != null) TrackEntry(host.GetZDOID(), host.transform.position);
            foreach (var peer in ZNet.instance.GetPeers())
            {
                if (!peer.IsReady()) continue;
                var character = ZDOMan.instance.GetZDO(peer.m_characterID);
                if (character != null) TrackEntry(peer.m_characterID, character.GetPosition());
            }
            if (running || Time.realtimeSinceStartup < nextSweep) return;
            nextSweep = Time.realtimeSinceStartup + 1f;
            runner.StartCoroutine(Run());
        }

        private static object ConfiguredEntry(ZoneSystem.LocationInstance instance)
        {
            if (instance.m_location == null) return null;
            var arguments = new object[] { instance.m_location.Hash, null };
            if (!(bool)findEntry.Invoke(null, arguments)) return null;
            var entry = entryForDistance.Invoke(arguments[1], new object[] { Utils.DistanceXZ(Vector3.zero, instance.m_position) });
            return (bool)entryEnabled.GetValue(entry) && (string)entryGroup.GetValue(entry) == "Dungeons" ? entry : null;
        }

        // A connected character's native replicated position proves arrival. A reserved teleport
        // destination or a custom occupancy report does not start the timer.
        private static void TrackEntry(ZDOID player, Vector3 position)
        {
            bool finite = !float.IsNaN(position.y) && !float.IsInfinity(position.y) && !float.IsNaN(position.x) && !float.IsInfinity(position.x) && !float.IsNaN(position.z) && !float.IsInfinity(position.z);
            if (!(position.y > InteriorHeight) || !finite)
            {
                playerDungeons.Remove(player); entrySeen.Remove(player); entryRecheck.Remove(player);
                if (finite) TrackSurfaceEntry(player, position);
                return;
            }
            if (playerDungeons.TryGetValue(player, out var known) && Inside(position, known) && interiorProxies.TryGetValue(known, out var identity))
            {
                var entrance = ZDOMan.instance.GetZDO(identity);
                // The same visit cannot arm a fresh cycle while an exit's native position update is pending.
                if (entrance != null) return;
            }
            playerDungeons.Remove(player);
            if (entryRecheck.TryGetValue(player, out float recheck) && Time.realtimeSinceStartup < recheck) return;
            var center = ZoneSystem.GetZone(position);
            ZDO closest = null;
            Vector2s dungeon = default;
            float distance = float.MaxValue;
            bool loading = false;
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++)
                {
                    var zone = new Vector2s(center.x + x, center.y + z);
                    if (failed.Contains(zone) || !GeneratedZones(ZoneSystem.instance).Contains(zone) || !Locations(ZoneSystem.instance).TryGetValue(zone, out var instance) || ConfiguredEntry(instance) == null) continue;
                    var proxy = Entrance(zone, instance.m_location.Hash);
                    if (proxy == null) continue;
                    try
                    {
                        if (!InteriorLoaded(zone, proxy, instance.m_location)) { loading = true; continue; }
                        LocateInterior(zone, proxy, instance.m_location);
                    }
                    catch (Exception error)
                    {
                        failed.Add(zone);
                        logger.LogError($"Dungeon entry {instance.m_location.m_prefabName} at {zone.x},{zone.y} failed; automatic checks paused until the world reloads: {error.GetBaseException()}");
                        continue;
                    }
                    if (!Inside(position, zone)) continue;
                    var offset = proxy.GetPosition() - position;
                    float squared = offset.x * offset.x + offset.z * offset.z;
                    if (squared >= distance) continue;
                    closest = proxy; dungeon = zone; distance = squared;
                }
            if (loading)
            {
                if (!entrySeen.ContainsKey(player)) entrySeen[player] = Now;
                return;
            }
            long seen = entrySeen.TryGetValue(player, out long first) ? first : Now;
            entrySeen.Remove(player);
            if (closest == null) { entryRecheck[player] = Time.realtimeSinceStartup + EntryRecheck; return; }
            entryRecheck.Remove(player);
            DungeonResetTimers.Start(closest, seen);
            playerDungeons[player] = dungeon;
        }

        // Stepping onto a configured surface site, within its footprint, starts its week. Checked a few times a second per player.
        private static void TrackSurfaceEntry(ZDOID player, Vector3 position)
        {
            if (surfaceRecheck.TryGetValue(player, out float recheck) && Time.realtimeSinceStartup < recheck) return;
            surfaceRecheck[player] = Time.realtimeSinceStartup + EntryRecheck;
            var center = ZoneSystem.GetZone(position);
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++)
                {
                    var zone = new Vector2s(center.x + x, center.y + z);
                    if (failed.Contains(zone) || !GeneratedZones(ZoneSystem.instance).Contains(zone) || !Locations(ZoneSystem.instance).TryGetValue(zone, out var instance) ||
                        instance.m_location == null || Utils.DistanceXZ(position, instance.m_position) > instance.m_location.m_exteriorRadius + 64f) continue;
                    if (ConfiguredEntry(instance) == null) continue;
                    var location = instance.m_location;
                    // The prefab loads in the background; the next check after it is in decides.
                    if (!Loaded(location.Hash, location.m_prefab, locationShapes, loadingLocations, TakeLocation) || !locationShapes[location.Hash].Surface) continue;
                    var proxy = Entrance(zone, location.Hash);
                    if (proxy == null || !InFootprint(position, proxy.GetPosition(), Footprint(location, locationShapes[location.Hash]))) continue;
                    DungeonResetTimers.Start(proxy, Now);
                }
        }

        // A surface site's footprint reaches its own exterior radius, or its farthest object if that lies beyond.
        private static float Footprint(ZoneSystem.ZoneLocation location, LocationShape shape) => Mathf.Max(location.m_exteriorRadius, shape.Reach + 1f);
        private static bool InFootprint(Vector3 position, Vector3 center, float radius) => position.y <= InteriorHeight && Utils.DistanceXZ(position, center) <= radius;

        // Only a configured site never rebuilt here, from before this support, is due without an entry. New sites are stamped when placed.
        private static bool SurfaceType(ZoneSystem.LocationInstance instance)
        {
            int hash = instance.m_location.Hash;
            if (surfaceTypes.TryGetValue(hash, out bool known)) return known;
            if (ConfiguredEntry(instance) == null) return surfaceTypes[hash] = false;
            if (!Loaded(hash, instance.m_location.m_prefab, locationShapes, loadingLocations, TakeLocation)) return false;
            return surfaceTypes[hash] = locationShapes[hash].Surface;
        }

        private static ZDO Entrance(Vector2s zone, int location)
        {
            if (entrances.TryGetValue(zone, out var known) && ZDOMan.instance.GetZDO(known) is ZDO cached && cached.IsValid() && cached.GetInt(ZDOVars.s_location) == location)
                return cached;
            var found = findProxy(zone, location);
            if (found != null) entrances[zone] = found.m_uid;
            else entrances.Remove(zone);
            return found;
        }

        private static IEnumerator Run()
        {
            running = true;
            try
            {
                var sweep = Sweep();
                while (sweep.MoveNext()) yield return sweep.Current;
            }
            finally { running = false; }
        }

        private static IEnumerator Sweep()
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer() || ZoneSystem.instance == null || ZDOMan.instance == null) yield break;
            var config = captureConfig.Invoke(null, null);
            surfaceTypes.Clear();
            // The world's locations are copied into a list kept between sweeps instead of a new array each second.
            var snapshot = sweepBuffer ?? new List<KeyValuePair<Vector2s, ZoneSystem.LocationInstance>>();
            sweepBuffer = null;
            try
            {
                foreach (var pair in Locations(ZoneSystem.instance)) snapshot.Add(pair);
                float slice = Time.realtimeSinceStartup;
                foreach (var pair in snapshot)
                {
                    if (!GeneratedZones(ZoneSystem.instance).Contains(pair.Key) || failed.Contains(pair.Key)) continue;
                    try { Regenerate(pair.Key, config, true); }
                    catch (Exception error)
                    {
                        failed.Add(pair.Key);
                        logger.LogError($"Interior reset {pair.Value.m_location?.m_prefabName} at {pair.Key.x},{pair.Key.y} failed; automatic retries paused until the world reloads: {error.GetBaseException()}");
                    }
                    if (Time.realtimeSinceStartup - slice >= 0.004f)
                    {
                        yield return null;
                        slice = Time.realtimeSinceStartup;
                    }
                }
            }
            finally
            {
                snapshot.Clear();
                sweepBuffer = snapshot;
            }
        }

        internal static string Reset(Vector2s zone, object config = null) => Regenerate(zone, config, false);

        // The sweep's regenerations load their assets in the background; a reset asked for directly loads them at once.
        private static string Regenerate(Vector2s zone, object config, bool background)
        {
            if (!Enabled || ZNet.instance == null || !ZNet.instance.IsServer()) return "disabled";
            if (!Locations(ZoneSystem.instance).TryGetValue(zone, out var instance) || instance.m_location == null) return "no location";
            var proxy = Entrance(zone, instance.m_location.Hash);
            // Almost no location has an armed timer: the sweep passes those on the timer alone, before the configuration, apart
            // from surface sites never rebuilt here.
            if (background && (proxy == null || DungeonResetTimers.Read(proxy) <= 0 && (proxy.GetLong(ResetHash) != 0 || !SurfaceType(instance)))) return "not entered";
            object entry = ConfiguredEntry(instance);
            if (entry == null) return "not a configured dungeon";
            if (proxy == null) return "no entrance";
            var shape = ShapeOf(instance.m_location, background);
            if (shape == null) return "loading";
            if (shape.Surface) return RegenerateSurface(zone, proxy, instance.m_location, shape, entry, config, background);
            long previous = DungeonResetTimers.Read(proxy);
            if (previous <= 0) return "not entered";
            config = config ?? captureConfig.Invoke(null, null);
            float rate = (float)rateFor.Invoke(null, new[] { (object)zone, config });
            if (!(bool)entryIsDue.Invoke(entry, new object[] { previous, Now, rate }))
            {
                if (!background || !(bool)entryIsDue.Invoke(entry, new object[] { previous, Now + PreloadSeconds, rate })) ReleaseRebuild(zone);
                else if (InteriorLoaded(zone, proxy, instance.m_location))
                {
                    LocateInterior(zone, proxy, instance.m_location);
                    RebuildLoaded(zone, instance.m_location);
                }
                return "not due";
            }
            if (background && !InteriorLoaded(zone, proxy, instance.m_location)) return "loading";
            LocateInterior(zone, proxy, instance.m_location);
            if (DungeonOccupancy.ContainsPlayer(zone))
            {
                ReleaseRebuild(zone);
                if (occupied.Add(zone)) logger.LogInfo($"Interior reset {instance.m_location.m_prefabName} at {zone.x},{zone.y} is due; waiting for its occupants to leave.");
                return "occupied";
            }
            occupied.Remove(zone);
            if (background && !RebuildLoaded(zone, instance.m_location)) return "loading";
            int restored;
            try { restored = Rebuild(zone, proxy, instance.m_location); }
            finally { ReleaseRebuild(zone); }
            proxy.SetOwner(ZDOMan.GetSessionID());
            proxy.Set(ResetKey, Now);
            proxy.Set("SLS_LOC_RESET", proxy.GetLong(ResetKey));
            proxy.Set(DungeonResetTimers.TimerKey, 0L);
            failed.Remove(zone);
            logger.LogInfo($"Interior reset {instance.m_location.m_prefabName} at {zone.x},{zone.y}: restored {restored} objects; exterior preserved.");
            return "reset";
        }

        private static LocationShape ShapeOf(ZoneSystem.ZoneLocation location, bool background)
        {
            if (!background) return Shape(location.Hash, location.m_prefab, locationShapes, TakeLocation);
            return Loaded(location.Hash, location.m_prefab, locationShapes, loadingLocations, TakeLocation) ? locationShapes[location.Hash] : null;
        }

        // A surface site resets a week after its first entry, or once if it was never rebuilt here, while no player is near enough
        // to have it loaded and no player's crafting station, bed, campfire or hearth stands in it. A reset removes everything
        // inside except players, graves and tames, puts the site back as generated and levels the ground players changed inside it.
        private static string RegenerateSurface(Vector2s zone, ZDO proxy, ZoneSystem.ZoneLocation location, LocationShape shape, object entry, object config, bool background)
        {
            long previous = DungeonResetTimers.Read(proxy);
            bool first = proxy.GetLong(ResetHash) == 0;
            if (previous <= 0 && !first) return "not entered";
            config = config ?? captureConfig.Invoke(null, null);
            float rate = (float)rateFor.Invoke(null, new[] { (object)zone, config });
            bool due = first ? rate > 0 : (bool)entryIsDue.Invoke(entry, new object[] { previous, Now, rate });
            if (!due)
            {
                if (!background || !(bool)entryIsDue.Invoke(entry, new object[] { previous, Now + PreloadSeconds, rate })) ReleaseRebuild(zone);
                else RebuildLoaded(zone, location);
                return "not due";
            }
            if (DungeonOccupancy.PlayerNear(zone, NearMargin))
            {
                ReleaseRebuild(zone);
                if (occupied.Add(zone)) logger.LogInfo($"Surface reset {location.m_prefabName} at {zone.x},{zone.y} is due; waiting until no player is nearby.");
                return "occupied";
            }
            occupied.Remove(zone);
            if (background && heldUntil.TryGetValue(zone, out float until) && Time.realtimeSinceStartup < until) return "held";
            var center = proxy.GetPosition();
            float radius = Footprint(location, shape);
            var blocker = PlayerBase(zone, center, radius);
            if (blocker != null)
            {
                ReleaseRebuild(zone);
                if (!heldUntil.ContainsKey(zone))
                    logger.LogInfo($"Surface reset {location.m_prefabName} at {zone.x},{zone.y} is due; held while a player's {ZNetScene.instance.GetPrefab(blocker.GetPrefab())?.name} stands inside at {blocker.GetPosition()}.");
                heldUntil[zone] = Time.realtimeSinceStartup + HeldRecheck;
                return "held";
            }
            heldUntil.Remove(zone);
            if (background && !RebuildLoaded(zone, location)) return "loading";
            int restored, removed, terrain;
            try { restored = RebuildSurface(zone, proxy, location, shape, radius, out removed, out terrain); }
            finally { ReleaseRebuild(zone); }
            proxy.SetOwner(ZDOMan.GetSessionID());
            proxy.Set(ResetKey, Now);
            proxy.Set("SLS_LOC_RESET", proxy.GetLong(ResetKey));
            proxy.Set(DungeonResetTimers.TimerKey, 0L);
            failed.Remove(zone);
            logger.LogInfo($"Surface reset {location.m_prefabName} at {zone.x},{zone.y}: removed {removed} objects, levelled {terrain} terrain points and restored {restored} objects" +
                (first ? ", its first reset." : "."));
            return "reset";
        }

        // A player-built crafting station, bed, campfire or hearth inside a surface site holds its reset.
        private static ZDO PlayerBase(Vector2s zone, Vector3 center, float radius)
        {
            var blockers = BaseBlockers();
            var nearby = new List<ZDO>();
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++) findObjects(new Vector2s(zone.x + x, zone.y + z), nearby);
            return nearby.FirstOrDefault(value => value != null && value.IsValid() && blockers.Contains(value.GetPrefab()) && value.GetLong(CreatorHash) != 0 &&
                InFootprint(value.GetPosition(), center, radius));
        }

        // Every buildable bed and crafting station and the campfires and hearth by the names players see. The enchanting table,
        // braziers, torches and station upgrades don't count.
        private static readonly HashSet<string> CampfireNames = new HashSet<string> { "$piece_firepit", "$piece_hearth", "$piece_bonfire", "$piece_firepit_iron" };
        internal static HashSet<int> BaseBlockers()
        {
            if (baseBlockers != null) return baseBlockers;
            var found = new HashSet<int>();
            foreach (var prefab in ZNetScene.instance.m_prefabs)
            {
                var piece = prefab != null ? prefab.GetComponent<Piece>() : null;
                if (piece == null) continue;
                if (prefab.GetComponent<EpicLoot_UnityLib.EnchantingTable>() == null && (prefab.GetComponent<Bed>() != null || prefab.GetComponent<CraftingStation>() != null ||
                    prefab.GetComponent<Fireplace>() != null && CampfireNames.Contains(piece.m_name)))
                    found.Add(prefab.name.GetStableHashCode());
            }
            return baseBlockers = found;
        }

        // The game's generator loads every enabled room of its dungeon's themes.
        private static bool RebuildLoaded(Vector2s zone, ZoneSystem.ZoneLocation location)
        {
            if (!rebuildAssets.TryGetValue(zone, out var held))
            {
                var shape = locationShapes[location.Hash];
                held = new List<SoftReference<GameObject>> { location.m_prefab };
                if (shape.Generator) held.AddRange(DungeonDB.GetRooms().Where(room => (room.m_theme & shape.Themes) != 0 && room.m_enabled).Select(room => room.m_prefab));
                foreach (var asset in held) asset.LoadAsync();
                rebuildAssets[zone] = held;
            }
            return held.All(asset => asset.IsLoaded);
        }

        private static void ReleaseRebuild(Vector2s zone)
        {
            if (!rebuildAssets.TryGetValue(zone, out var held)) return;
            foreach (var asset in held) asset.Release();
            rebuildAssets.Remove(zone);
        }

        internal static bool Inside(Vector3 position, Vector2s zone) => position.y > InteriorHeight &&
            (interiors.TryGetValue(zone, out var bounds) ? bounds.Contains(position) : ZoneSystem.GetZone(position).Equals(zone));

        // Vanilla places locations at 22.5-degree yaw steps. Saved entrance angles can lose half a degree
        // (225 becomes 224.5); recover the selected yaw without changing the existing entrance or relaxing the room check.
        private static Quaternion RegenerationRotation(ZDO proxy)
        {
            var angles = proxy.GetRotation().eulerAngles;
            angles.y = Mathf.Round(angles.y / 22.5f) * 22.5f;
            return Quaternion.Euler(angles);
        }

        internal static void LocateInterior(Vector2s zone, ZDO proxy, ZoneSystem.ZoneLocation location)
        {
            if (interiorProxies.TryGetValue(zone, out var known) && known == proxy.m_uid) return;
            var shape = Shape(location.Hash, location.m_prefab, locationShapes, TakeLocation);
            Bounds bounds;
            if (shape.Generator)
            {
                var position = GeneratorPosition(zone, proxy, shape);
                var center = ZoneSystem.GetZonePos(ZoneSystem.GetZone(position));
                center.y = position.y - (shape.Custom ? shape.GeneratorOriginal.y : 0);
                bounds = new Bounds(center, shape.ZoneSize);
                var record = FindGeneratorRecord(zone, position, shape) ?? throw new InvalidOperationException("The saved dungeon generator could not be located.");
                AddRoomBounds(ref bounds, record);
            }
            else
            {
                bounds = new Bounds(proxy.GetPosition() + Vector3.up * 5000, new Vector3(64, 500, 64));
                foreach (var local in shape.Views)
                {
                    Vector3 position = proxy.GetPosition() + RegenerationRotation(proxy) * local;
                    if (position.y > InteriorHeight) bounds.Encapsulate(position);
                }
            }
            bounds.Expand(4f);
            interiors[zone] = bounds;
            interiorProxies[zone] = proxy.m_uid;
        }

        // Whether LocateInterior can run without loading a prefab; starts loading the missing ones otherwise.
        private static bool InteriorLoaded(Vector2s zone, ZDO proxy, ZoneSystem.ZoneLocation location)
        {
            if (interiorProxies.TryGetValue(zone, out var known) && known == proxy.m_uid) return true;
            if (!Loaded(location.Hash, location.m_prefab, locationShapes, loadingLocations, TakeLocation)) return false;
            var shape = locationShapes[location.Hash];
            if (!shape.Generator) return true;
            var record = FindGeneratorRecord(zone, GeneratorPosition(zone, proxy, shape), shape);
            // LocateInterior reports a missing generator, room layout or room.
            if (record == null || !SavedRooms(record, out var bytes)) return true;
            bool loaded = true;
            using var reader = new BinaryReader(new MemoryStream(bytes));
            int count = reader.ReadInt32();
            for (int index = 0; index < count; index++)
            {
                int hash = reader.ReadInt32();
                Utils.ReadVector3(reader); Utils.ReadQuaternion(reader);
                var room = DungeonDB.instance.GetRoom(hash);
                if (room != null) loaded &= Loaded(hash, room.m_prefab, roomShapes, loadingRooms, TakeRoom);
            }
            return loaded;
        }

        private static T Shape<T>(int key, SoftReference<GameObject> asset, Dictionary<int, T> shapes, Func<GameObject, T> take)
        {
            if (shapes.TryGetValue(key, out var shape)) return shape;
            asset.Load();
            try { return shapes[key] = take(asset.Asset); }
            finally { asset.Release(); }
        }

        private static bool Loaded<T>(int key, SoftReference<GameObject> asset, Dictionary<int, T> shapes, Dictionary<int, SoftReference<GameObject>> loading, Func<GameObject, T> take)
        {
            bool started = loading.TryGetValue(key, out var pending);
            if (!started && shapes.ContainsKey(key)) return true;
            if (!started) { asset.LoadAsync(); loading[key] = pending = asset; }
            if (!pending.IsLoaded) return false;
            try { if (!shapes.ContainsKey(key)) shapes[key] = take(pending.Asset); }
            finally { pending.Release(); loading.Remove(key); }
            return true;
        }

        private static LocationShape TakeLocation(GameObject prefab)
        {
            var component = prefab.GetComponent<Location>();
            var generator = component.m_generator != null ? component.m_generator : prefab.GetComponentInChildren<DungeonGenerator>(true);
            if (generator == null)
            {
                var views = prefab.GetComponentsInChildren<ZNetView>(true);
                var local = views.Select(view => prefab.transform.InverseTransformPoint(view.transform.position)).ToArray();
                // Interior objects stand thousands of metres above their entrance; a site with none is rebuilt as a whole.
                bool surface = local.Length > 0 && local.All(point => point.y < 1000f);
                return new LocationShape { Views = local, Surface = surface,
                    ViewPrefabs = views.Select(view => Utils.GetPrefabName(view.gameObject).GetStableHashCode()).ToArray(),
                    Reach = local.Length == 0 ? 0 : local.Max(point => new Vector2(point.x, point.z).magnitude) };
            }
            bool custom = component.m_useCustomInteriorTransform && component.m_generator != null && component.m_interiorTransform != null;
            return new LocationShape { Generator = true, Custom = custom, GeneratorPrefab = generator.name.GetStableHashCode(), Themes = generator.m_themes,
                GeneratorLocal = prefab.transform.InverseTransformPoint(generator.transform.position), GeneratorOriginal = generator.transform.localPosition,
                InteriorOffset = custom ? component.m_interiorTransform.localPosition : Vector3.zero, ZoneSize = generator.m_zoneSize };
        }

        private static RoomShape TakeRoom(GameObject prefab) => new RoomShape {
            Half = (Vector3)prefab.GetComponent<Room>().m_size * .5f,
            Points = prefab.GetComponentsInChildren<ZNetView>(true).Select(view => view.transform.position)
                .Concat(prefab.GetComponentsInChildren<RoomConnection>(true).Select(connection => connection.transform.position))
                .Select(point => prefab.transform.InverseTransformPoint(point)).ToArray() };

        private static Vector3 GeneratorPosition(Vector2s zone, ZDO proxy, LocationShape shape)
        {
            if (!shape.Custom) return proxy.GetPosition() + RegenerationRotation(proxy) * shape.GeneratorLocal;
            var position = ZoneSystem.GetZonePos(zone) + shape.InteriorOffset + shape.GeneratorOriginal;
            position.y = proxy.GetPosition().y + shape.InteriorOffset.y;
            return position;
        }

        private static ZDO FindGeneratorRecord(Vector2s zone, Vector3 position, LocationShape shape)
        {
            var saved = new List<ZDO>();
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++) findObjects(new Vector2s(zone.x + x, zone.y + z), saved);
            return saved.FirstOrDefault(value => value.GetPrefab() == shape.GeneratorPrefab && Vector3.Distance(value.GetPosition(), position) < .1f);
        }

        // The saved room layout in the game's current format. A dungeon generated before the game had it keeps one record per
        // room, which the game still loads and leaves as it is; it is read in the current format's layout.
        private static bool SavedRooms(ZDO generator, out byte[] bytes)
        {
            if (generator.GetByteArray(RoomData, out bytes)) return true;
            if (!generator.GetInt(ZDOVars.s_rooms, out int count)) return false;
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(count);
                for (int index = 0; index < count; index++)
                {
                    string room = "room" + index;
                    writer.Write(generator.GetInt(room));
                    writer.Write(generator.GetVec3(room + "_pos", Vector3.zero));
                    writer.Write(generator.GetQuaternion(room + "_rot", Quaternion.identity));
                }
            }
            bytes = stream.ToArray();
            return true;
        }

        private static void AddRoomBounds(ref Bounds bounds, ZDO generator)
        {
            if (!SavedRooms(generator, out var bytes))
                throw new InvalidOperationException("The dungeon has no saved room layout.");
            using var reader = new BinaryReader(new MemoryStream(bytes));
            int count = reader.ReadInt32();
            for (int index = 0; index < count; index++)
            {
                int hash = reader.ReadInt32();
                var room = DungeonDB.instance.GetRoom(hash);
                Vector3 position = Utils.ReadVector3(reader);
                Quaternion rotation = Utils.ReadQuaternion(reader);
                if (room == null) throw new InvalidOperationException("The dungeon references a missing room.");
                var shape = Shape(hash, room.m_prefab, roomShapes, TakeRoom);
                for (int x = -1; x <= 1; x += 2)
                    for (int y = -1; y <= 1; y += 2)
                        for (int z = -1; z <= 1; z += 2) bounds.Encapsulate(position + rotation * Vector3.Scale(shape.Half, new Vector3(x, y, z)));
                foreach (var point in shape.Points) bounds.Encapsulate(position + rotation * point);
            }
        }

        private static List<ZDO> InteriorObjects(Vector2s zone)
        {
            var found = new List<ZDO>();
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++) findObjects(new Vector2s(zone.x + x, zone.y + z), found);
            long owner = OwnerKey(zone);
            return found.Where(value => value != null && value.IsValid() && (Inside(value.GetPosition(), zone) || DungeonFish.BelongsTo(value, zone)) &&
                (value.GetLong("SLS_LOC_OWNER", long.MinValue) == long.MinValue || value.GetLong("SLS_LOC_OWNER") == owner)).Distinct().ToList();
        }

        private static int Rebuild(Vector2s zone, ZDO proxy, ZoneSystem.ZoneLocation location)
        {
            if (operation != null) throw new InvalidOperationException("A dungeon rebuild is already running.");
            var old = InteriorObjects(zone);
            if (old.Count == 0) throw new InvalidOperationException("The dungeon has no saved interior; its entrance was left unchanged.");
            var ambiguousFish = new HashSet<int>(old.Where(value => DungeonFish.Ambiguous(value) && DungeonFish.IsFish(value)).Select(value => value.GetPrefab()));
            var keep = old.Where(value => Preserve(value) || ambiguousFish.Contains(value.GetPrefab()) || DungeonFish.Supplies(value, ambiguousFish)).ToList();
            var current = new Operation { Zone = zone, Entrance = proxy.GetPosition() };
            var ghosts = new List<GameObject>();
            var random = UnityEngine.Random.state;
            location.m_prefab.Load();
            var prefab = location.m_prefab.Asset;
            var originalPosition = prefab.transform.position;
            var originalRotation = prefab.transform.rotation;
            var component = prefab.GetComponent<Location>();
            var interior = component.m_interiorTransform;
            var generator = component.m_generator;
            var interiorPosition = interior != null ? interior.localPosition : Vector3.zero;
            var interiorRotation = interior != null ? interior.localRotation : Quaternion.identity;
            var generatorPosition = generator != null ? generator.transform.localPosition : Vector3.zero;
            bool committed = false;
            try
            {
                operation = current;
                int seed = WorldGenerator.instance.GetSeed() + zone.x * 4271 + zone.y * 9187;
                Spawn(ZoneSystem.instance, location, seed, current.Entrance, RegenerationRotation(proxy), ZoneSystem.SpawnMode.Ghost, ghosts, false);
                if (current.Created.Count == 0) throw new InvalidOperationException("Dungeon generation produced no interior.");
                var outside = current.Created.FirstOrDefault(zdo => !Inside(zdo.GetPosition(), zone));
                if (outside != null)
                    throw new InvalidOperationException($"Dungeon generation crossed its interior boundary: {ZNetScene.instance.GetPrefab(outside.GetPrefab())?.name} at {outside.GetPosition()}, bounds {interiors[zone]}.");
                VerifyRooms(old, current.Created);
                // Generation finishes before anything old is removed. Kept containers retain their exact ZDO and inventory, and
                // Morkhalla's invasion trigger stays exactly as saved: an intact one keeps its damage, a broken one stays gone.
                foreach (var fresh in current.Created.ToArray())
                {
                    bool preserved = DungeonFish.IsFish(fresh)
                        ? ambiguousFish.Contains(fresh.GetPrefab())
                        : DungeonFish.Supplies(fresh, ambiguousFish) || keep.Any(saved => saved.GetPrefab() == fresh.GetPrefab() && (saved.GetPosition() - fresh.GetPosition()).sqrMagnitude < 0.0025f);
                    if (fresh.GetPrefab() != InvasionTrigger && !preserved) continue;
                    destroy(fresh);
                    current.Created.Remove(fresh);
                }
                foreach (var previous in old) if (!keep.Contains(previous)) destroy(previous);
                committed = true;
                return current.Created.Count;
            }
            finally
            {
                operation = null;
                ZNetView.FinishGhostInit();
                foreach (var view in current.Views)
                {
                    if (view == null) continue;
                    view.ResetZDO();
                    UnityEngine.Object.DestroyImmediate(view.gameObject);
                }
                foreach (var ghost in ghosts) if (ghost != null) UnityEngine.Object.DestroyImmediate(ghost);
                if (!committed) foreach (var created in current.Created) if (created.IsValid()) destroy(created);
                prefab.transform.SetPositionAndRotation(originalPosition, originalRotation);
                if (interior != null) { interior.localPosition = interiorPosition; interior.localRotation = interiorRotation; }
                if (generator != null) generator.transform.localPosition = generatorPosition;
                foreach (var spawn in prefab.GetComponentsInChildren<RandomSpawn>(true)) spawn.Reset();
                foreach (var choice in prefab.GetComponentsInChildren<RandomObject>(true)) choice.Reset();
                location.m_prefab.Release();
                UnityEngine.Random.state = random;
            }
        }

        // Inside the footprint everything goes except players, graves, tames, the location's record, the zone records and the ground
        // and scenery the world generated, which is no player's and not the site's. The site's creatures go wherever they are.
        private static int RebuildSurface(Vector2s zone, ZDO proxy, ZoneSystem.ZoneLocation location, LocationShape shape, float radius, out int removed, out int terrain)
        {
            if (operation != null) throw new InvalidOperationException("A dungeon rebuild is already running.");
            var center = proxy.GetPosition();
            var rotation = RegenerationRotation(proxy);
            long owner = OwnerKey(zone);
            var nearby = new List<ZDO>();
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++) findObjects(new Vector2s(zone.x + x, zone.y + z), nearby);
            nearby = nearby.Where(value => value != null && value.IsValid()).Distinct().ToList();
            // Every object the site's prefab can place, across all random variants, by prefab and position.
            var slots = new HashSet<(int, int, int, int)>();
            for (int index = 0; index < shape.Views.Length; index++) slots.Add(Cell(shape.ViewPrefabs[index], center + rotation * shape.Views[index]));
            bool SiteObject(ZDO value) => value.GetLong(OwnerHash, long.MinValue) == owner || Near(slots, value.GetPrefab(), value.GetPosition());
            var doomed = new HashSet<ZDO>();
            var siteObjects = new HashSet<(int, int, int, int)>();
            foreach (var value in nearby)
            {
                if (value.m_uid == proxy.m_uid || value.GetPrefab() == ZoneControl || value.GetPrefab() == TerrainCompiler) continue;
                bool inside = InFootprint(value.GetPosition(), center, radius);
                var prefab = ZNetScene.instance.GetPrefab(value.GetPrefab());
                bool built = value.GetLong(CreatorHash) != 0;
                if (prefab == null)
                {
                    if (inside && !built)
                        throw new InvalidOperationException($"Object {value.m_uid} at {value.GetPosition()} has prefab hash {value.GetPrefab()}, which no installed mod registers; its site was left unchanged.");
                    if (inside) doomed.Add(value);
                    continue;
                }
                if (prefab.GetComponent<Player>() != null || prefab.GetComponent<TombStone>() != null || Tamed(value)) continue;
                bool creature = prefab.GetComponent<Character>() != null;
                bool site = SiteObject(value);
                if (inside && site) siteObjects.Add(Cell(value.GetPrefab(), value.GetPosition()));
                if (inside && (site || built || creature || prefab.GetComponent<ItemDrop>() != null || prefab.GetComponent<TerrainModifier>() != null) ||
                    creature && InFootprint(value.GetVec3(ZDOVars.s_spawnPoint, value.GetPosition()), center, radius))
                    doomed.Add(value);
            }
            // The creatures and ballistas the site's spawners keep track of, wherever they went.
            foreach (var spawner in doomed.ToArray())
            {
                if (spawner.GetConnectionType() != ZDOExtraData.ConnectionType.Spawned) continue;
                var spawned = ZDOMan.instance.GetZDO(spawner.GetConnectionZDOID(ZDOExtraData.ConnectionType.Spawned));
                if (spawned == null || !spawned.IsValid() || Tamed(spawned) || ZNetScene.instance.GetPrefab(spawned.GetPrefab()) is GameObject kind && kind.GetComponent<Player>() != null) continue;
                doomed.Add(spawned);
            }
            var current = new Operation { Zone = zone, Entrance = center, Surface = true };
            var ghosts = new List<GameObject>();
            var random = UnityEngine.Random.state;
            location.m_prefab.Load();
            var prefabAsset = location.m_prefab.Asset;
            var originalPosition = prefabAsset.transform.position;
            var originalRotation = prefabAsset.transform.rotation;
            bool committed = false;
            try
            {
                operation = current;
                int seed = WorldGenerator.instance.GetSeed() + zone.x * 4271 + zone.y * 9187;
                Spawn(ZoneSystem.instance, location, seed, center, rotation, ZoneSystem.SpawnMode.Ghost, ghosts, false);
                if (current.Created.Count == 0) throw new InvalidOperationException("Site generation produced nothing.");
                var outside = current.Created.FirstOrDefault(zdo => !InFootprint(zdo.GetPosition(), center, radius));
                if (outside != null)
                    throw new InvalidOperationException($"Site generation crossed its footprint: {ZNetScene.instance.GetPrefab(outside.GetPrefab())?.name} at {outside.GetPosition()}, radius {radius} around {center}.");
                // A wrong position or rotation would place a second site over the first: most of the fresh site must stand where the saved one does.
                int matched = current.Created.Count(zdo => Near(siteObjects, zdo.GetPrefab(), zdo.GetPosition()));
                if (matched * 2 < current.Created.Count)
                    throw new InvalidOperationException($"Only {matched} of {current.Created.Count} regenerated objects match the saved site; it was left unchanged.");
                foreach (var previous in doomed) destroy(previous);
                removed = doomed.Count;
                terrain = ResetTerrain(zone, center, radius);
                committed = true;
                return current.Created.Count;
            }
            finally
            {
                operation = null;
                ZNetView.FinishGhostInit();
                foreach (var view in current.Views)
                {
                    if (view == null) continue;
                    view.ResetZDO();
                    UnityEngine.Object.DestroyImmediate(view.gameObject);
                }
                foreach (var ghost in ghosts) if (ghost != null) UnityEngine.Object.DestroyImmediate(ghost);
                if (!committed) foreach (var created in current.Created) if (created.IsValid()) destroy(created);
                prefabAsset.transform.SetPositionAndRotation(originalPosition, originalRotation);
                foreach (var spawn in prefabAsset.GetComponentsInChildren<RandomSpawn>(true)) spawn.Reset();
                foreach (var choice in prefabAsset.GetComponentsInChildren<RandomObject>(true)) choice.Reset();
                location.m_prefab.Release();
                UnityEngine.Random.state = random;
            }
        }

        private static bool Tamed(ZDO value) => value.GetBool(ZDOVars.s_tamed) || value.GetFloat(ZDOVars.s_tameTimeLeft) > 0f;

        // Positions match within 5 cm: a 5 cm grid, searched with its neighbours.
        private static (int, int, int, int) Cell(int prefab, Vector3 position) =>
            (prefab, Mathf.RoundToInt(position.x * 20f), Mathf.RoundToInt(position.y * 20f), Mathf.RoundToInt(position.z * 20f));

        private static bool Near(HashSet<(int, int, int, int)> cells, int prefab, Vector3 position)
        {
            var (_, x, y, z) = Cell(prefab, position);
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    for (int dz = -1; dz <= 1; dz++)
                        if (cells.Contains((prefab, x + dx, y + dy, z + dz))) return true;
            return false;
        }

        // Ground players dug, raised or painted inside the footprint returns to the generated terrain. Each zone keeps its edits in its
        // terrain record; the record is rewritten as the game writes it, so it loads like any other edit.
        private static int ResetTerrain(Vector2s zone, Vector3 center, float radius)
        {
            int changed = 0;
            var records = new List<ZDO>();
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++) findObjects(new Vector2s(zone.x + x, zone.y + z), records);
            foreach (var record in records.Where(value => value != null && value.IsValid() && value.GetPrefab() == TerrainCompiler).Distinct())
            {
                var bytes = record.GetByteArray(ZDOVars.s_TCData);
                if (bytes == null) continue;
                var data = new ZPackage(Utils.Decompress(bytes));
                int version = data.ReadInt(), operations = data.ReadInt();
                var lastPoint = data.ReadVector3();
                float lastRadius = data.ReadSingle();
                int count = data.ReadInt();
                int pitch = Mathf.RoundToInt(Mathf.Sqrt(count));
                if (pitch * pitch != count || pitch < 2) throw new InvalidOperationException($"The terrain record at {record.GetPosition()} has an unexpected size, {count}.");
                int width = pitch - 1;
                var height = new bool[count];
                var level = new float[count];
                var smooth = new float[count];
                for (int index = 0; index < count; index++)
                {
                    height[index] = data.ReadBool();
                    if (height[index]) { level[index] = data.ReadSingle(); smooth[index] = data.ReadSingle(); }
                }
                int paintCount = data.ReadInt();
                var paint = new bool[paintCount];
                var colors = new Color[paintCount];
                for (int index = 0; index < paintCount; index++)
                {
                    paint[index] = data.ReadBool();
                    if (paint[index]) colors[index] = new Color(data.ReadSingle(), data.ReadSingle(), data.ReadSingle(), data.ReadSingle());
                }
                // The game's own vertex lookups: heights centre on the zone, paint on its mask, both 1 m apart in a 64 m zone.
                float scale = ZoneSystem.c_ZoneSize / width;
                var offset = center - record.GetPosition();
                int heightX = Mathf.FloorToInt(offset.x / scale + .5f) + width / 2, heightY = Mathf.FloorToInt(offset.z / scale + .5f) + width / 2;
                int maskX = Mathf.FloorToInt(offset.x / scale + .5f + (width + 1) / 2), maskY = Mathf.FloorToInt(offset.z / scale + .5f + (width + 1) / 2);
                float reach = radius / scale * (radius / scale);
                int before = changed;
                for (int row = 0; row < pitch; row++)
                    for (int column = 0; column < pitch; column++)
                    {
                        int index = row * pitch + column;
                        if (height[index] && (heightX - column) * (heightX - column) + (heightY - row) * (heightY - row) <= reach)
                        { height[index] = false; level[index] = 0; smooth[index] = 0; changed++; }
                        // A record from before the game's current paint layout keeps its paint; its heights still reset.
                        if (paintCount == count && paint[index] && (maskX - column) * (maskX - column) + (maskY - row) * (maskY - row) <= reach)
                        { paint[index] = false; changed++; }
                    }
                if (changed == before) continue;
                var package = new ZPackage();
                package.Write(version);
                package.Write(operations + 1);
                package.Write(center);
                package.Write(radius);
                package.Write(count);
                for (int index = 0; index < count; index++)
                {
                    package.Write(height[index]);
                    if (height[index]) { package.Write(level[index]); package.Write(smooth[index]); }
                }
                package.Write(paintCount);
                for (int index = 0; index < paintCount; index++)
                {
                    package.Write(paint[index]);
                    if (paint[index]) { package.Write(colors[index].r); package.Write(colors[index].g); package.Write(colors[index].b); package.Write(colors[index].a); }
                }
                record.SetOwner(ZDOMan.GetSessionID());
                record.Set(ZDOVars.s_TCData, Utils.Compress(package.GetArray()));
            }
            return changed;
        }

        private static bool Preserve(ZDO zdo)
        {
            var prefab = ZNetScene.instance.GetPrefab(zdo.GetPrefab());
            if (prefab == null)
                throw new InvalidOperationException($"Interior object {zdo.m_uid} at {zdo.GetPosition()} has prefab hash {zdo.GetPrefab()}, which no installed mod registers; its dungeon was left unchanged.");
            if (prefab.GetComponent<Fish>()) return DungeonFish.Preserve(zdo);
            if (prefab.GetComponent<Player>() != null || prefab.GetComponent<TombStone>() != null || prefab.GetComponent<ItemDrop>() != null ||
                zdo.GetPrefab() == InvasionTrigger) return true;
            // Original dungeon chests regenerate with fresh loot regardless of their current contents.
            return zdo.GetLong("creator") != 0 || zdo.GetBool("tamed");
        }

        private static void VerifyRooms(List<ZDO> old, List<ZDO> fresh)
        {
            foreach (var saved in old)
            {
                if (!SavedRooms(saved, out var before)) continue;
                var replacement = fresh.FirstOrDefault(zdo => zdo.GetPrefab() == saved.GetPrefab() && (zdo.GetPosition() - saved.GetPosition()).sqrMagnitude < 0.0025f);
                if (replacement == null || !replacement.GetByteArray(RoomData, out var after) || !SameRooms(before, after))
                    throw new InvalidOperationException("The regenerated room layout differs from the saved dungeon; the existing interior was retained.");
            }
        }

        internal static bool SameRooms(byte[] before, byte[] after)
        {
            using var first = new BinaryReader(new MemoryStream(before));
            using var second = new BinaryReader(new MemoryStream(after));
            int count = first.ReadInt32();
            if (count != second.ReadInt32()) return false;
            for (int i = 0; i < count; i++)
                if (first.ReadInt32() != second.ReadInt32() || Vector3.Distance(Utils.ReadVector3(first), Utils.ReadVector3(second)) > 0.01f || Quaternion.Angle(Utils.ReadQuaternion(first), Utils.ReadQuaternion(second)) > 0.01f) return false;
            return first.BaseStream.Position == before.Length && second.BaseStream.Position == after.Length;
        }

        private static IEnumerable<CodeInstruction> FilterExteriorSpawns(IEnumerable<CodeInstruction> instructions) =>
            Transpilers.CallInstead(instructions, x => x.Calls(AccessTools.PropertyGetter(typeof(GameObject), nameof(GameObject.activeSelf))),
                AccessTools.Method(typeof(DungeonInteriors), nameof(SpawnInteriorView)), 1,
                "Valheim's location spawn loop changed; expected one network-object filter.");

        private static bool SpawnInteriorView(GameObject prefab) => prefab.activeSelf && (operation == null || operation.Surface || prefab.transform.position.y + operation.Entrance.y > InteriorHeight);
        private static bool KeepEntrance() => operation == null;
        // A location placed from now on is stamped as reset when it is generated, so only sites from before surface resets get a first one.
        private static void NoteProxy() { creatingProxy = operation == null; createdProxy = null; }
        private static void StampProxy()
        {
            if (creatingProxy && createdProxy != null && createdProxy.IsValid() && createdProxy.GetLong(ResetHash) == 0) createdProxy.Set(ResetKey, Now);
            creatingProxy = false; createdProxy = null;
        }
        private static long OwnerKey(Vector2s zone) => unchecked((long)(((ulong)(uint)(int)zone.x << 32) | (uint)(int)zone.y));
        private static void RecordCreated(ZDO __result)
        {
            if (creatingProxy && __result != null && createdProxy == null) createdProxy = __result;
            if (operation == null || __result == null) return;
            __result.Set("SLS_LOC_OWNER", OwnerKey(operation.Zone));
            operation.Created.Add(__result);
        }
        private static void RecordView(ZNetView __instance) { if (operation != null && __instance.GetZDO() != null) operation.Views.Add(__instance); }
        private static void ClearWorld()
        {
            occupied.Clear(); failed.Clear(); interiors.Clear(); interiorProxies.Clear(); playerDungeons.Clear(); entrySeen.Clear(); entrances.Clear(); entryRecheck.Clear();
            heldUntil.Clear(); surfaceRecheck.Clear(); surfaceTypes.Clear(); baseBlockers = null; creatingProxy = false; createdProxy = null;
            running = false; nextSweep = 0; DungeonOccupancy.Clear();
            foreach (var pending in loadingLocations.Values.Concat(loadingRooms.Values).Concat(rebuildAssets.Values.SelectMany(held => held))) pending.Release();
            loadingLocations.Clear(); loadingRooms.Clear(); rebuildAssets.Clear();
        }
    }

    internal static class DungeonResetTimers
    {
        internal const string TimerKey = Plugin.Id + ".dungeon-entry-timer";
        // The sweep reads every location's timer each second.
        private static readonly int TimerHash = TimerKey.GetStableHashCode();

        internal static long Read(ZDO proxy) => proxy.GetLong(TimerHash);

        internal static void Start(ZDO proxy, long at)
        {
            if (Read(proxy) > 0) return;
            proxy.SetOwner(ZDOMan.GetSessionID());
            proxy.Set(TimerKey, at);
        }
    }
}

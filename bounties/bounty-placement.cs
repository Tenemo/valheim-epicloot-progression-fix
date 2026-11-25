using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BepInEx.Logging;
using EpicLoot.Adventure;
using EpicLoot.Adventure.Feature;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // EpicLoot places a new bounty or treasure chest by snapping a random point in the biome's distance band to the nearest
    // suitable cell of its world biome index. A lone patch beside a wide stretch of sea or other biomes collects every point
    // that lands in that stretch, and it keeps a new spot 200 m only from its own last spot in that biome, separately on each
    // player's game, so different players' bounties and treasure piled onto the same few spots. Choose evenly among the
    // band's suitable cells instead, at least Spacing from every open bounty and treasure chest in the world, which the
    // server reports. This picks only the circle's centre: EpicLoot's spawner still finds the chest's or target's ground spot
    // inside the circle when a player arrives. Bounties and treasure already placed keep their spots.
    internal static class BountyPlacement
    {
        internal static float Spacing => Plugin.BountySpacing.Value;
        private const float ReplySeconds = 10f;
        private const float IndexSeconds = 30f;
        private const int ChecksPerFrame = 64;
        private const int CellsPerFrame = 512;
        // When no cell is Spacing clear, a bounty or map goes to any suitable cell at least this share as clear as the clearest.
        private const float FallbackShare = 0.5f;
        // The campaign's scan takes about 100 ms in all, a few frames at this share without one long stall. Walking every world
        // object for each request still kept players waiting a third of a second on the server's frames, so a request is
        // answered from the last scan at once and starts the next one.
        private const long ScanMillisecondsPerFrame = 10;
        // How long a newly placed bounty's or map's spawner may take to reach the server, after which a scan sees it.
        private const float PlacedSeconds = 10f;
        private const string RequestRpc = Plugin.Id + ".bounty-spots";
        private const string ReplyRpc = Plugin.Id + ".bounty-spots-reply";
        private const string PlacedRpc = Plugin.Id + ".bounty-spot-placed";
        private static readonly int SpawnerPrefab = "EL_SpawnController".GetStableHashCode();
        private static readonly int ChestPrefab = "loot_chest_stone".GetStableHashCode();
        private static readonly int ChestBiomeKey = "TreasureMapChest.Biome".GetStableHashCode();
        private static readonly AccessTools.FieldRef<ZDOMan, List<ZDO>[]> Sectors =
            AccessTools.FieldRefAccess<ZDOMan, List<ZDO>[]>("m_objectsBySector");
        private static ZNet scanningWorld;
        private static List<Action<List<Vector2>>> waiting;
        // The objects the last scan found as open spots, read again for each reply, and the spots players placed since.
        private static ZNet knownWorld, placedWorld;
        private static List<KeyValuePair<ZDOID, ZDO>> known;
        private static readonly List<KeyValuePair<Vector2, float>> placed = new List<KeyValuePair<Vector2, float>>();
        private static readonly Dictionary<int, List<Vector2>> replies = new Dictionary<int, List<Vector2>>();
        private static int lastRequest;
        private static HashSet<int> creatures;
        private static ManualLogSource log;

        private delegate bool CandidateCheck(Heightmap.Biome biome, Vector2 candidate, float minRadius, float maxRadius, bool requireBand,
            bool requireZoneAgreement, ref int candidatesTried, out Vector3 point);
        private delegate void BandLookup(Heightmap.Biome biome, out float min, out float max);
        private static Action ensureBuilt;
        private static Func<object> indexState;
        private static Func<float> cellSize;
        private static Func<IDictionary> buckets;
        private static AccessTools.FieldRef<object, float[]> radii, eastings, northings;
        private static CandidateCheck check;
        private static BandLookup band;
        private static Func<Heightmap.Biome, AdventureSaveData, Action<bool, Vector3>, IEnumerator> epicLootSearch;
        private static Action<BountyInfo, Vector3, Vector3> spawn;
        private static Func<TreasureMapsAdventureFeature, Heightmap.Biome, Vector3, AdventureSaveData, bool> createTreasure;

        internal static void Initialize(IntegrationPatches harmony, ManualLogSource logger)
        {
            log = logger;
            var assembly = typeof(BountyInfo).Assembly;
            var index = assembly.GetType("EpicLoot.Adventure.WorldBiomeIndex", true);
            var cache = assembly.GetType("EpicLoot.Adventure.Feature.BountyLocationEarlyCache", true);
            var bucket = AccessTools.Inner(index, "BiomeBucket");
            var state = AccessTools.PropertyGetter(index, "State");
            var size = AccessTools.PropertyGetter(index, "CellSize");
            var all = AccessTools.Field(index, "Buckets");
            if (state == null || size == null || all == null || bucket == null)
                throw new InvalidOperationException("EpicLoot's world biome index changed.");
            indexState = () => state.Invoke(null, null);
            cellSize = () => (float)size.Invoke(null, null);
            buckets = () => (IDictionary)all.GetValue(null);
            radii = AccessTools.FieldRefAccess<float[]>(bucket, "Radius");
            eastings = AccessTools.FieldRefAccess<float[]>(bucket, "X");
            northings = AccessTools.FieldRefAccess<float[]>(bucket, "Z");
            ensureBuilt = AccessTools.MethodDelegate<Action>(AccessTools.Method(index, "EnsureBuilt"));
            check = AccessTools.MethodDelegate<CandidateCheck>(AccessTools.Method(index, "TryCandidate"));
            band = AccessTools.MethodDelegate<BandLookup>(AccessTools.Method(cache, "GetRadiusBand"));
            epicLootSearch = AccessTools.MethodDelegate<Func<Heightmap.Biome, AdventureSaveData, Action<bool, Vector3>, IEnumerator>>(
                AccessTools.Method(cache, "TryGetBiomePoint"));
            spawn = AccessTools.MethodDelegate<Action<BountyInfo, Vector3, Vector3>>(
                AccessTools.Method(typeof(BountiesAdventureFeature), "SpawnBountyInitilizer"));
            // Called through the method itself, so other patches on the purchase, such as the crafting-history check, still run.
            createTreasure = AccessTools.MethodDelegate<Func<TreasureMapsAdventureFeature, Heightmap.Biome, Vector3, AdventureSaveData, bool>>(
                AccessTools.Method(typeof(TreasureMapsAdventureFeature), "CreateTreasureSpawner"));
            harmony.Patch(AccessTools.Method(typeof(BountiesAdventureFeature), nameof(BountiesAdventureFeature.AcceptBounty)),
                prefix: new HarmonyMethod(typeof(BountyPlacement), nameof(Accept)));
            harmony.Patch(AccessTools.Method(typeof(TreasureMapsAdventureFeature), nameof(TreasureMapsAdventureFeature.SpawnTreasureChest)),
                prefix: new HarmonyMethod(typeof(BountyPlacement), nameof(BuyTreasure)));
            harmony.Patch(AccessTools.Method(typeof(ZNet), "OnNewConnection"), postfix: new HarmonyMethod(typeof(BountyPlacement), nameof(Register)));
        }

        private static bool Accept(Player player, BountyInfo bounty, Action<bool, Vector3> callback, ref IEnumerator __result)
        {
            __result = Place(player, bounty, callback);
            return false;
        }

        private static bool BuyTreasure(TreasureMapsAdventureFeature __instance, Heightmap.Biome biome, Player player, int price,
            Action<int, bool, Vector3> callback, ref IEnumerator __result)
        {
            __result = PlaceTreasure(__instance, biome, player, price, callback);
            return false;
        }

        // EpicLoot's SpawnTreasureChest with the spot chosen here and without its preparing message. Haldor takes the coins only
        // when the callback reports success.
        private static IEnumerator PlaceTreasure(TreasureMapsAdventureFeature feature, Heightmap.Biome biome, Player player, int price,
            Action<int, bool, Vector3> callback)
        {
            var saveData = player.GetAdventureSaveData();
            var spots = new List<Vector2>();
            yield return CollectSpots(saveData, spots, "treasure chest");
            bool found = false;
            var point = Vector3.zero;
            yield return Pick(biome, spots, "treasure chest", (success, chosen) => { found = success; point = chosen; });
            if (!found)
            {
                log.LogWarning($"No suitable {biome} spot in its band; EpicLoot places this treasure chest without keeping it clear of others.");
                yield return epicLootSearch(biome, saveData, (success, chosen) => { found = success; point = chosen; });
            }
            if (found && createTreasure(feature, biome, point, saveData))
            {
                ReportPlaced(point);
                callback?.Invoke(price, true, point);
            }
            else callback?.Invoke(0, false, Vector3.zero);
        }

        // EpicLoot's AcceptBounty with the spot chosen here and without its locating message. EpicLoot's own search still widens
        // an empty band or explains a failure.
        private static IEnumerator Place(Player player, BountyInfo bounty, Action<bool, Vector3> callback)
        {
            var saveData = player.GetAdventureSaveData();
            var spots = new List<Vector2>();
            yield return CollectSpots(saveData, spots, "bounty");
            bool found = false;
            var point = Vector3.zero;
            yield return Pick(bounty.Biome, spots, "bounty", (success, chosen) => { found = success; point = chosen; });
            if (!found)
            {
                log.LogWarning($"No suitable {bounty.Biome} spot in its band; EpicLoot places this bounty without keeping it clear of others.");
                yield return epicLootSearch(bounty.Biome, saveData, (success, chosen) => { found = success; point = chosen; });
            }
            if (found)
            {
                if (!saveData.AcceptedBounty(bounty, point, Vector3.zero))
                {
                    log.LogWarning($"Save data refused bounty {bounty.ID} ({bounty.Biome}, state={bounty.State}); nothing was spawned.");
                    callback?.Invoke(false, point);
                    yield break;
                }
                saveData.NumberOfTreasureMapsOrBountiesStarted++;
                player.SaveAdventureSaveData();
                spawn(bounty, point, Vector3.zero);
                ReportPlaced(point);
            }
            callback?.Invoke(found, point);
            var panel = found && StoreGui.IsVisible() ? MerchantPanel.Instance : null;
            if (panel) ShowAccepted(panel);
        }

        // The isolated test client sets true to compare with redrawing every list.
        internal static bool RedrawAll;

        // EpicLoot's callback redraws only the Available list, so the accepted bounty showed under Active only once the trader
        // was opened again. The Active list is redrawn too, and the shop lists, which an accept cannot change, lose their
        // selection as a redraw of every list would; redrawing them took 120-250 ms with a long bounty list.
        private static void ShowAccepted(MerchantPanel panel)
        {
            if (RedrawAll) { panel.RefreshAll(); return; }
            var currencies = panel.GetPlayerCurrencies();
            var failed = FailedPanels(panel);
            for (int index = 0; index < panel.Panels.Count; index++)
            {
                if (failed.Contains(index)) continue;
                var list = panel.Panels[index];
                try
                {
                    if (list is ClaimableBountiesListPanel) list.RefreshItems(currencies);
                    else if (!(list is AvailableBountiesListPanel)) list.ClearSelection();
                    list.RefreshButton(currencies);
                }
                catch (Exception error)
                {
                    failed.Add(index);
                    log.LogError($"Redrawing the trader's {list.GetType().Name} after an accept failed; it stays as it is until the trader is opened again.\n{error}");
                }
            }
        }

        private static readonly AccessTools.FieldRef<MerchantPanel, HashSet<int>> FailedPanels =
            AccessTools.FieldRefAccess<MerchantPanel, HashSet<int>>("_failedPanels");

        // This player's own open bounties and unfound treasure, which a slow reply cannot hide, then everyone's from the server.
        private static IEnumerator CollectSpots(AdventureSaveData saveData, List<Vector2> spots, string what)
        {
            foreach (var known in saveData.Bounties)
                if (known.State == BountyState.InProgress) spots.Add(Flat((Vector3)known.Position + (Vector3)known.MinimapCircleOffset));
            foreach (var map in saveData.TreasureMaps)
                if (map.State == TreasureMapState.Purchased) spots.Add(Flat((Vector3)map.Position + (Vector3)map.MinimapCircleOffset));
            if (ZNet.instance.IsServer())
            {
                bool received = false;
                RequestSpots(result => { spots.AddRange(result); received = true; });
                while (!received && ZNet.instance) yield return null;
                yield break;
            }
            var server = ZNet.instance.GetServerPeer();
            if (server == null)
            {
                log.LogWarning($"Not connected to a server; this {what} keeps clear of the player's own bounties and treasure only.");
                yield break;
            }
            int id = ++lastRequest;
            replies[id] = null;
            server.m_rpc.Invoke(RequestRpc, id);
            float deadline = Time.realtimeSinceStartup + ReplySeconds;
            while (replies[id] == null && Time.realtimeSinceStartup < deadline) yield return null;
            var reply = replies[id];
            replies.Remove(id);
            if (reply == null)
                log.LogWarning($"The server did not report open bounties and treasure within {ReplySeconds:0} seconds; this {what} keeps clear of the player's own only.");
            else spots.AddRange(reply);
        }

        // Evenly among the band's suitable cells at least Spacing from every spot, or failing that among the least crowded ones.
        // Reports no spot only when the band has no suitable cell at all.
        private static IEnumerator Pick(Heightmap.Biome biome, List<Vector2> spots, string what, Action<bool, Vector3> onComplete)
        {
            ensureBuilt();
            float deadline = Time.unscaledTime + IndexSeconds;
            while (indexState().ToString() == "Building" && Time.unscaledTime < deadline) yield return null;
            var all = indexState().ToString() == "Ready" ? buckets() : null;
            var cells = all != null && all.Contains(biome) ? all[biome] : null;
            if (cells == null)
            {
                onComplete(false, Vector3.zero);
                yield break;
            }
            band(biome, out float min, out float max);
            float[] radius = radii(cells), x = eastings(cells), z = northings(cells);
            int first = LowerBound(radius, min), count = UpperBound(radius, max) - first;
            var nearest = new SpotIndex(spots);
            var clearance = new float[Math.Max(count, 0)];
            var clear = new List<int>();
            for (int i = 0; i < count; i++)
            {
                if (i > 0 && i % CellsPerFrame == 0) yield return null;
                clearance[i] = nearest.Clearance(new Vector2(x[first + i], z[first + i]));
                if (clearance[i] >= Spacing) clear.Add(i);
            }
            // Trying the clear cells in random order and keeping the first suitable one gives each of them the same chance.
            Shuffle(clear);
            int checks = 0, mixed = -1;
            foreach (int i in clear)
            {
                if (++checks % ChecksPerFrame == 0) yield return null;
                var cell = new Vector2(x[first + i], z[first + i]);
                if (Suitable(biome, cell, min, max, true, out var center))
                {
                    var point = Refine(biome, cell, center, min, max, true, nearest, Spacing);
                    log.LogInfo($"Placed a {biome} {what} at ({point.x:0}, {point.z:0}), {Flat(point).magnitude:0} m from the world center and " +
                        $"{Describe(nearest.Clearance(Flat(point)))} from the nearest of {spots.Count} open bounty and treasure spots; {clear.Count} of {count} band cells were clear.");
                    onComplete(true, point);
                    yield break;
                }
                // Like EpicLoot, accept a cell whose zone mixes biomes when no clear cell has a zone of its own.
                if (mixed < 0 && Suitable(biome, cell, min, max, false, out _)) mixed = i;
            }
            if (mixed >= 0)
            {
                var cell = new Vector2(x[first + mixed], z[first + mixed]);
                Suitable(biome, cell, min, max, false, out var center);
                var point = Refine(biome, cell, center, min, max, false, nearest, Spacing);
                log.LogInfo($"Placed a {biome} {what} at ({point.x:0}, {point.z:0}) in a mixed-biome zone, {Describe(nearest.Clearance(Flat(point)))} from the nearest open spot.");
                onComplete(true, point);
                yield break;
            }
            // No suitable cell is Spacing clear. The single farthest cell stays the same until the open spots change, and one beside
            // a base, whose bounties are killed at once, took nearly every Mountain bounty for days. Choose evenly among the suitable
            // cells at least FallbackShare as clear as the clearest one instead.
            var order = Enumerable.Range(0, count).ToArray();
            Array.Sort(clearance.Select(value => -value).ToArray(), order);
            float clearest = -1f;
            foreach (int i in order)
            {
                if (++checks % ChecksPerFrame == 0) yield return null;
                if (!Suitable(biome, new Vector2(x[first + i], z[first + i]), min, max, false, out _)) continue;
                clearest = clearance[i];
                break;
            }
            if (clearest < 0f)
            {
                onComplete(false, Vector3.zero);
                yield break;
            }
            float needed = clearest * FallbackShare;
            var roomy = order.TakeWhile(i => clearance[i] >= needed).ToList();
            Shuffle(roomy);
            foreach (int i in roomy)
            {
                if (++checks % ChecksPerFrame == 0) yield return null;
                var cell = new Vector2(x[first + i], z[first + i]);
                if (!Suitable(biome, cell, min, max, false, out var center)) continue;
                var point = Refine(biome, cell, center, min, max, false, nearest, needed);
                log.LogWarning($"No suitable {biome} cell in the {min:0}-{max:0} m band is {Spacing:0} m from all {spots.Count} open bounty and treasure spots; " +
                    $"placed this {what} at ({point.x:0}, {point.z:0}), {nearest.Clearance(Flat(point)):0} m from the nearest, among {roomy.Count} cells at least " +
                    $"{needed:0} m clear; the clearest is {clearest:0} m.");
                onComplete(true, point);
                yield break;
            }
            onComplete(false, Vector3.zero);
        }

        private static void Shuffle(List<int> cells)
        {
            for (int i = cells.Count - 1; i > 0; i--)
            {
                int j = UnityEngine.Random.Range(0, i + 1);
                (cells[i], cells[j]) = (cells[j], cells[i]);
            }
        }

        // Like EpicLoot, move up to half a cell away from the cell's center, staying at least needed from the open spots.
        private static Vector3 Refine(Heightmap.Biome biome, Vector2 cell, Vector3 center, float min, float max, bool ownZone, SpotIndex spots,
            float needed)
        {
            float reach = cellSize() * 0.5f;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                var candidate = cell + UnityEngine.Random.insideUnitCircle * reach;
                if (spots.Clearance(candidate) >= needed && Suitable(biome, candidate, min, max, ownZone, out var point)) return point;
            }
            return center;
        }

        // EpicLoot's own rules: in the band and the biome, not deep underwater or on lava, optionally with the whole zone in the biome.
        private static bool Suitable(Heightmap.Biome biome, Vector2 candidate, float min, float max, bool ownZone, out Vector3 point)
        {
            int tried = 0;
            return check(biome, candidate, min, max, true, ownZone, ref tried, out point);
        }

        // The isolated test client sets true to compare every clearance with every open spot.
        internal static bool CompareAll;

        // The open spots in square cells, so the distance from a point to the nearest spot is found in the few cells around it
        // instead of from every spot: a crowded world has about 1,350 of them, and a placement asks for thousands of band cells.
        // Each distance is computed as before and the same smallest one is returned.
        private sealed class SpotIndex
        {
            private const float Size = 256f;
            // Spots spread over more cells than this, about 65 km square, are compared one by one.
            private const int MostCells = 1 << 16;
            private readonly List<Vector2> spots;
            private readonly List<Vector2>[] cells;
            private readonly int left, bottom, right, top;

            internal SpotIndex(List<Vector2> spots)
            {
                this.spots = spots;
                if (spots.Count == 0) return;
                left = bottom = int.MaxValue;
                right = top = int.MinValue;
                foreach (var spot in spots)
                {
                    int column = Cell(spot.x), row = Cell(spot.y);
                    left = Math.Min(left, column); right = Math.Max(right, column);
                    bottom = Math.Min(bottom, row); top = Math.Max(top, row);
                }
                long width = (long)right - left + 1, height = (long)top - bottom + 1;
                if (width * height > MostCells) return;
                cells = new List<Vector2>[width * height];
                foreach (var spot in spots)
                {
                    int at = At(Cell(spot.x), Cell(spot.y));
                    (cells[at] ?? (cells[at] = new List<Vector2>())).Add(spot);
                }
            }

            private static int Cell(float coordinate) => (int)Math.Floor(coordinate / (double)Size);

            private int At(int column, int row) => (row - bottom) * (right - left + 1) + column - left;

            internal float Clearance(Vector2 point)
            {
                float nearest = float.PositiveInfinity;
                if (cells == null || CompareAll)
                {
                    foreach (var spot in spots) nearest = Math.Min(nearest, (spot - point).sqrMagnitude);
                    return Mathf.Sqrt(nearest);
                }
                // Rings of cells around the point's own, outwards. Every spot in ring r is more than r - 1 cells away, so the search
                // ends once the nearest spot found is closer than that, with a metre to spare for rounding.
                int x = Cell(point.x), z = Cell(point.y);
                int first = Math.Max(Math.Max(left - x, x - right), Math.Max(bottom - z, z - top));
                int last = Math.Max(Math.Max(x - left, right - x), Math.Max(z - bottom, top - z));
                for (int ring = Math.Max(first, 0); ring <= last; ring++)
                {
                    double clear = (ring - 1) * (double)Size - 1.0;
                    if (clear > 0 && nearest < clear * clear) break;
                    for (int row = Math.Max(z - ring, bottom); row <= Math.Min(z + ring, top); row++)
                    {
                        bool edge = row == z - ring || row == z + ring;
                        for (int column = Math.Max(x - ring, left); column <= Math.Min(x + ring, right); column++)
                        {
                            // Inside the ring's top and bottom rows only its two ends belong to it.
                            if (!edge && column != x - ring && column != x + ring)
                            {
                                if (column > x - ring) column = x + ring - 1;
                                continue;
                            }
                            var cell = cells[At(column, row)];
                            if (cell == null) continue;
                            foreach (var spot in cell) nearest = Math.Min(nearest, (spot - point).sqrMagnitude);
                        }
                    }
                }
                return Mathf.Sqrt(nearest);
            }
        }

        private static string Describe(float clearance) => float.IsPositiveInfinity(clearance) ? "any distance" : $"{clearance:0} m";

        private static Vector2 Flat(Vector3 position) => new Vector2(position.x, position.z);

        private static int LowerBound(float[] sorted, float value)
        {
            int low = 0, high = sorted.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (sorted[middle] < value) low = middle + 1;
                else high = middle;
            }
            return low;
        }

        private static int UpperBound(float[] sorted, float value)
        {
            int low = 0, high = sorted.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (sorted[middle] <= value) low = middle + 1;
                else high = middle;
            }
            return low;
        }

        private static void Register(ZNet __instance, ZNetPeer peer)
        {
            if (__instance.IsServer())
            {
                peer.m_rpc.Register<int>(RequestRpc, (rpc, id) =>
                {
                    if (peer.IsReady()) RequestSpots(result => { if (rpc.IsConnected()) rpc.Invoke(ReplyRpc, id, Pack(result)); });
                });
                peer.m_rpc.Register<Vector3>(PlacedRpc, (rpc, point) => { if (peer.IsReady()) Placed(point); });
                // The first player to join starts the first scan, so even the first bounty is answered at once.
                if (knownWorld != __instance) Scan(null);
            }
            else peer.m_rpc.Register<int, ZPackage>(ReplyRpc, Receive);
        }

        // Tells the server about a spot just placed, which its next reply includes until a scan has had time to see it.
        private static void ReportPlaced(Vector3 point)
        {
            if (ZNet.instance.IsServer()) Placed(point);
            else ZNet.instance.GetServerPeer()?.m_rpc.Invoke(PlacedRpc, point);
        }

        private static void Placed(Vector3 point)
        {
            if (placedWorld != ZNet.instance) placed.Clear();
            placedWorld = ZNet.instance;
            placed.Add(new KeyValuePair<Vector2, float>(Flat(point), Time.realtimeSinceStartup));
        }

        private static void Receive(ZRpc rpc, int id, ZPackage package)
        {
            if (!replies.TryGetValue(id, out var pending) || pending != null) return;
            int count = package.ReadInt();
            var spots = new List<Vector2>(count);
            for (int i = 0; i < count; i++) spots.Add(new Vector2(package.ReadSingle(), package.ReadSingle()));
            replies[id] = spots;
        }

        private static ZPackage Pack(List<Vector2> spots)
        {
            var package = new ZPackage();
            package.Write(spots.Count);
            foreach (var spot in spots)
            {
                package.Write(spot.x);
                package.Write(spot.y);
            }
            return package;
        }

        // Spawners still waiting for a player, living bounty creatures with their bounty's own spot, and unopened treasure chests,
        // which EpicLoot removes once emptied. Answered from the last scan, which may miss only objects that appeared some other
        // way since; the scan this request starts finds those for the next one.
        private static void RequestSpots(Action<List<Vector2>> reply)
        {
            if (knownWorld == ZNet.instance && known != null)
            {
                reply(Current());
                Scan(null);
            }
            else Scan(reply);
        }

        private static void Scan(Action<List<Vector2>> reply)
        {
            if (waiting != null && scanningWorld == ZNet.instance) { if (reply != null) waiting.Add(reply); return; }
            scanningWorld = ZNet.instance;
            waiting = new List<Action<List<Vector2>>>();
            if (reply != null) waiting.Add(reply);
            scanningWorld.StartCoroutine(WorldSpots(waiting));
        }

        private static List<Vector2> Current()
        {
            var spots = new List<Vector2>();
            var bounties = new HashSet<string>();
            // A destroyed object goes back to the game's pool and may come back as another one.
            foreach (var entry in known) if (entry.Value.m_uid == entry.Key) AddSpots(entry.Value, spots, bounties);
            if (placedWorld == ZNet.instance) spots.AddRange(placed.Select(entry => entry.Key));
            return spots;
        }

        private static IEnumerator WorldSpots(List<Action<List<Vector2>>> callbacks)
        {
            var watch = Stopwatch.StartNew();
            float started = Time.realtimeSinceStartup;
            creatures ??= new HashSet<int>(ZNetScene.instance.m_prefabs.Where(prefab => prefab.GetComponent<Character>()).Select(prefab => prefab.name.GetStableHashCode()));
            var found = new List<KeyValuePair<ZDOID, ZDO>>();
            var spots = new List<Vector2>();
            var bounties = new HashSet<string>();
            // Requests that arrive together share the scan, including in a nearly empty world.
            yield return null;
            var frame = Stopwatch.StartNew();
            // A scan that fails still answers everyone waiting on it with the spots it found, and the next request scans again.
            bool complete = false;
            try
            {
                foreach (var sector in Sectors(ZDOMan.instance))
                {
                    if (frame.ElapsedMilliseconds >= ScanMillisecondsPerFrame) { yield return null; frame.Restart(); }
                    if (sector == null) continue;
                    foreach (var zdo in sector)
                        if (AddSpots(zdo, spots, bounties)) found.Add(new KeyValuePair<ZDOID, ZDO>(zdo.m_uid, zdo));
                }
                complete = true;
            }
            finally
            {
                if (waiting == callbacks) waiting = null;
                if (complete && scanningWorld == ZNet.instance)
                {
                    known = found;
                    knownWorld = scanningWorld;
                    placed.RemoveAll(entry => entry.Value < started - PlacedSeconds);
                    foreach (var callback in callbacks) callback(Current());
                }
                else foreach (var callback in callbacks) callback(spots);
            }
            log.LogInfo($"Found {spots.Count} open bounty and treasure spots in {watch.ElapsedMilliseconds} ms.");
        }

        private static bool AddSpots(ZDO zdo, List<Vector2> spots, HashSet<string> bounties)
        {
            int prefab = zdo.GetPrefab();
            if (prefab == SpawnerPrefab || prefab == ChestPrefab && zdo.GetString(ChestBiomeKey).Length > 0) spots.Add(Flat(zdo.GetPosition()));
            else if (creatures.Contains(prefab))
            {
                string id = zdo.GetString(BountyCreature.IdKey);
                if (id.Length == 0) return false;
                spots.Add(Flat(zdo.GetPosition()));
                if (bounties.Add(id) && TryReadSpot(zdo, out var spot)) spots.Add(spot);
            }
            else return false;
            return true;
        }

        private static bool TryReadSpot(ZDO zdo, out Vector2 spot)
        {
            spot = Vector2.zero;
            if (!BountyCreature.TryRead(zdo, out var bounty)) return false;
            spot = Flat((Vector3)bounty.Position + (Vector3)bounty.MinimapCircleOffset);
            return true;
        }
    }
}

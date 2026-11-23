using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // With a hammer, hoe or cultivator in hand, the game rebuilds the tool's whole list of available pieces after every
    // inventory change, so a harvest rebuilt it once for each item picked up. The rebuild is skipped when nothing it reads has
    // changed since the last one and nothing else touched its lists: the tool's pieces and their switches, names and
    // categories, the known pieces, the festival season and the free-build setting. Treadwell's and Jotunn's own hooks on the
    // rebuild still run every time, so their behavior stays as it was.
    [HarmonyPatch(typeof(PieceTable), nameof(PieceTable.UpdateAvailable))]
    internal static class BuildPieceList
    {
        internal const string Feature = "Skipping unchanged build piece lists";
        // Off rebuilds every time; only drivers switch it.
        internal static bool Enabled = true;
        // Hooks that only read the table or keep their own state, so the lists they leave are the same either way.
        private static readonly string[] KnownHooks = { "Jotunn.Managers.PieceManager+Patches", "Treadwell.RoadFeatureModule", typeof(BuildPieceList).FullName };

        private static readonly AccessTools.FieldRef<HashSet<string>, int> NameSetVersion = AccessTools.FieldRefAccess<HashSet<string>, int>("_version");
        private static readonly AccessTools.FieldRef<HashSet<Piece>, int> PieceSetVersion = AccessTools.FieldRefAccess<HashSet<Piece>, int>("_version");
        private static readonly AccessTools.FieldRef<List<GameObject>, int> PrefabListVersion = AccessTools.FieldRefAccess<List<GameObject>, int>("_version");
        private static readonly AccessTools.FieldRef<List<Piece>, int> PieceListVersion = AccessTools.FieldRefAccess<List<Piece>, int>("_version");
        private static readonly AccessTools.FieldRef<List<List<Piece>>, int> CategoryListVersion = AccessTools.FieldRefAccess<List<List<Piece>>, int>("_version");
        private static readonly AccessTools.FieldRef<PieceTable, List<List<Piece>>> ByCategory =
            AccessTools.FieldRefAccess<PieceTable, List<List<Piece>>>("m_availablePiecesByCategory");
        private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr> NativePointer = AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");

        private struct Entry
        {
            internal GameObject Prefab;
            internal Piece Component;
            internal string Name;
            internal bool Enabled, CanRockJade;
            internal Piece.PieceCategory Category;
        }

        // What the last complete rebuild read and the lists as every hook left them.
        private sealed class Snapshot
        {
            internal bool Valid;
            internal HashSet<string> Known;
            internal int KnownVersion;
            internal Player Player;
            internal SeasonalItemGroup Season;
            internal bool NoPlacementCost;
            internal List<GameObject> Pieces;
            internal int PiecesVersion;
            internal Entry[] Entries = Array.Empty<Entry>();
            internal HashSet<Piece> EnabledSet, AvailableSet;
            internal int EnabledVersion, AvailableVersion;
            internal List<List<Piece>> Categories;
            internal int CategoriesVersion;
            internal List<Piece>[] CategoryLists = Array.Empty<List<Piece>>();
            internal int[] CategoryVersions = Array.Empty<int>();
        }

        private static readonly ConditionalWeakTable<PieceTable, Snapshot> Snapshots = new ConditionalWeakTable<PieceTable, Snapshot>();
        private static bool hooksChecked, hooksKnown;

        // Runs after the other mods' prefixes, so their changes to the lists count; their postfixes run either way.
        [HarmonyPriority(Priority.Last)]
        private static bool Prefix(PieceTable __instance, HashSet<string> knownRecipies, Player player, bool hideUnavailable, bool noPlacementCost)
        {
            if (!Enabled || hideUnavailable || player == null || knownRecipies == null || !HooksKnown()) return true;
            if (!Snapshots.TryGetValue(__instance, out var snapshot) || !snapshot.Valid) return true;
            snapshot.Valid = false;
            if (!ReferenceEquals(snapshot.Known, knownRecipies) || snapshot.KnownVersion != NameSetVersion(knownRecipies) || !ReferenceEquals(snapshot.Player, player) ||
                !ReferenceEquals(snapshot.Season, player.CurrentSeason) || snapshot.NoPlacementCost != noPlacementCost) return true;
            var pieces = __instance.m_pieces;
            if (!ReferenceEquals(snapshot.Pieces, pieces) || snapshot.PiecesVersion != PrefabListVersion(pieces) || snapshot.Entries.Length != pieces.Count) return true;
            for (int index = 0; index < pieces.Count; index++)
            {
                ref var entry = ref snapshot.Entries[index];
                var component = entry.Component;
                if (!ReferenceEquals(entry.Prefab, pieces[index]) || ReferenceEquals(component, null) || NativePointer(component) == IntPtr.Zero ||
                    !ReferenceEquals(entry.Name, component.m_name) || entry.Enabled != component.m_enabled || entry.CanRockJade != component.m_canRockJade ||
                    entry.Category != component.m_category) return true;
            }
            if (!OutputsUnchanged(__instance, snapshot)) return true;
            snapshot.Valid = true;
            return false;
        }

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(PieceTable __instance, HashSet<string> knownRecipies, Player player, bool hideUnavailable, bool noPlacementCost, bool __runOriginal)
        {
            if (!Enabled || hideUnavailable || player == null || knownRecipies == null) return;
            var snapshot = Snapshots.GetValue(__instance, _ => new Snapshot());
            if (__runOriginal)
            {
                snapshot.Known = knownRecipies; snapshot.KnownVersion = NameSetVersion(knownRecipies);
                snapshot.Player = player; snapshot.Season = player.CurrentSeason; snapshot.NoPlacementCost = noPlacementCost;
                var pieces = __instance.m_pieces;
                snapshot.Pieces = pieces; snapshot.PiecesVersion = PrefabListVersion(pieces);
                if (snapshot.Entries.Length != pieces.Count) snapshot.Entries = new Entry[pieces.Count];
                for (int index = 0; index < pieces.Count; index++)
                {
                    var prefab = pieces[index];
                    var component = prefab ? prefab.GetComponent<Piece>() : null;
                    snapshot.Entries[index] = component == null ? new Entry { Prefab = prefab } : new Entry { Prefab = prefab, Component = component,
                        Name = component.m_name, Enabled = component.m_enabled, CanRockJade = component.m_canRockJade, Category = component.m_category };
                }
            }
            RecordOutputs(__instance, snapshot);
            snapshot.Valid = true;
        }

        private static void RecordOutputs(PieceTable table, Snapshot snapshot)
        {
            snapshot.EnabledSet = table.m_enabledPieces; snapshot.EnabledVersion = PieceSetVersion(table.m_enabledPieces);
            snapshot.AvailableSet = table.m_availablePieces; snapshot.AvailableVersion = PieceSetVersion(table.m_availablePieces);
            var categories = ByCategory(table);
            snapshot.Categories = categories; snapshot.CategoriesVersion = CategoryListVersion(categories);
            if (snapshot.CategoryLists.Length != categories.Count)
            {
                snapshot.CategoryLists = new List<Piece>[categories.Count];
                snapshot.CategoryVersions = new int[categories.Count];
            }
            for (int index = 0; index < categories.Count; index++)
            {
                snapshot.CategoryLists[index] = categories[index];
                snapshot.CategoryVersions[index] = categories[index] == null ? 0 : PieceListVersion(categories[index]);
            }
        }

        private static bool OutputsUnchanged(PieceTable table, Snapshot snapshot)
        {
            if (!ReferenceEquals(snapshot.EnabledSet, table.m_enabledPieces) || snapshot.EnabledVersion != PieceSetVersion(table.m_enabledPieces) ||
                !ReferenceEquals(snapshot.AvailableSet, table.m_availablePieces) || snapshot.AvailableVersion != PieceSetVersion(table.m_availablePieces)) return false;
            var categories = ByCategory(table);
            // The game's first rebuild creates the category lists.
            if (categories.Count == 0 || !ReferenceEquals(snapshot.Categories, categories) || snapshot.CategoriesVersion != CategoryListVersion(categories) ||
                snapshot.CategoryLists.Length != categories.Count) return false;
            for (int index = 0; index < categories.Count; index++)
            {
                var list = categories[index];
                if (list == null || !ReferenceEquals(snapshot.CategoryLists[index], list) || snapshot.CategoryVersions[index] != PieceListVersion(list)) return false;
            }
            return true;
        }

        // A mod that hooks the rebuild in a way not listed here could depend on it running, so the lists are then always rebuilt.
        private static bool HooksKnown()
        {
            if (hooksChecked) return hooksKnown;
            hooksChecked = true;
            var info = Harmony.GetPatchInfo(AccessTools.Method(typeof(PieceTable), nameof(PieceTable.UpdateAvailable)));
            var unknown = info == null ? new List<string>() : info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Concat(info.Transpilers)
                .Where(patch => !patch.owner.StartsWith("test-client")).Select(patch => patch.PatchMethod.DeclaringType?.FullName)
                .Where(type => !KnownHooks.Contains(type)).Distinct().ToList();
            hooksKnown = unknown.Count == 0;
            DisabledFeatures.Set(Feature, hooksKnown ? null : "PieceTable.UpdateAvailable is also hooked by " + string.Join(", ", unknown));
            return hooksKnown;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // Skip only entries the player already knows, in every discovery check: the game rechecks every recipe and
    // carried piece on each inventory change, so a harvest's auto pickup ran a full check for each drop. The game and
    // other mods still evaluate every unknown recipe and piece, in the original order.
    // An unknown recipe whose requirements the game last found unmet is also skipped until something that answer depends on
    // changes: the materials and crafting stations the player knows, whether the player stands at a station, or the
    // recipe's own item, station, level and ingredients.
    [HarmonyPatch(typeof(Player), "UpdateKnownRecipesList")]
    internal static class HarvestDiscovery
    {
        internal static Player Collector;
        // With false, only bulk hive and nest pickups skip known entries, as before; only drivers switch it.
        internal static bool EveryCheck = true;
        // Off asks the game about every unknown recipe in every check; only drivers switch it.
        internal static bool RememberUnmet = true;
        internal const string UnmetFeature = "Skipping recipes still out of reach";
        // Hooks on the requirement check that give the game's own answer in discovery checks: AzuCraftyBoxes counts chests only
        // when crafting and repeats the game's discovery rule otherwise.
        private static readonly string[] KnownRequirementHooks = { "AzuCraftyBoxes.Patches.PlayerHaveRequirementsPatchRBoolInt",
            "AzuCraftyBoxes.Patches.PlayerHaveRequirementsPatch", typeof(Requirements).FullName };
        private static readonly AccessTools.FieldRef<Player, HashSet<string>> KnownMaterial =
            AccessTools.FieldRefAccess<Player, HashSet<string>>("m_knownMaterial");
        private static readonly AccessTools.FieldRef<Player, Dictionary<string, int>> KnownStations =
            AccessTools.FieldRefAccess<Player, Dictionary<string, int>>("m_knownStations");
        private static readonly AccessTools.FieldRef<Dictionary<string, int>, int> MapVersion =
            AccessTools.FieldRefAccess<Dictionary<string, int>, int>("_version");
        private static readonly AccessTools.FieldRef<Player, HashSet<string>> KnownRecipes =
            AccessTools.FieldRefAccess<Player, HashSet<string>>("m_knownRecipes");
        private static readonly AccessTools.FieldRef<HashSet<string>, int> SetVersion =
            AccessTools.FieldRefAccess<HashSet<string>, int>("_version");
        private static readonly AccessTools.StructFieldRef<List<Recipe>.Enumerator, int> RecipeIndex =
            AccessTools.StructFieldRefAccess<List<Recipe>.Enumerator, int>("_index");
        private static readonly AccessTools.StructFieldRef<List<GameObject>.Enumerator, int> PieceIndex =
            AccessTools.StructFieldRefAccess<List<GameObject>.Enumerator, int>("_index");
        private static readonly AccessTools.StructFieldRef<List<GameObject>.Enumerator, List<GameObject>> PieceList =
            AccessTools.StructFieldRefAccess<List<GameObject>.Enumerator, List<GameObject>>("_list");
        private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr> NativePointer =
            AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");

        private struct Membership
        {
            private string name;
            private int version;
            private bool known;

            internal bool IsKnown(string currentName, HashSet<string> knowledge, int revision)
            {
                if (currentName == null) return knowledge.Contains(null);
                if (!ReferenceEquals(currentName, name) || revision != version)
                {
                    name = currentName;
                    version = revision;
                    known = knowledge.Contains(currentName);
                }
                return known;
            }
        }

        private struct PieceSlot
        {
            internal GameObject Prefab;
            internal Piece Component;
            internal Membership Membership;
        }

        private sealed class PieceCatalog
        {
            internal PieceSlot[] Slots = Array.Empty<PieceSlot>();
        }

        // Everything the game's discovery answer for one recipe read when it said no.
        private sealed class Unmet
        {
            private int epoch;
            private Recipe recipe;
            private ItemDrop item;
            private ItemDrop.ItemData.SharedData shared;
            private string dlc, stationName;
            private CraftingStation station;
            private bool stationAlive, onlyOne;
            private int stationLevel;
            private Piece.Requirement[] resources;
            private Piece.Requirement[] requirements = Array.Empty<Piece.Requirement>();
            private ItemDrop[] materials = Array.Empty<ItemDrop>();
            private bool[] materialsAlive = Array.Empty<bool>(), upgraders = Array.Empty<bool>();
            private string[] names = Array.Empty<string>();
            private int[] amounts = Array.Empty<int>();

            internal void Record(Recipe current, int currentEpoch)
            {
                epoch = currentEpoch; recipe = current; item = current.m_item; shared = item.m_itemData.m_shared; dlc = shared.m_dlc;
                station = current.m_craftingStation; stationAlive = Alive(station); stationName = stationAlive ? station.m_name : null;
                stationLevel = current.m_minStationLevel; onlyOne = current.m_requireOnlyOneIngredient; resources = current.m_resources;
                int count = resources?.Length ?? 0;
                if (requirements.Length != count)
                {
                    requirements = new Piece.Requirement[count]; materials = new ItemDrop[count]; materialsAlive = new bool[count];
                    upgraders = new bool[count]; names = new string[count]; amounts = new int[count];
                }
                for (int index = 0; index < count; index++)
                {
                    var requirement = resources[index];
                    requirements[index] = requirement;
                    if (requirement == null) continue;
                    materials[index] = requirement.m_resItem; materialsAlive[index] = Alive(requirement.m_resItem);
                    names[index] = materialsAlive[index] ? requirement.m_resItem.m_itemData?.m_shared?.m_name : null;
                    upgraders[index] = requirement.m_upgraderResource; amounts[index] = requirement.m_amount;
                }
            }

            internal bool Matches(Recipe current, int currentEpoch)
            {
                if (epoch != currentEpoch || !ReferenceEquals(recipe, current) || !ReferenceEquals(item, current.m_item) || !Alive(item) ||
                    !ReferenceEquals(shared, item.m_itemData?.m_shared) || !ReferenceEquals(dlc, shared.m_dlc) ||
                    !ReferenceEquals(station, current.m_craftingStation) || stationAlive != Alive(station) || (stationAlive && !ReferenceEquals(stationName, station.m_name)) ||
                    stationLevel != current.m_minStationLevel || onlyOne != current.m_requireOnlyOneIngredient || !ReferenceEquals(resources, current.m_resources)) return false;
                for (int index = 0; index < requirements.Length; index++)
                {
                    var requirement = resources[index];
                    if (!ReferenceEquals(requirement, requirements[index])) return false;
                    if (requirement == null) continue;
                    var material = requirement.m_resItem;
                    if (!ReferenceEquals(material, materials[index]) || materialsAlive[index] != Alive(material) || upgraders[index] != requirement.m_upgraderResource ||
                        amounts[index] != requirement.m_amount || (materialsAlive[index] && !ReferenceEquals(names[index], material.m_itemData?.m_shared?.m_name))) return false;
                }
                return true;
            }
        }

        private sealed class Catalog
        {
            internal Membership[] Recipes = Array.Empty<Membership>();
            internal Unmet[] Unmet = Array.Empty<Unmet>();
            internal readonly ConditionalWeakTable<List<GameObject>, PieceCatalog> Tables = new ConditionalWeakTable<List<GameObject>, PieceCatalog>();
            // The player's knowledge that kept answers hold for; any change starts a new epoch.
            private HashSet<string> material;
            private Dictionary<string, int> stations;
            private int materialVersion, stationsVersion, epoch;
            private bool atStation;

            internal int Epoch(Player player)
            {
                var currentMaterial = KnownMaterial(player);
                var currentStations = KnownStations(player);
                bool currentAtStation = player.GetCurrentCraftingStation() != null;
                if (!ReferenceEquals(material, currentMaterial) || materialVersion != SetVersion(currentMaterial) || !ReferenceEquals(stations, currentStations) ||
                    stationsVersion != MapVersion(currentStations) || atStation != currentAtStation)
                {
                    material = currentMaterial; materialVersion = SetVersion(currentMaterial);
                    stations = currentStations; stationsVersion = MapVersion(currentStations);
                    atStation = currentAtStation;
                    epoch++;
                }
                return epoch;
            }
        }

        private static bool Alive(UnityEngine.Object value) => !ReferenceEquals(value, null) && NativePointer(value) != IntPtr.Zero;

        // The unknown recipe the game is about to ask about, so its answer can be kept.
        private static Recipe asked;
        private static Player askedBy;
        private static Catalog askedCatalog;
        private static int askedSlot, askedEpoch;
        private static bool? requirementHooksKnown;

        private static readonly ConditionalWeakTable<HashSet<string>, Catalog> Catalogs = new ConditionalWeakTable<HashSet<string>, Catalog>();
        private static HashSet<string> currentKnowledge;
        private static Catalog currentCatalog;

        private static Catalog ForKnowledge(HashSet<string> knowledge)
        {
            if (!ReferenceEquals(currentKnowledge, knowledge))
            {
                currentKnowledge = knowledge;
                currentCatalog = Catalogs.GetValue(knowledge, _ => new Catalog());
            }
            return currentCatalog;
        }

        internal static void Pickup(Player player, GameObject output)
        {
            var previous = Collector;
            Collector = player;
            try { player.Pickup(output, false, false); }
            finally
            {
                Collector = previous;
                if (ReferenceEquals(previous, null)) { currentCatalog = null; currentKnowledge = null; }
            }
        }

        private static bool NextRecipe(ref List<Recipe>.Enumerator items, Player player)
        {
            asked = null;
            if (!EveryCheck && !ReferenceEquals(player, Collector)) return items.MoveNext();
            var knowledge = KnownRecipes(player);
            var catalog = ForKnowledge(knowledge);
            int version = SetVersion(knowledge), index = RecipeIndex(ref items);
            bool remember = RememberUnmet && RequirementHooksKnown();
            int epoch = remember ? catalog.Epoch(player) : 0;
            while (items.MoveNext())
            {
                var recipe = items.Current;
                string name = recipe.m_item?.m_itemData?.m_shared?.m_name;
                if (index >= catalog.Recipes.Length)
                {
                    Array.Resize(ref catalog.Recipes, Math.Max(64, index * 2));
                    Array.Resize(ref catalog.Unmet, catalog.Recipes.Length);
                }
                int slot = index++;
                if (name != null && catalog.Recipes[slot].IsKnown(name, knowledge, version)) continue;
                if (name != null && remember && catalog.Unmet[slot] != null && catalog.Unmet[slot].Matches(recipe, epoch)) continue;
                if (remember) { asked = recipe; askedBy = player; askedCatalog = catalog; askedSlot = slot; askedEpoch = epoch; }
                return true;
            }
            return false;
        }

        // The game's final answer, after every other hook, for the recipe it was just handed.
        [HarmonyPatch(typeof(Player), nameof(Player.HaveRequirements), new[] { typeof(Recipe), typeof(bool), typeof(int), typeof(int) })]
        private static class Requirements
        {
            [HarmonyPriority(Priority.Last)]
            private static void Postfix(Player __instance, Recipe recipe, bool discover, int qualityLevel, int amount, bool __result)
            {
                if (__result || !discover || qualityLevel != 0 || amount != 1 || !ReferenceEquals(recipe, asked) || !ReferenceEquals(__instance, askedBy)) return;
                asked = null;
                (askedCatalog.Unmet[askedSlot] ??= new Unmet()).Record(recipe, askedEpoch);
            }
        }

        // A hook not listed here could answer from something else, so every unknown recipe is then asked about each time.
        private static bool RequirementHooksKnown()
        {
            if (requirementHooksKnown.HasValue) return requirementHooksKnown.Value;
            var methods = new MethodBase[] {
                AccessTools.Method(typeof(Player), nameof(Player.HaveRequirements), new[] { typeof(Recipe), typeof(bool), typeof(int), typeof(int) }),
                AccessTools.Method(typeof(Player), "HaveRequirementItems"), AccessTools.Method(typeof(Player), "KnowStationLevel"),
                AccessTools.Method(typeof(Player), nameof(Player.GetCurrentCraftingStation)), AccessTools.Method(typeof(DLCMan), nameof(DLCMan.IsDLCInstalled), new[] { typeof(string) }) };
            var unknown = methods.Select(Harmony.GetPatchInfo).Where(info => info != null)
                .SelectMany(info => info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Concat(info.Transpilers))
                .Where(patch => !patch.owner.StartsWith("test-client")).Select(patch => patch.PatchMethod.DeclaringType?.FullName)
                .Where(type => !KnownRequirementHooks.Contains(type)).Distinct().ToList();
            requirementHooksKnown = unknown.Count == 0;
            DisabledFeatures.Set(UnmetFeature, unknown.Count == 0 ? null : "the recipe requirement check is also hooked by " + string.Join(", ", unknown));
            return requirementHooksKnown.Value;
        }

        private static bool NextPiece(ref List<GameObject>.Enumerator items, Player player)
        {
            if (!EveryCheck && !ReferenceEquals(player, Collector)) return items.MoveNext();
            var knowledge = KnownRecipes(player);
            var pieces = PieceList(ref items);
            var table = ForKnowledge(knowledge).Tables.GetValue(pieces, _ => new PieceCatalog());
            if (table.Slots.Length < pieces.Count) Array.Resize(ref table.Slots, pieces.Count);
            int version = SetVersion(knowledge), index = PieceIndex(ref items);
            while (items.MoveNext())
            {
                ref var slot = ref table.Slots[index++];
                var prefab = items.Current;
                // A list entry or its Piece can be replaced without changing the player's knowledge.
                if (!ReferenceEquals(slot.Prefab, prefab) || ReferenceEquals(slot.Component, null) || NativePointer(slot.Component) == IntPtr.Zero)
                {
                    slot.Prefab = prefab;
                    slot.Component = prefab.GetComponent<Piece>();
                }
                if (ReferenceEquals(slot.Component, null) || !slot.Membership.IsKnown(slot.Component.m_name, knowledge, version)) return true;
            }
            return false;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var recipe = AccessTools.Method(typeof(List<Recipe>.Enumerator), nameof(List<Recipe>.Enumerator.MoveNext));
            var piece = AccessTools.Method(typeof(List<GameObject>.Enumerator), nameof(List<GameObject>.Enumerator.MoveNext));
            int recipeLoops = 0, pieceLoops = 0;
            foreach (var instruction in instructions)
            {
                bool isRecipe = instruction.Calls(recipe);
                if (isRecipe || instruction.Calls(piece))
                {
                    if (isRecipe) recipeLoops++; else pieceLoops++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(HarvestDiscovery), isRecipe ? nameof(NextRecipe) : nameof(NextPiece));
                }
                yield return instruction;
            }
            if (recipeLoops != 1 || pieceLoops != 1) throw new InvalidOperationException("The recipe discovery iterators changed.");
        }
    }
}

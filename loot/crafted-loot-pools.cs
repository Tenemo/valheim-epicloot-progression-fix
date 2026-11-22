using System;
using System.Collections.Generic;
using System.Linq;
using EpicLoot;
using EpicLoot.GatedItemType;
using HarmonyLib;

namespace EpicLootProgressionFix
{
    // With PlayerMustHaveCraftedItem, each pool a drop is drawn from, such as Tier6Everything and then Tier6Trinkets, weighs its
    // entries by the share of their native chance that ends in an item the player has crafted. The drop is then what rolling the
    // pool again until it gave a crafted item would give, and crafted items keep their chances relative to each other. Without
    // this, an uncrafted roll became the same biome's item of a fallback type, so two uncrafted Mistlands trinkets turned every
    // trinket roll into a Wisplight. A pool with nothing crafted in it rolls as before, and its pick falls back as before.
    [HarmonyPatch(typeof(LootRoller), nameof(LootRoller.ResolveLootDrop), new[] { typeof(LootDrop), typeof(float), typeof(bool), typeof(LootScalingContext) })]
    internal static class CraftedLootPools
    {
        private const int MaximumDepth = 32;

        internal static bool Active => Eligibility.CraftingMode && !LootRoller.CheatDisableGating &&
            (Player.m_localPlayer != null || TreasureProgression.Current != null);

        // EpicLoot 0.15.6 sets up one weighted roll for an item set and one for a loot table reference.
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Transpilers.CallInstead(instructions,
                x => x.Calls(AccessTools.Method(typeof(WeightedRandomCollection<LootDrop>), nameof(WeightedRandomCollection<LootDrop>.Setup))),
                AccessTools.Method(typeof(CraftedLootPools), nameof(Setup)), 2, "EpicLoot loot resolver changed; expected two weighted pool rolls.");

        private static void Setup(WeightedRandomCollection<LootDrop> roll, IEnumerable<LootDrop> loot, Func<LootDrop, float> weight, bool removeOnSelect)
        {
            if (Active)
            {
                var entries = loot.ToList();
                var shares = new Dictionary<string, float>(StringComparer.Ordinal);
                float Crafted(LootDrop entry) => weight(entry) * Share(entry?.Item, shares, 0);
                if (entries.Sum(Crafted) > 0f)
                {
                    roll.Setup(entries, Crafted, removeOnSelect);
                    return;
                }
                loot = entries;
            }
            roll.Setup(loot, weight, removeOnSelect);
        }

        // The part of an entry's chance that ends in a crafted item or in something crafting doesn't gate, such as materials.
        internal static float Share(string item, Dictionary<string, float> shares, int depth)
        {
            // Left as EpicLoot rolls them: an empty entry, a loot table reference, whose level the roll decides, and a type name,
            // which the crafted-item rule resolves itself.
            if (string.IsNullOrEmpty(item) || depth > MaximumDepth) return 1f;
            if (shares.TryGetValue(item, out float known)) return known;
            float share;
            if (LootDenyList.IsDenied(item)) share = 0f;
            else if (LootRoller.ItemSets.TryGetValue(item, out var set))
            {
                float total = 0f, crafted = 0f;
                // A set that lists itself again further down counts as left to EpicLoot there, so a loop is walked only once.
                shares[item] = 1f;
                foreach (var entry in set.Loot ?? Array.Empty<LootDrop>())
                {
                    if (entry == null || entry.Weight <= 0f) continue;
                    total += entry.Weight;
                    crafted += entry.Weight * Share(entry.Item, shares, depth + 1);
                }
                share = total > 0f ? crafted / total : 0f;
            }
            else if (item.IndexOf('.') >= 0 || GatedItemTypeHelper.ItemsByTypeAndBoss.ContainsKey(item)) share = 1f;
            else if (GatedItemTypeHelper.AllItemsWithDetails.ContainsKey(item)) share = Eligibility.IsCraftingEligible(item) ? 1f : 0f;
            else
            {
                // As the crafted-item rule decides: equipment it has no details for never drops.
                var prefab = ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(item) : null;
                var drop = prefab != null ? prefab.GetComponent<ItemDrop>() : null;
                share = drop != null && EpicLoot.EpicLoot.IsAllowedMagicItemType(drop.m_itemData) ? 0f : 1f;
            }
            shares[item] = share;
            return share;
        }
    }
}

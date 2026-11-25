using System.Collections.Generic;
using EpicLoot.Adventure;
using EpicLoot.Biomes;
using HarmonyLib;

namespace EpicLootProgressionFix
{
    // EpicLoot 0.15 doubled the offer table but saved accepted contracts keep their old amounts. Match the complete
    // reward tuple and target, not acceptance time or remaining escorts, whose counts decrease as they die. Current
    // rewards win over a legacy match, so repeating a lookup or reloading the character never doubles a current contract.
    [HarmonyPatch(typeof(PlayerExtensions_Adventure), nameof(PlayerExtensions_Adventure.GetAdventureSaveData))]
    internal static class BountyRewardMigration
    {
        // The lookup runs every frame while the trader is open and several times for each redraw of its lists. Its answer
        // changes only with the bounty list, the offer table, the biome names or the owner, and a bounty's state never turns
        // a contract it skipped into one it matches, so the contracts are checked again only after one of those changes. Every
        // change to a list raises its version.
        private static readonly AccessTools.FieldRef<List<BountyInfo>, int> BountiesVersion = AccessTools.FieldRefAccess<List<BountyInfo>, int>("_version");
        private static readonly AccessTools.FieldRef<List<BountyTargetConfig>, int> TargetsVersion = AccessTools.FieldRefAccess<List<BountyTargetConfig>, int>("_version");
        private static readonly AccessTools.FieldRef<object> BiomeNames = AccessTools.StaticFieldRefAccess<object>(AccessTools.Field(typeof(BiomeDataManager), "_byName"));
        // The isolated test client sets false to compare checking every contract on each lookup.
        internal static bool SkipUnchanged = true;
        private static (List<BountyInfo> Bounties, int Version, List<BountyTargetConfig> Targets, int TargetsVersion, object Names, long Owner) checkedFor;
        private static (List<BountyTargetConfig> Targets, int Version, object Names) indexedFor;
        // The offer table's targets by biome and creature, in the table's order.
        private static readonly Dictionary<(Heightmap.Biome, string), List<BountyTargetConfig>> ByTarget = new Dictionary<(Heightmap.Biome, string), List<BountyTargetConfig>>();
        internal static int Checks;

        private static void Postfix(Player player, AdventureSaveData __result)
        {
            if (player != Player.m_localPlayer || ZNet.instance == null || ZNet.instance.GetWorldUID() == 0 || __result == null) return;
            var targets = AdventureDataManager.Config?.Bounties?.Targets;
            if (targets == null) return;
            long owner = player.GetPlayerID();
            var names = BiomeNames();
            var key = (__result.Bounties, BountiesVersion(__result.Bounties), targets, TargetsVersion(targets), names, owner);
            if (SkipUnchanged && key.Equals(checkedFor)) return;
            Checks++;
            if (!indexedFor.Equals((targets, key.Item4, names)))
            {
                ByTarget.Clear();
                foreach (var target in targets)
                {
                    var at = (target.GetBiome(), target.TargetID);
                    if (!ByTarget.TryGetValue(at, out var same)) ByTarget[at] = same = new List<BountyTargetConfig>();
                    same.Add(target);
                }
                indexedFor = (targets, key.Item4, names);
            }
            bool changed = false;
            foreach (var bounty in __result.Bounties)
            {
                if (bounty.PlayerID != owner || bounty.Target == null ||
                    (bounty.State != BountyState.InProgress && bounty.State != BountyState.Complete)) continue;
                if (!ByTarget.TryGetValue((bounty.Biome, bounty.Target.MonsterID), out var candidates)) continue;
                BountyTargetConfig current = null;
                foreach (var target in candidates)
                {
                    if (Matches(bounty, target, 1)) { current = null; break; }
                    if (Matches(bounty, target, 2)) current = target;
                }
                if (current == null) continue;
                bounty.RewardCoins = current.RewardCoins; bounty.RewardIron = current.RewardIron; bounty.RewardGold = current.RewardGold;
                changed = true;
            }
            if (changed) player.SaveAdventureSaveData();
            // Saving prunes old records, which changes the list; the next lookup checks it again and finds nothing to migrate.
            checkedFor = key;
        }

        private static bool Matches(BountyInfo bounty, BountyTargetConfig target, int multiplier) =>
            bounty.RewardCoins >= 0 && bounty.RewardIron >= 0 && bounty.RewardGold >= 0 &&
            (long)bounty.RewardCoins * multiplier == target.RewardCoins &&
            (long)bounty.RewardIron * multiplier == target.RewardIron &&
            (long)bounty.RewardGold * multiplier == target.RewardGold;
    }
}

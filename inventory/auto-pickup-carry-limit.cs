using System.Collections.Generic;
using HarmonyLib;

namespace EpicLootProgressionFix
{
    // Auto pickup compares every item in reach with the carry limit on every physics step, and each comparison runs every
    // carry weight hook in the pack. A pass now asks for the limit once and again after each pickup, the only step in the
    // pass that can change what the limit depends on: carried items, equipment and status effects.
    [HarmonyPatch(typeof(Player), "AutoPickup")]
    internal static class AutoPickupCarryLimit
    {
        // Off asks for the limit for every item as before; only drivers switch it.
        internal static bool Enabled = true;
        private static Player measured;
        private static float limit;

        private static void Prefix() => measured = null;

        // Valheim 1.0.15 asks for the limit once in the loop over the colliders in reach.
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Transpilers.CallInstead(instructions, instruction => instruction.Calls(AccessTools.Method(typeof(Player), nameof(Player.GetMaxCarryWeight))),
                AccessTools.Method(typeof(AutoPickupCarryLimit), nameof(Limit)), 1, "Player.AutoPickup changed; its carry limit is no longer asked once per item.");

        private static float Limit(Player player)
        {
            if (!Enabled) return player.GetMaxCarryWeight();
            if (!ReferenceEquals(player, measured))
            {
                limit = player.GetMaxCarryWeight();
                measured = player;
            }
            return limit;
        }

        [HarmonyPatch(typeof(Humanoid), nameof(Humanoid.Pickup))]
        private static class PickedUp
        {
            private static void Postfix() => measured = null;
        }
    }
}

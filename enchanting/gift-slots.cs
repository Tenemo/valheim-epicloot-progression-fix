using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using EpicLoot;
using EpicLoot.Crafting;
using EpicLoot.ShardStones;
using HarmonyLib;

namespace EpicLootProgressionFix
{
    // Gift rarity determines strength; equipment rarity still determines its native socket capacity.
    [HarmonyPatch(typeof(ShardSlotChisel), nameof(ShardSlotChisel.CanApply))]
    internal static class GiftSlots
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var rarity = AccessTools.Field(typeof(MagicItem), nameof(MagicItem.Rarity));
            var matches = Enumerable.Range(1, code.Count - 4).Where(index =>
                code[index - 1].LoadsField(rarity) &&
                (code[index].opcode == OpCodes.Bge || code[index].opcode == OpCodes.Bge_S) &&
                code[index + 2].opcode == OpCodes.Ldstr && Equals(code[index + 2].operand, "$mod_epicloot_slotchisel_raritytoolow")).ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException("EpicLoot's gift rarity restriction changed; expected exactly one comparison.");
            int at = matches[0];
            var destination = code[at].operand;
            code[at].opcode = OpCodes.Pop;
            code[at].operand = null;
            code.InsertRange(at + 1, new[] { new CodeInstruction(OpCodes.Pop), new CodeInstruction(OpCodes.Br, destination) });
            return code;
        }
    }

    // EpicLoot's description and drag hint promise one slot for every gift; name the slots the gift's rarity adds.
    [HarmonyPatch(typeof(ItemDataExtensions), nameof(ItemDataExtensions.GetDescription))]
    internal static class GiftDescription
    {
        // Resolved with the class, which the plugin does at startup for every class, so a changed API stops the add-on there.
        private static readonly Func<ItemRarity, int> SlotsAdded = AccessTools.MethodDelegate<Func<ItemRarity, int>>(
            AccessTools.Method(typeof(ShardSlotChisel), "SlotsAddedBy") ?? throw new InvalidOperationException("EpicLoot's gift slot count changed."));

        internal static string Slots(ItemDrop.ItemData gift)
        {
            int slots = SlotsAdded(gift.GetShardSlotChiselRarity());
            return slots == 1 ? "a shard slot" : slots + " shard slots";
        }

        private static void Postfix(ItemDrop.ItemData itemData, ref string __result)
        {
            if (itemData.IsShardSlotChisel()) __result = "An extremely powerful artifact, said to embed " + Slots(itemData) + " into any magic item.";
        }
    }

    [HarmonyPatch]
    internal static class GiftHint
    {
        private static MethodBase TargetMethod() => AccessTools.Method(MagicTooltipContext.Gatherer, "GetSocketOpenHint");

        private static void Postfix(object __instance, ref string __result)
        {
            var item = (ItemDrop.ItemData)MagicTooltipContext.Item.GetValue(__instance);
            if (item.IsShardSlotChisel()) __result = "<color=yellow><b>Drag onto a magic item to add " + GiftDescription.Slots(item) + "</b></color>";
        }
    }

    // Only chests drop a gift, and it is the only way to add a socket, so the table pays nothing for one. Without
    // products it stays out of the Sacrifice list, as EpicLoot already keeps it out of Disenchant.
    [HarmonyPatch(typeof(EnchantCostsHelper), nameof(EnchantCostsHelper.GetSacrificeProducts), new[] { typeof(ItemDrop.ItemData) })]
    internal static class GiftSacrifice
    {
        private static void Postfix(ItemDrop.ItemData item, ref List<ItemAmountConfig> __result)
        {
            if (__result != null && item.IsShardSlotChisel()) __result = null;
        }
    }
}

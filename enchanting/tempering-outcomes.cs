using System;
using EpicLoot;
using HarmonyLib;

namespace EpicLootProgressionFix
{
    [HarmonyPatch(typeof(TemperPanel), "CanTemper")]
    internal static class TemperingChanceButton
    {
        internal static readonly AccessTools.FieldRef<TemperPanel, TemperData> Data = AccessTools.FieldRefAccess<TemperPanel, TemperData>("temperData");
        private static void Postfix(TemperPanel __instance, ref bool __result) => __result &= Data(__instance)?.probability > 0f;
    }

    // Hildir saves a temper's result onto the selected item, so tempering one of a stack of identical runes changed the
    // whole stack for one cost. A stacked item now has one taken into a free bag cell, and only that one is tempered;
    // the rest of the stack stays in the list. Without a free cell nothing happens and the player is told why.
    // A tempered item's row in the list shows its new value.
    internal static class TemperOneOfStack
    {
        private static readonly Func<TemperPanel, Player, bool> HaveRequirements =
            AccessTools.MethodDelegate<Func<TemperPanel, Player, bool>>(AccessTools.Method(typeof(TemperPanel), "HaveRequirements"));

        private static ItemDrop.ItemData Stacked(TemperPanel panel)
        {
            var item = panel.selectedItemElement ? panel.selectedItemElement._item : null;
            var player = Player.m_localPlayer;
            return item != null && item.m_stack > 1 && player && player.GetInventory().ContainsItem(item) ? item : null;
        }

        private static void NoRoom(ItemDrop.ItemData item) => Player.m_localPlayer.Message(MessageHud.MessageType.Center,
            $"Make room in the bag to temper one {Localization.instance.Localize(item.m_shared.m_name)} from the stack.");

        [HarmonyPatch(typeof(TemperPanel), nameof(TemperPanel.OnStartTemper))]
        private static class Start
        {
            private static bool Prefix(TemperPanel __instance)
            {
                var stack = __instance.IsTempering() ? null : Stacked(__instance);
                if (stack == null || Player.m_localPlayer.GetInventory().HaveEmptySlot()) return true;
                NoRoom(stack);
                return false;
            }
        }

        [HarmonyPatch(typeof(TemperPanel), nameof(TemperPanel.OnTemper))]
        private static class Finish
        {
            private static bool Prefix(TemperPanel __instance, out ItemDrop.ItemData __state)
            {
                __state = null;
                var stack = Stacked(__instance);
                if (stack == null || TemperingChanceButton.Data(__instance) == null || !__instance.selectedEnchantmentElement ||
                    !HaveRequirements(__instance, Player.m_localPlayer)) return true;
                var single = ServingTrayStacks.TakeOne(Player.m_localPlayer.GetInventory(), stack);
                if (single == null)
                {
                    NoRoom(stack);
                    return false;
                }
                __instance.selectedItemElement._item = single;
                TemperingChanceButton.Data(__instance) = new TemperData(single, __instance.selectedEnchantmentElement._effect.EffectType);
                __state = stack;
                return true;
            }

            // EpicLoot updates only the tempered item's tooltip, so its row kept the old value in its name, and a split stack
            // showed the same name three times. The row is set again; the rest of the stack gets the same list entry
            // EpicLoot's FillItemList makes, added at the end.
            private static void Postfix(TemperPanel __instance, ItemDrop.ItemData __state)
            {
                if (__instance.selectedItemElement) __instance.selectedItemElement.SetItem(__instance.selectedItemElement._item);
                if (__state == null) return;
                var row = UnityEngine.Object.Instantiate(__instance.itemListPrefab, __instance.itemListRoot);
                row.SetActive(true);
                var element = row.GetComponent<ItemElement>();
                element.SetItem(__state);
                element.index = ItemElement.elements.IndexOf(element);
                element.button.onClick.AddListener(() => { if (!__instance.IsTempering()) __instance.SetSelectedItem(element); });
            }
        }
    }
}

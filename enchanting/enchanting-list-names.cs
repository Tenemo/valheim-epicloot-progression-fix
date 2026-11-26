using System.Text.RegularExpressions;
using EpicLoot_UnityLib;
using HarmonyLib;

namespace EpicLootProgressionFix
{
    // EpicLoot shrinks a name that doesn't fit its enchanting list row's two lines until it does, which took a rune's name
    // down to about 12 points. A rune's row already shows a rune icon with its effect's code, so the row leaves out the
    // name's "Rune: " and the rest fits at a readable size.
    [HarmonyPatch(typeof(MultiSelectItemListElement), nameof(MultiSelectItemListElement.SetItem))]
    internal static class EnchantingListNames
    {
        // After the rarity color the name starts with.
        private static readonly Regex Prefix = new Regex("^((?:<[^>]*>)*)Rune: ");

        // Before the Sacrifice list adds its stars to the name.
        [HarmonyPriority(Priority.First)]
        private static void Postfix(MultiSelectItemListElement __instance)
        {
            var name = __instance.ItemName;
            if (name == null || !RuneStacks.IsRune(__instance.GetListElement()?.GetItem()) || !Prefix.IsMatch(name.text)) return;
            name.text = Prefix.Replace(name.text, "$1", 1);
            // SetItem localized the row first, so the game would write the full name back when it refreshes the
            // interface's labels. The name is already localized, so it leaves that cache.
            Localization.instance.RemoveTextFromCache(name);
        }
    }
}

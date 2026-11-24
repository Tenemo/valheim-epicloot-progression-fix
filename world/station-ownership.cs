using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // Putting an item into a station, or using a door, is sent to the game that owns it, without an answer. When that owner is
    // gone, or no game owns the station, the item is taken and nothing happens. The player who uses a kiln, smelter, oven,
    // fire, cooking station, fermenter, turret, item stand, armor stand, door or chest whose owner is gone now takes it over
    // first, so their own game handles the press. A station another player's game still runs stays with that game: that game
    // keeps writing the station's state until a handover reaches it, and whichever write won would lose or repeat items.
    [HarmonyPatch]
    internal static class StationOwnership
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string method in new[] { "OnAddOre", "OnAddFuel", "OnEmpty" }) yield return AccessTools.Method(typeof(Smelter), method);
            foreach (string method in new[] { "OnAddFoodSwitch", "OnAddFuelSwitch", "OnInteract", "OnUseItem" }) yield return AccessTools.Method(typeof(CookingStation), method);
            foreach (var type in new[] { typeof(Fermenter), typeof(Fireplace), typeof(Turret), typeof(ItemStand) })
            {
                yield return AccessTools.Method(type, "Interact");
                yield return AccessTools.Method(type, "UseItem");
            }
            yield return AccessTools.Method(typeof(ArmorStand), "UseItem");
            yield return AccessTools.Method(typeof(Door), nameof(Door.Interact));
            yield return AccessTools.Method(typeof(Container), nameof(Container.Interact));
        }

        [HarmonyPriority(Priority.First + 2)]
        private static void Prefix(Component __instance, object[] __args)
        {
            var user = __args.OfType<Humanoid>().FirstOrDefault();
            if (!user || user != Player.m_localPlayer) return;
            var view = Traverse.Create(__instance).Field<ZNetView>("m_nview").Value;
            TakeOver(view);
        }

        // This game takes over a station it is about to use when no other game runs it.
        internal static void TakeOver(ZNetView view)
        {
            if (view && view.IsValid() && !view.IsOwner() && OwnerGone(view)) view.ClaimOwnership();
        }

        // Owned by nobody, or by a game that is no longer among the players. A player who is respawning has no character in
        // the list for a while, though their game still runs what it owns, so no owner counts as gone while any player is
        // without a character.
        internal static bool OwnerGone(ZNetView view) => Gone(view.GetZDO().GetOwner());

        internal static bool Gone(long owner)
        {
            if (owner == 0L) return true;
            if (!ZNet.instance || owner == ZDOMan.GetSessionID()) return false;
            return ZNet.instance.GetPlayerList().All(info => !info.m_characterID.IsNone() && info.m_characterID.UserID != owner);
        }
    }
}

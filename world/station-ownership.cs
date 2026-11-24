using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // Putting an item into a station, or using a door, is sent to the game that owns it, without an answer. When that owner is
    // gone, or no game owns the station, the item is taken and nothing happens; when it is another player's game, every
    // press waits for it. The player who uses a kiln, smelter, oven, fire, cooking station, fermenter, turret, item stand,
    // armor stand or door now takes it over first, so their own game puts the item in at once. A chest is taken over only
    // when its owner is gone, because opening it already moves it to the player who opens it.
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
            if (!view || !view.IsValid() || view.IsOwner()) return;
            if (__instance is Container && !OwnerGone(view)) return;
            view.ClaimOwnership();
        }

        // This game takes over a station it is about to load, whoever owned it.
        internal static void TakeOver(ZNetView view)
        {
            if (view && view.IsValid() && !view.IsOwner()) view.ClaimOwnership();
        }

        // Owned by nobody, or by a game that is no longer among the players.
        private static bool OwnerGone(ZNetView view)
        {
            long owner = view.GetZDO().GetOwner();
            return owner == 0L || !ZNet.instance || !ZNet.instance.GetPlayerList().Any(info => info.m_characterID.UserID == owner);
        }
    }
}

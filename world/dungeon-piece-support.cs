using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // A dungeon's pieces load with its generator, but its rooms only after their models have loaded, a second or more later.
    // The game flags every piece it generates to check its support on its first update instead of after the usual 30 s, so
    // banners, benches and stools found no walls on a dungeon's first load and fell apart into loose materials. A loaded
    // piece in a dungeon interior keeps its wear until the dungeon's last room is placed, and while its zone's generator has
    // not loaded yet, which takes a frame or two, for at most 10 s. A dungeon whose rooms never finish, such as one with a
    // room model that failed to load, holds its pieces for at most 2 minutes.
    [HarmonyPatch]
    internal static class DungeonPieceSupport
    {
        private const float GeneratorWaitSeconds = 10f, RoomWaitSeconds = 120f;
        // The game and World Performance's paced placement both keep the saved room list until the last room is placed.
        private static readonly AccessTools.FieldRef<DungeonGenerator, Array> LoadedRooms = AccessTools.FieldRefAccess<DungeonGenerator, Array>("m_loadedRooms");
        private static readonly AccessTools.FieldRef<WearNTear, float> CreateTime = AccessTools.FieldRefAccess<WearNTear, float>("m_createTime");
        private static readonly Dictionary<Vector2s, DungeonGenerator> Generators = new Dictionary<Vector2s, DungeonGenerator>();
        private static readonly HashSet<DungeonGenerator> Unfinished = new HashSet<DungeonGenerator>();

        [HarmonyPostfix, HarmonyPatch(typeof(DungeonGenerator), "Awake")]
        private static void Loaded(DungeonGenerator __instance) => Generators[ZoneSystem.GetZone(__instance.transform.position)] = __instance;

        [HarmonyPrefix, HarmonyPatch(typeof(DungeonGenerator), "OnDestroy")]
        private static void Unloaded(DungeonGenerator __instance)
        {
            var zone = ZoneSystem.GetZone(__instance.transform.position);
            if (Generators.TryGetValue(zone, out var generator) && generator == __instance) Generators.Remove(zone);
            Unfinished.Remove(__instance);
        }

        // Every building piece runs this, so pieces outside interiors return after one height test. Only the piece's owner
        // checks its wear. A piece a player places in this session has no creation time and never waits.
        [HarmonyPrefix, HarmonyPatch(typeof(WearNTear), nameof(WearNTear.UpdateWear))]
        private static bool Wear(WearNTear __instance, float time)
        {
            Vector3 position = __instance.transform.position;
            if (!Character.InInterior(position)) return true;
            var view = GameFields.WearView(__instance);
            float created = CreateTime(__instance);
            if (!view || !view.IsValid() || !view.IsOwner() || created < 0f) return true;
            float waited = time - created;
            if (!Generators.TryGetValue(ZoneSystem.GetZone(position), out var generator) || !generator) return waited > GeneratorWaitSeconds;
            if (!(LoadedRooms(generator) is Array rooms && rooms.Length > 0)) return true;
            if (waited <= RoomWaitSeconds) return false;
            if (Unfinished.Add(generator))
                Debug.LogWarning($"Progression Fix: the dungeon at {generator.transform.position} has not placed all its rooms after {RoomWaitSeconds:0} s; its pieces check their support again.");
            return true;
        }
    }
}

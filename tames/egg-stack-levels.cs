using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // StarLevelSystem can hatch an egg at its quality, and can have a starred parent lay a larger stack of eggs instead of
    // one egg of its level. Its stacks always have quality 1, and the hatch level never arrived: the hatchling's own spawn
    // setup is already queued when the egg asks for its level, and the queue drops the second request, so the hatchling
    // rolled a level as a wild spawn does. With hatching by quality on, a stack keeps the level of the parent that laid it,
    // as a single egg does, and the hatchling takes that level, as live-born young take their parent's.
    // Hens' eggs are the exception: they are all alike at quality 1 and hatch with a level rolled for the spot, as wild
    // spawns there do. Hen eggs laid with a quality become quality 1 wherever they load.
    internal static class EggStackLevels
    {
        private const string ChickenEgg = "ChickenEgg", ChickenEggName = "$item_chicken_egg";
        private static readonly int ChickenEggHash = ChickenEgg.GetStableHashCode();
        private static readonly AccessTools.FieldRef<Procreation, Character> Parent = AccessTools.FieldRefAccess<Procreation, Character>("m_character");
        private static ConfigEntry<bool> stacks, hatchAtQuality;
        private static System.Reflection.MethodInfo storeLevel;

        internal static void Initialize(IntegrationPatches harmony)
        {
            if (!StarLevelSystem.Installed) return;
            var config = StarLevelSystem.Assembly.GetType("StarLevelSystem.common.ValConfig");
            stacks = AccessTools.Field(config, "LootEggsDropIncreaseStacks")?.GetValue(null) as ConfigEntry<bool>;
            hatchAtQuality = AccessTools.Field(config, "EggLevelDeterminedByItemQuality")?.GetValue(null) as ConfigEntry<bool>;
            var breeding = StarLevelSystem.Assembly.GetType("StarLevelSystem.modules.LevelSystem.LevelPatches+SetChildLevel");
            var layEgg = AccessTools.Method(breeding, "SetupEggItem", new[] { typeof(ItemDrop), typeof(Procreation) });
            var hatch = AccessTools.Method(breeding, "ControlEggSpawnLevelInheritance", new[] { typeof(Character), typeof(EggGrow) });
            var modifierType = StarLevelSystem.Assembly.GetType("StarLevelSystem.common.DataObjects+ModifierType");
            storeLevel = modifierType == null ? null : AccessTools.Method(StarLevelSystem.CompositeLazyCache, "GetAndSetLocalCache",
                new[] { typeof(Character), typeof(int), typeof(Dictionary<,>).MakeGenericType(typeof(string), modifierType), typeof(List<string>), typeof(bool) });
            if (stacks == null || hatchAtQuality == null || layEgg == null || hatch == null || storeLevel == null)
                throw new InvalidOperationException("StarLevelSystem's egg stacks or egg hatching levels changed.");
            harmony.Patch(layEgg, postfix: new HarmonyMethod(typeof(EggStackLevels), nameof(KeepParentLevel)));
            harmony.Patch(hatch, prefix: new HarmonyMethod(typeof(EggStackLevels), nameof(HatchAtEggLevel)));
            // Inventories, chests and tombstones read each item here; eggs on the ground read theirs from their own object.
            harmony.Patch(AccessTools.Method(typeof(ItemDrop.ItemData), "Load", new[] { typeof(ZPackage), typeof(ItemDrop.ItemData), typeof(Version.Item) }),
                postfix: new HarmonyMethod(typeof(EggStackLevels), nameof(LoadedItem)));
            harmony.Patch(AccessTools.Method(typeof(ItemDrop), nameof(ItemDrop.LoadFromZDO), new[] { typeof(ItemDrop.ItemData), typeof(ZDO), typeof(int) }),
                postfix: new HarmonyMethod(typeof(EggStackLevels), nameof(LoadedGroundItem)));
        }

        private static bool HenEgg(ItemDrop egg) => Utils.GetPrefabName(egg.gameObject) == ChickenEgg;

        // The level StarLevelSystem gives a single egg, without its chance of an extra level, which only single eggs roll.
        private static void KeepParentLevel(ItemDrop __0, Procreation __1)
        {
            if (!hatchAtQuality.Value || !__0 || !__1) return;
            if (HenEgg(__0)) { __0.SetQuality(1); return; }
            if (!stacks.Value) return;
            var parent = Parent(__1);
            __0.SetQuality(Mathf.Max(__1.m_minOffspringLevel, parent ? parent.GetLevel() : __1.m_minOffspringLevel));
        }

        // Stores the level as StarLevelSystem stores a grown-up young's, so the queued spawn setup applies it instead of a roll.
        private static void HatchAtEggLevel(Character __0, EggGrow __1)
        {
            if (!hatchAtQuality.Value || !__0 || !__1) return;
            var egg = __1.GetComponent<ItemDrop>();
            if (egg && !HenEgg(egg)) storeLevel.Invoke(null, new object[] { __0, egg.m_itemData.m_quality, null, null, true });
        }

        private static void LoadedItem(int __result, ItemDrop.ItemData __1)
        {
            if (__result == ChickenEggHash && __1 != null && __1.m_quality != 1 && hatchAtQuality.Value) __1.m_quality = 1;
        }
        private static void LoadedGroundItem(ItemDrop.ItemData __0)
        {
            if (__0 != null && __0.m_quality != 1 && __0.m_shared?.m_name == ChickenEggName && hatchAtQuality.Value) __0.m_quality = 1;
        }
    }
}

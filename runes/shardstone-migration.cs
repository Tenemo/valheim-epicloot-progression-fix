using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using EpicLoot;
using EpicLoot.GatedItemType;
using EpicLoot.ShardStones;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    [HarmonyPatch]
    internal static class ShardstoneMigration
    {
        private static bool queued, repairing;
        // Off checks drops without EpicLoot data too; only drivers switch it.
        internal static bool SkipPlainDrops = true;
        // Off checks a drop again even when its EpicLoot text is unchanged; only drivers switch it.
        internal static bool RememberCheckedDrops = true;
        private static readonly HashSet<string> RefreshedEffects = new HashSet<string> {
            MagicEffectType.UseAdrenalineAsStamina, MagicEffectType.PerfectDodgeGivesSpeed, MagicEffectType.RestingHealthRegen,
            MagicEffectType.IncreaseMiningDrop, MagicEffectType.IncreaseTreeDrop,
            MagicEffectType.DaySailingSpeed, MagicEffectType.SailingSpeed };
        private static readonly System.Action<Container> SaveContainer = AccessTools.MethodDelegate<System.Action<Container>>(
            AccessTools.Method(typeof(Container), "Save"));
        // The container data revision each owned container was last checked at, so reads between changes cost a lookup.
        private static readonly ConditionalWeakTable<Container, StrongBox<uint>> CheckedRevisions = new ConditionalWeakTable<Container, StrongBox<uint>>();
        private static readonly System.Action<ItemDrop> SaveDrop = AccessTools.MethodDelegate<System.Action<ItemDrop>>(
            AccessTools.Method(typeof(ItemDrop), "Save", System.Type.EmptyTypes));
        private static bool Ready => Plugin.Ready && ZNetScene.instance != null && ObjectDB.instance != null &&
            MagicItemEffectDefinitions.AllDefinitions.Count > 0;

        internal static int Repair(ItemDrop.ItemData item, Inventory destination, Vector3 overflowPosition)
        {
            var magic = item?.GetMagicItem();
            if (!Ready || magic == null || magic.Sockets.Count == 0 || item.m_stack < 1) return 0;
            if (SocketConflicts.Returns(item, magic).Count == 0) return 0;
            // An open socket panel writes its live sockets over the stored copy; judge those, so a compatible panel stays open.
            if (RerollShardstones.SaveOpenSockets(item) && SocketConflicts.Returns(item, magic = item.GetMagicItem()).Count == 0) return 0;
            RerollShardstones.CloseOpenSockets(item);
            var incompatible = SocketConflicts.Returns(item, magic);
            if (incompatible.Count == 0) return 0;
            var returned = new List<ItemDrop.ItemData>();
            foreach (var socket in incompatible)
            {
                var stone = ShardSocketManager.ReconstructShardItem(socket);
                if (stone == null) return 0;
                // A legacy stack shares one saved socket list, so every unit must receive its stone back.
                for (int quantity = 0; quantity < item.m_stack; quantity++) returned.Add(stone.Clone());
            }
            if (!RerollShardstones.Deliver(item, magic, incompatible, returned, destination, overflowPosition)) return 0;
            item.SaveMagicItem(magic);
            RerollShardstones.NotifyReturns(destination);
            return returned.Count;
        }

        internal static bool RefreshValues(ItemDrop.ItemData item, bool panelSaved = false)
        {
            var magic = item?.GetMagicItem();
            if (!Ready || magic == null || magic.Sockets.Count == 0) return false;
            var affected = magic.Sockets.Select(socket => socket != null && socket.ShardType != ShardType.None &&
                RefreshedEffects.Contains(Shards.GetShardEffect(item, socket.ShardType)?.EffectType)).ToArray();
            if (!affected.Any(value => value)) return false;
            // Recompute with EpicLoot's rarity and stacking rules on copies; other saved effects and runes stay intact.
            var preview = new MagicItem { Sockets = magic.Sockets.Select(socket => socket == null ? null :
                new SocketedEffect(socket.Effect, socket.SourcePrefab, socket.SourceRarity) {
                    ShardType = socket.ShardType, StackMultiplier = socket.StackMultiplier }).ToList() };
            ShardSocketManager.RecomputeSocketValues(item, preview);
            var changed = Enumerable.Range(0, affected.Length).Where(index => affected[index] &&
                (magic.Sockets[index].Effect?.EffectType != preview.Sockets[index].Effect?.EffectType ||
                 magic.Sockets[index].Effect?.EffectValue != preview.Sockets[index].Effect?.EffectValue ||
                 magic.Sockets[index].StackMultiplier != preview.Sockets[index].StackMultiplier)).ToArray();
            if (changed.Length == 0) return false;
            // The panel's own save recomputes its live sockets with the same rules and keeps it open.
            if (!panelSaved && RerollShardstones.SaveOpenSockets(item))
            {
                RefreshValues(item, panelSaved: true);
                return true;
            }
            if (OpenSockets.Item == item)
            {
                RerollShardstones.CloseOpenSockets(item);
                return RefreshValues(item, panelSaved: true);
            }
            foreach (int index in changed)
            {
                magic.Sockets[index].Effect = preview.Sockets[index].Effect;
                magic.Sockets[index].StackMultiplier = preview.Sockets[index].StackMultiplier;
            }
            item.SaveMagicItem(magic);
            return true;
        }

        private static int RepairInventory(Inventory inventory, Vector3 position, out bool changed)
        {
            changed = false;
            if (!Ready || repairing || inventory == null) return 0;
            repairing = true;
            try
            {
                int returned = 0;
                bool refreshed = false;
                foreach (var item in inventory.GetAllItems().ToArray())
                {
                    returned += Repair(item, inventory, position);
                    refreshed |= RefreshValues(item);
                }
                if (refreshed) RerollShardstones.NotifyReturns(inventory);
                changed = returned > 0 || refreshed;
                return returned;
            }
            finally { repairing = false; }
        }

        [HarmonyPatch(typeof(Game), "SpawnPlayer"), HarmonyPostfix]
        private static void Spawned() => QueuePlayer(Player.m_localPlayer);

        [HarmonyPatch(typeof(Player), "OnInventoryChanged"), HarmonyPostfix]
        private static void InventoryChanged(Player __instance) => QueuePlayer(__instance);

        private static void QueuePlayer(Player player)
        {
            if (queued || repairing || !Ready || player == null || player != Player.m_localPlayer || Game.instance == null) return;
            queued = true;
            Game.instance.StartCoroutine(RepairPlayer(player));
        }

        private static IEnumerator RepairPlayer(Player player)
        {
            // Let character load, equipment slots and favorites finish before returning anything.
            yield return null;
            queued = false;
            if (player == null || player != Player.m_localPlayer || player.IsDead()) yield break;
            int returned = RepairInventory(player.GetInventory(), player.transform.position + Vector3.up, out _);
            if (returned > 0) player.Message(MessageHud.MessageType.Center, "Returned incompatible shardstones and runes: " + returned + ". Full inventory overflow is on the ground.");
        }

        [HarmonyPatch(typeof(ZNet), "Shutdown"), HarmonyPrefix]
        private static void Leaving() { queued = false; }

        // Crafting and building count nearby chests through GetInventory every frame, so an owned container is repaired once
        // per change of its saved contents, including ones that arrived while another game owned it, instead of on every read.
        [HarmonyPatch(typeof(Container), "GetInventory"), HarmonyPostfix]
        private static void ContainerInventory(Container __instance) => CheckContainer(__instance);

        [HarmonyPatch(typeof(Container), "Load"), HarmonyPostfix]
        private static void ContainerLoaded(Container __instance, bool __result)
        {
            if (__result) CheckContainer(__instance);
        }

        private static void CheckContainer(Container container)
        {
            // AzuCraftyBoxes can hold a chest that has since unloaded; the destroyed object has nothing to repair.
            if (!container || !Ready || repairing) return;
            var view = GameFields.ContainerView(container);
            if (view == null || !view.IsValid() || !view.IsOwner()) return;
            var data = view.GetZDO();
            var checkedRevision = CheckedRevisions.GetValue(container, _ => new StrongBox<uint>(uint.MaxValue));
            if (checkedRevision.Value == data.DataRevision) return;
            RepairInventory(GameFields.ContainerInventory(container), container.transform.position + Vector3.up, out bool changed);
            if (changed) SaveContainer(container);
            checkedRevision.Value = data.DataRevision;
        }

        [HarmonyPatch(typeof(ItemDrop), "Start"), HarmonyPostfix]
        private static void GroundStarted(ItemDrop __instance) => GroundItem(__instance);

        [HarmonyPatch(typeof(ItemDrop), nameof(ItemDrop.Load)), HarmonyPostfix]
        private static void GroundLoaded(ItemDrop __instance) => GroundItem(__instance);

        [HarmonyPatch(typeof(ItemDrop), "SlowUpdate"), HarmonyPostfix]
        private static void GroundUpdated(ItemDrop __instance) => GroundItem(__instance);

        // What an owned drop was last checked with and found to need nothing: its EpicLoot text as loaded and as EpicLoot
        // rewrote it while reading, its quality and stack, and the EpicLoot configuration at the time.
        private sealed class CheckedDrop { internal string Loaded, Read; internal int Quality, Stack, Configuration = -1; }
        private static readonly ConditionalWeakTable<ItemDrop.ItemData, CheckedDrop> CheckedDrops = new ConditionalWeakTable<ItemDrop.ItemData, CheckedDrop>();
        private static int configuration;
        private static bool watchingSettings;

        // The server's EpicLoot configs and synced settings replace the local ones after joining.
        [HarmonyPatch(typeof(MagicItemEffectDefinitions), nameof(MagicItemEffectDefinitions.Initialize)), HarmonyPostfix]
        private static void EffectsChanged() => configuration++;

        [HarmonyPatch(typeof(Shards), nameof(Shards.InitializeShardDefinitions)), HarmonyPostfix]
        private static void ShardsChanged() => configuration++;

        [HarmonyPatch(typeof(GatedItemTypeHelper), nameof(GatedItemTypeHelper.Initialize)), HarmonyPostfix]
        private static void ItemTypesChanged() => configuration++;

        private static void SettingChanged(object sender, SettingChangedEventArgs arguments) => configuration++;

        // EpicLoot's settings, such as its shard stacking mode, which the server syncs after joining.
        private static void WatchSettings()
        {
            if (watchingSettings) return;
            watchingSettings = true;
            Chainloader.PluginInfos[EpicLoot.EpicLoot.PluginId].Instance.Config.SettingChanged += SettingChanged;
        }

        // Runs on every load and slow update of every drop, as when auto pickup checks the drops in reach each physics step, so
        // a drop without EpicLoot data, which has no sockets to repair, returns first. A moving owned drop loads new data every
        // frame, whose EpicLoot text is a new string that EpicLoot would parse again, so a drop whose text, quality, stack and
        // configuration are unchanged since a check that found nothing to do returns before reading its magic.
        private static void GroundItem(ItemDrop __instance)
        {
            var item = __instance.m_itemData;
            string loaded = MagicItemData.RawOf(item);
            if ((SkipPlainDrops && loaded == null) || !Ready || repairing) return;
            var view = __instance.GetComponent<ZNetView>();
            if (view == null || !view.IsValid() || !view.IsOwner()) return;
            WatchSettings();
            var checkedDrop = CheckedDrops.GetValue(item, _ => new CheckedDrop());
            if (RememberCheckedDrops && checkedDrop.Configuration == configuration && checkedDrop.Quality == item.m_quality &&
                checkedDrop.Stack == item.m_stack && (string.Equals(loaded, checkedDrop.Loaded, StringComparison.Ordinal) ||
                string.Equals(loaded, checkedDrop.Read, StringComparison.Ordinal))) return;
            repairing = true;
            try
            {
                int returned = Repair(item, null, __instance.transform.position + Vector3.up);
                if (RefreshValues(item) || returned > 0)
                {
                    SaveDrop(__instance);
                    checkedDrop.Configuration = -1;
                    return;
                }
                checkedDrop.Loaded = loaded;
                checkedDrop.Read = MagicItemData.RawOf(item);
                checkedDrop.Quality = item.m_quality;
                checkedDrop.Stack = item.m_stack;
                checkedDrop.Configuration = configuration;
            }
            finally { repairing = false; }
        }
    }
}

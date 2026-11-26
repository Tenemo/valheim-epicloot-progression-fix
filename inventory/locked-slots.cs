using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace EpicLootProgressionFix
{
    // Ctrl + Alt + right click locks a slot of the player's inventory: a favorited slot that nothing stacks into
    // automatically. Pickups, crafting, Take All, moves from a chest and Quick Stack's restock start or fill another
    // stack, while dragging items onto the slot or out of it works as before.
    internal static partial class PersistentFavorites
    {
        private static readonly Color LockedColor = new Color(.7f, .35f, 1f);
        private static HashSet<Vector2i> lockedSlots = new HashSet<Vector2i>();
        private static readonly AccessTools.FieldRef<InventoryGui, GameObject> DragGo = AccessTools.FieldRefAccess<InventoryGui, GameObject>("m_dragGo");

        private static void InitializeLocks(IntegrationPatches harmony, Assembly assembly)
        {
            harmony.Patch(AccessTools.Method(userConfig, "ToggleSlotFavoriting"), postfix: Patch(nameof(SlotFavoriteToggled)));
            // The game, EpicLoot and AzuCraftyBoxes each pick the stack to fill here, so locked stacks are hidden from all of them.
            foreach (var name in new[] { "FindFreeStackItem", "FindFreeStackSpace" })
                harmony.Patch(AccessTools.Method(typeof(Inventory), name),
                    prefix: new HarmonyMethod(typeof(PersistentFavorites), nameof(HideLockedStacks)) { priority = Priority.First },
                    finalizer: Patch(nameof(ShowLockedStacks)));
            // Take All first puts each item in the cell it had in the chest, which may be a locked stack.
            harmony.Patch(AccessTools.Method(typeof(Inventory), "MoveAll"), prefix: Patch(nameof(StartMoveAll)), finalizer: Patch(nameof(EndMoveAll)));
            harmony.Patch(AccessTools.Method(typeof(Inventory), "AddItem", new[] { typeof(ItemDrop.ItemData), typeof(int), typeof(int), typeof(int), typeof(bool) }),
                prefix: Patch(nameof(KeepMoveAllOutOfLocks)));
            var restock = AccessTools.Method(assembly.GetType("QuickStackStore.RestockModule", true), "ShouldRestockItem");
            if (restock == null) throw new MissingMemberException("Quick Stack restocking changed.");
            harmony.Patch(restock, postfix: Patch(nameof(SkipLockedRestock)));

            var renderer = AccessTools.Method(assembly.GetType("QuickStackStore.BorderRenderer", true), "UpdateGui");
            var config = assembly.GetType("QuickStackStore.QSSConfig+FavoriteConfig", true);
            slotColors = new[] { "BorderColorFavoritedSlot", "BorderColorFavoritedItemOnFavoritedSlot", "BorderColorTrashFlaggedItemOnFavoritedSlot" }
                .Select(name => AccessTools.Field(config, name) ?? throw new MissingMemberException("Quick Stack favorite borders changed.")).ToArray();
            harmony.Patch(renderer, prefix: Patch(nameof(FindLockedBorders)), transpiler: Patch(nameof(LockedBorderColors)));
        }

        private static void LoadLocks(int[][] saved)
        {
            var favorited = (HashSet<Vector2i>)slots.GetValue(playerConfig);
            lockedSlots = new HashSet<Vector2i>(saved.Select(x => new Vector2i(x[0], x[1])).Where(favorited.Contains));
        }

        private static bool Locked(Inventory inventory, Vector2i position) =>
            Active && lockedSlots.Count > 0 && inventory == owner.GetInventory() && lockedSlots.Contains(position);

        // Returns true when the click locked or unlocked a slot, or was taken while favorites are unavailable.
        private static bool LockClick(InventoryGui gui, InventoryGrid grid, UIInputHandler element, ref bool result)
        {
            if (grid != gui.m_playerGrid || Player.m_localPlayer == null || Player.m_localPlayer.IsTeleporting() || DragGo(gui) != null ||
                !(ZInput.GetKey(KeyCode.LeftControl) || ZInput.GetKey(KeyCode.RightControl)) || !(ZInput.GetKey(KeyCode.LeftAlt) || ZInput.GetKey(KeyCode.RightAlt)))
                return false;
            var position = ButtonPosition(grid, element.gameObject);
            if (position == new Vector2i(-1, -1)) return false;
            // Quick Stack's favoriting click returns false so that the game's own right click doesn't use the item.
            result = false;
            if (!Active) return true;
            var favorited = (HashSet<Vector2i>)slots.GetValue(playerConfig);
            if (lockedSlots.Remove(position))
                Player.m_localPlayer.Message(MessageHud.MessageType.Center, "Slot unlocked.");
            else
            {
                lockedSlots.Add(position);
                favorited.Add(position);
                Player.m_localPlayer.Message(MessageHud.MessageType.Center, "Slot locked: new items won't stack into it.");
            }
            Persist();
            return true;
        }

        // Alt + right click on a locked slot removes its favorite, and with it the lock.
        private static void SlotFavoriteToggled(object __instance, Vector2i __0)
        {
            if (CanEdit(__instance) && !((HashSet<Vector2i>)slots.GetValue(playerConfig)).Contains(__0) && lockedSlots.Remove(__0)) Persist();
        }

        // Stacks in locked slots leave the inventory's list for the call; the finalizer puts them back in their places.
        private static readonly List<(int index, ItemDrop.ItemData item)> hidden = new List<(int, ItemDrop.ItemData)>();

        private static void HideLockedStacks(Inventory __instance, List<ItemDrop.ItemData> ___m_inventory)
        {
            if (hidden.Count > 0 || !Active || lockedSlots.Count == 0 || __instance != owner.GetInventory()) return;
            for (int i = ___m_inventory.Count - 1; i >= 0; i--)
                if (lockedSlots.Contains(___m_inventory[i].m_gridPos))
                {
                    hidden.Add((i, ___m_inventory[i]));
                    ___m_inventory.RemoveAt(i);
                }
        }

        private static void ShowLockedStacks(List<ItemDrop.ItemData> ___m_inventory)
        {
            for (int i = hidden.Count - 1; i >= 0; i--) ___m_inventory.Insert(hidden[i].index, hidden[i].item);
            hidden.Clear();
        }

        private static bool movingAll;
        private static void StartMoveAll() => movingAll = true;
        private static void EndMoveAll() => movingAll = false;

        // Refused, Take All adds the item as anywhere else, into another stack or an empty slot.
        private static bool KeepMoveAllOutOfLocks(Inventory __instance, int x, int y, ref bool __result)
        {
            if (!movingAll || __instance.GetItemAt(x, y) == null || !Locked(__instance, new Vector2i(x, y))) return true;
            __result = false;
            return false;
        }

        private static void SkipLockedRestock(ItemDrop.ItemData __0, ref bool __result)
        {
            if (__result && Locked(owner?.GetInventory(), __0.m_gridPos)) __result = false;
        }

        // Quick Stack colors each player-grid border every frame. Its slot colors become the lock color on locked slots
        // where it reads them, so the border is written once a frame with its final color.
        private static FieldInfo[] slotColors;
        private static readonly HashSet<Graphic> lockedBorders = new HashSet<Graphic>();
        private static readonly ConditionalWeakTable<Image, Image> borderOf = new ConditionalWeakTable<Image, Image>();

        private static void FindLockedBorders(Player __0, Inventory __1, List<InventoryElement> __2)
        {
            lockedBorders.Clear();
            if (!Active || lockedSlots.Count == 0 || __0 != owner || __1 != owner.GetInventory()) return;
            int width = __1.GetWidth();
            foreach (var slot in lockedSlots)
            {
                int index = slot.y * width + slot.x;
                if (slot.x < 0 || slot.x >= width || index < 0 || index >= __2.Count) continue;
                var cell = __2[index].m_queued;
                if (!borderOf.TryGetValue(cell, out var border))
                {
                    // Quick Stack adds the border in its first update, so a cell without one is looked up again next frame.
                    var found = cell.transform.Find(BorderName);
                    if (found == null) continue;
                    border = found.GetComponent<Image>();
                    borderOf.Add(cell, border);
                }
                if (border != null) lockedBorders.Add(border);
            }
        }

        private static Color SlotColor(Graphic border, ConfigEntry<Color> color) =>
            lockedBorders.Count > 0 && lockedBorders.Contains(border) ? LockedColor : color.Value;

        private static IEnumerable<CodeInstruction> LockedBorderColors(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var value = AccessTools.PropertyGetter(typeof(ConfigEntry<Color>), nameof(ConfigEntry<Color>.Value));
            var slotColor = AccessTools.Method(typeof(PersistentFavorites), nameof(SlotColor));
            int changed = 0;
            for (int i = 1; i + 1 < code.Count; i++)
            {
                if (code[i].opcode != OpCodes.Ldsfld || !slotColors.Contains(code[i].operand as FieldInfo)) continue;
                // image.color = Config.Value: the border is on the stack, so a copy goes under the setting for SlotColor.
                if (!code[i - 1].IsLdloc() || !code[i + 1].Calls(value)) throw new InvalidOperationException("Quick Stack favorite borders changed.");
                var copy = new CodeInstruction(OpCodes.Dup);
                copy.labels.AddRange(code[i].labels);
                code[i].labels.Clear();
                code.Insert(i++, copy);
                code[i + 1].opcode = OpCodes.Call;
                code[i + 1].operand = slotColor;
                changed++;
            }
            if (changed != slotColors.Length) throw new InvalidOperationException("Quick Stack favorite borders changed.");
            return code;
        }
    }
}

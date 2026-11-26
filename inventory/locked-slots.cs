using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace EpicLootProgressionFix
{
    // Ctrl + Alt + right click locks a slot of the player's inventory, shown with a purple border and a padlock: a favorited slot that nothing stacks into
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
            slotColor = AccessTools.Field(config, "BorderColorFavoritedSlot") ?? throw new MissingMemberException("Quick Stack favorite borders changed.");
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

        // Stacks in locked slots leave the inventory's list for the call; the finalizer of the call that hid them puts them
        // back in their places, so a lookup another mod makes inside the call leaves them hidden.
        private static readonly List<(int index, ItemDrop.ItemData item)> hidden = new List<(int, ItemDrop.ItemData)>();

        private static void HideLockedStacks(Inventory __instance, List<ItemDrop.ItemData> ___m_inventory, out bool __state)
        {
            __state = false;
            if (hidden.Count > 0 || !Active || lockedSlots.Count == 0 || __instance != owner.GetInventory()) return;
            for (int i = ___m_inventory.Count - 1; i >= 0; i--)
                if (lockedSlots.Contains(___m_inventory[i].m_gridPos))
                {
                    hidden.Add((i, ___m_inventory[i]));
                    ___m_inventory.RemoveAt(i);
                }
            __state = hidden.Count > 0;
        }

        private static void ShowLockedStacks(List<ItemDrop.ItemData> ___m_inventory, bool __state)
        {
            if (!__state) return;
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

        // Quick Stack colors each player-grid border every frame. Its favorited-slot color becomes the lock color on locked
        // slots where it reads it, so the border is written once a frame with its final color; a favorited or trash-flagged
        // item keeps Quick Stack's own color. Each locked cell also shows a padlock, switched on or off only when the locked
        // cells change.
        private static FieldInfo slotColor;
        private static readonly HashSet<Graphic> lockedBorders = new HashSet<Graphic>();
        private static readonly ConditionalWeakTable<Image, Image> borderOf = new ConditionalWeakTable<Image, Image>();
        private static HashSet<GameObject> shownPadlocks = new HashSet<GameObject>(), nextPadlocks = new HashSet<GameObject>();
        private const string PadlockName = "LockedSlotPadlock";
        private static Sprite padlock;

        // Quick Stack runs this for every grid; an open chest's grid comes after the bag's, so it leaves the padlocks alone.
        private static void FindLockedBorders(Player __0, Inventory __1, List<InventoryElement> __2)
        {
            lockedBorders.Clear();
            if (__0 == null || __1 != __0.GetInventory()) return;
            nextPadlocks.Clear();
            if (Active && lockedSlots.Count > 0 && __0 == owner && __1 == owner.GetInventory()) FindLockedCells(__1, __2);
            foreach (var shown in shownPadlocks)
                if (shown != null && !nextPadlocks.Contains(shown)) shown.SetActive(false);
            foreach (var next in nextPadlocks)
                if (!shownPadlocks.Contains(next)) next.SetActive(true);
            (shownPadlocks, nextPadlocks) = (nextPadlocks, shownPadlocks);
        }

        private static void FindLockedCells(Inventory inventory, List<InventoryElement> elements)
        {
            int width = inventory.GetWidth();
            foreach (var slot in lockedSlots)
            {
                int index = slot.y * width + slot.x;
                if (slot.x < 0 || slot.x >= width || index < 0 || index >= elements.Count) continue;
                nextPadlocks.Add(Padlock(elements[index]));
                var cell = elements[index].m_queued;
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

        private static GameObject Padlock(InventoryElement element)
        {
            var found = element.transform.Find(PadlockName);
            if (found != null) return found.gameObject;
            var icon = new GameObject(PadlockName, typeof(RectTransform), typeof(Image));
            icon.SetActive(false);
            var rect = (RectTransform)icon.transform;
            rect.SetParent(element.transform, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0f, 1f);
            // On the hotbar row, below the slot's number.
            var binding = element.transform.Find("binding")?.GetComponent<TMP_Text>();
            rect.anchoredPosition = new Vector2(3f, binding != null && binding.enabled ? -19f : -3f);
            rect.sizeDelta = new Vector2(12f, 14f);
            var image = icon.GetComponent<Image>();
            image.sprite = padlock ? padlock : (padlock = DrawPadlock());
            image.raycastTarget = false;
            return icon;
        }

        // A grey padlock with a dark outline, legible on every item icon and rarity background; 12 by 14 units drawn 4x.
        // Top left is the corner no other label uses, apart from the hotbar row's numbers.
        private static Sprite DrawPadlock()
        {
            const int scale = 4, width = 12 * scale, height = 14 * scale;
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, true) { name = PadlockName, wrapMode = TextureWrapMode.Clamp };
            var fill = new Color(.78f, .78f, .78f);
            var outline = new Color(.08f, .08f, .08f);
            float Box(Vector2 p, Vector2 center, Vector2 half, float radius)
            {
                var q = new Vector2(Mathf.Abs(p.x - center.x), Mathf.Abs(p.y - center.y)) - half + new Vector2(radius, radius);
                return new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f)).magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - radius;
            }
            var pixels = new Color[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    var p = new Vector2((x + .5f) / scale, (y + .5f) / scale);
                    var arc = p - new Vector2(6f, 8.2f);
                    float shackle = Mathf.Max(Mathf.Abs(arc.magnitude - 3.2f) - .8f, -arc.y);
                    shackle = Mathf.Min(shackle, Mathf.Min(Box(p, new Vector2(2.8f, 7.6f), new Vector2(.8f, .7f), 0f), Box(p, new Vector2(9.2f, 7.6f), new Vector2(.8f, .7f), 0f)));
                    float shape = Mathf.Min(Box(p, new Vector2(6f, 4.6f), new Vector2(5f, 3.6f), 1.2f), shackle);
                    float keyhole = Mathf.Min((p - new Vector2(6f, 5.2f)).magnitude - 1.1f, Box(p, new Vector2(6f, 3.6f), new Vector2(.45f, 1.3f), 0f));
                    float body = Mathf.Clamp01(.5f - Mathf.Max(shape, -keyhole) * scale);
                    float edge = Mathf.Clamp01(.5f - (shape - .7f) * scale);
                    var color = Color.Lerp(outline, fill, edge > 0f ? body / edge : 0f);
                    color.a = edge * (body > 0f ? 1f : .85f);
                    pixels[y * width + x] = color;
                }
            texture.SetPixels(pixels);
            texture.Apply(true, true);
            return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(.5f, .5f), 100f);
        }

        private static Color SlotColor(Graphic border, ConfigEntry<Color> color) =>
            lockedBorders.Count > 0 && lockedBorders.Contains(border) ? LockedColor : color.Value;

        private static IEnumerable<CodeInstruction> LockedBorderColors(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var value = AccessTools.PropertyGetter(typeof(ConfigEntry<Color>), nameof(ConfigEntry<Color>.Value));
            var lockColor = AccessTools.Method(typeof(PersistentFavorites), nameof(SlotColor));
            int changed = 0;
            for (int i = 1; i + 1 < code.Count; i++)
            {
                if (code[i].opcode != OpCodes.Ldsfld || !Equals(code[i].operand, slotColor)) continue;
                // image.color = Config.Value: the border is on the stack, so a copy goes under the setting for SlotColor.
                if (!code[i - 1].IsLdloc() || !code[i + 1].Calls(value)) throw new InvalidOperationException("Quick Stack favorite borders changed.");
                var copy = new CodeInstruction(OpCodes.Dup);
                copy.labels.AddRange(code[i].labels);
                code[i].labels.Clear();
                code.Insert(i++, copy);
                code[i + 1].opcode = OpCodes.Call;
                code[i + 1].operand = lockColor;
                changed++;
            }
            if (changed != 1) throw new InvalidOperationException("Quick Stack favorite borders changed.");
            return code;
        }
    }
}

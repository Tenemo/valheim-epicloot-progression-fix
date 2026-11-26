using System.Collections.Generic;
using EpicLoot_UnityLib;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace EpicLootProgressionFix
{
    // EpicLoot draws the enchanting table's tab names at 10 points or less in a strip 9 units tall below each icon. The
    // names get the empty space under the icon instead and share one size, the game's 16 points or the largest size at
    // which the longest name fits on one line, centred under the icon in the part of the button the tab column shows.
    [HarmonyPatch(typeof(EnchantingTableUI), "Setup")]
    internal static class EnchantingTabLabels
    {
        private const float MaxSize = 16f, MinSize = 10f, Height = 22f, Bottom = 4f, SideMargin = 4f;

        private static void Postfix(EnchantingTableUI __instance)
        {
            var column = (RectTransform)__instance.TabHandler.transform;
            LayoutRebuilder.ForceRebuildLayoutImmediate(column);
            var columnCorners = new Vector3[4];
            column.GetWorldCorners(columnCorners);
            var labels = new List<TextMeshProUGUI>();
            float size = MaxSize;
            foreach (var tab in __instance.TabHandler.m_tabs)
            {
                if (tab.m_button == null) continue;
                var label = tab.m_button.transform.Find("Text")?.GetComponent<TextMeshProUGUI>();
                if (label == null) continue;
                // The column's mask hides the right end of each button.
                var button = (RectTransform)tab.m_button.transform;
                float left = Mathf.Max(button.rect.xMin, button.InverseTransformPoint(columnCorners[0]).x);
                float right = Mathf.Min(button.rect.xMax, button.InverseTransformPoint(columnCorners[2]).x);
                float width = 2f * (Mathf.Min(button.rect.center.x - left, right - button.rect.center.x) - SideMargin);

                var rect = label.rectTransform;
                rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0f);
                rect.pivot = new Vector2(0.5f, 0f);
                rect.anchoredPosition = new Vector2(0f, Bottom);
                rect.sizeDelta = new Vector2(width, Height);
                label.enableAutoSizing = false;
                label.textWrappingMode = TextWrappingModes.NoWrap;
                label.overflowMode = TextOverflowModes.Overflow;
                label.alignment = TextAlignmentOptions.Center;
                label.fontSize = MaxSize;
                float preferred = label.GetPreferredValues(label.text).x;
                if (preferred > width) size = Mathf.Min(size, MaxSize * width / preferred);
                labels.Add(label);
            }

            size = Mathf.Max(MinSize, Mathf.Floor(size * 4f) / 4f);
            foreach (var label in labels) label.fontSize = size;
        }
    }
}

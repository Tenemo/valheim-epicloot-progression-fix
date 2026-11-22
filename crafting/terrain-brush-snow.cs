using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // In the Deep North the game refuses a hoe brush when the snow at the aimed point is deeper than the player's deep snow
    // build height, and the brush's dirt or paved paint then clears the snow across its whole circle. Treadwell lets
    // Level ground, Pathen and Paved road paint up to 10 m, so one placement on a shallow spot cleared deep snow that only
    // the snow tools may clear. A brush larger than the game's own now needs that shallow snow everywhere it paints.
    internal static class TerrainBrushSnow
    {
        private static FieldInfo activeModule, brushes, radii;
        private static PropertyInfo kind, vanillaRadius, terrainOp, selectedRadius;
        private static readonly AccessTools.FieldRef<Player, Player.PlacementStatus> Status = AccessTools.FieldRefAccess<Player, Player.PlacementStatus>("m_placementStatus");
        private static readonly AccessTools.FieldRef<Player, GameObject> Ghost = AccessTools.FieldRefAccess<Player, GameObject>("m_placementGhost");
        private static readonly List<Heightmap> heightmaps = new List<Heightmap>();
        // The ghost asks every frame; the answer for the same spot and size is reused for a quarter second.
        private static Vector3 lastCenter;
        private static float lastRadius, lastTime = float.NegativeInfinity;
        private static bool lastTooDeep;

        internal static void Initialize(IntegrationPatches harmony)
        {
            if (!PluginIds.TryGet(PluginIds.Treadwell, out var plugin)) return;
            var assembly = plugin.Instance.GetType().Assembly;
            var module = assembly.GetType("Treadwell.RoadFeatureModule", true);
            var binding = AccessTools.Inner(module, "TerrainBrushBinding");
            var selection = assembly.GetType("Treadwell.Core.TerrainRadiusSelection", true);
            activeModule = AccessTools.Field(module, "_activeModule"); brushes = AccessTools.Field(module, "_terrainBrushes"); radii = AccessTools.Field(module, "_terrainRadii");
            kind = binding == null ? null : AccessTools.Property(binding, "Kind");
            vanillaRadius = binding == null ? null : AccessTools.Property(binding, "VanillaRadius");
            terrainOp = binding == null ? null : AccessTools.Property(binding, "TerrainOp");
            selectedRadius = AccessTools.Property(selection, "Radius");
            if (activeModule == null || !typeof(IDictionary).IsAssignableFrom(brushes?.FieldType) || !typeof(IDictionary).IsAssignableFrom(radii?.FieldType) ||
                kind == null || vanillaRadius?.PropertyType != typeof(float) || terrainOp?.PropertyType != typeof(TerrainOp) || selectedRadius?.PropertyType != typeof(float))
                throw new InvalidOperationException("Treadwell's terrain brush sizes changed.");
            harmony.Patch(AccessTools.Method(typeof(Player), "UpdatePlacementGhost"), postfix: new HarmonyMethod(typeof(TerrainBrushSnow), nameof(CheckSnow)));
        }

        // TryPlacePiece updates the ghost with flashGuardStone set right before it reads the status, so a placement always
        // checks the snow afresh.
        private static void CheckSnow(Player __instance, bool flashGuardStone)
        {
            if (__instance != Player.m_localPlayer || Status(__instance) != Player.PlacementStatus.Valid || __instance.GetCurrentBiome() != Heightmap.Biome.DeepNorth) return;
            var ghost = Ghost(__instance);
            var placed = ghost ? ghost.GetComponent<Piece>() : null;
            if (!placed || placed.m_allowedInDeepSnow || !PaintRadius(__instance, out var settings, out float radius)) return;
            var center = ghost.transform.position;
            if (settings.m_halfOffset) { center.x -= .5f; center.z -= .5f; }
            if (flashGuardStone || radius != lastRadius || (center - lastCenter).sqrMagnitude > .0625f || Time.time - lastTime > .25f)
            {
                lastTooDeep = DeepSnow(center, radius, __instance.m_deepSnowBuildHeight);
                lastCenter = center; lastRadius = radius; lastTime = Time.time;
            }
            if (!lastTooDeep) return;
            Status(__instance) = Player.PlacementStatus.DeepSnow;
            placed.SetInvalidPlacementHeightlight(true);
        }

        // The paint circle of the selected brush when Treadwell has made it larger than the game's own.
        private static bool PaintRadius(Player player, out TerrainOp.Settings settings, out float radius)
        {
            settings = null; radius = 0f;
            var module = activeModule.GetValue(null);
            var selected = player.GetBuildTool()?.GetSelectedPiece();
            if (module == null || !selected || !(brushes.GetValue(module) is IDictionary bound) || !(bound[selected] is object binding)) return false;
            var op = (TerrainOp)terrainOp.GetValue(binding);
            float vanilla = (float)vanillaRadius.GetValue(binding);
            if (!op || !op.m_settings.m_paintCleared || vanilla <= 0f || !(radii.GetValue(module) is IDictionary sizes) || !(sizes[kind.GetValue(binding)] is object size)) return false;
            float chosen = (float)selectedRadius.GetValue(size);
            if (chosen <= vanilla + .01f) return false;
            settings = op.m_settings;
            // Treadwell keeps each circle's share of the brush, such as Paved road's 2.2 m paint in its 3 m smoothing.
            radius = settings.m_paintRadius * chosen / vanilla;
            return true;
        }

        // TerrainComp.PaintCleared paints the mask points closer to the centre's point than the radius, by whole points;
        // only Deep North points carry snow in that channel.
        private static bool DeepSnow(Vector3 center, float radius, float limit)
        {
            heightmaps.Clear();
            Heightmap.FindHeightmap(center, radius, heightmaps);
            heightmaps.RemoveAll(map => map.IsDistantLod);
            if (heightmaps.Count == 0) return false;
            float scale = heightmaps[0].m_scale, reach = radius / scale;
            int steps = Mathf.CeilToInt(reach);
            for (int z = -steps; z <= steps; z++)
                for (int x = -steps; x <= steps; x++)
                {
                    if (x * x + z * z >= reach * reach) continue;
                    var point = new Vector3(center.x + x * scale, center.y, center.z + z * scale);
                    foreach (var map in heightmaps)
                    {
                        if (!map.IsPointInside(point)) continue;
                        if (map.GetBiome(point) == Heightmap.Biome.DeepNorth && map.GetCultivationMask(point) > limit) return true;
                        break;
                    }
                }
            return false;
        }
    }
}

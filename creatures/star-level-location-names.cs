using System;
using HarmonyLib;
using Mono.Cecil;
using SoftReferenceableAssets;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // StarLevelSystem 1.34.0 reads location and room names through SoftReference.Name, which Valheim 1.0.30 renamed to name,
    // so its location reset could not build its catalog or preload rooms. While its name readers still make that call, their
    // callers use the same steps with the new name.
    internal static class StarLevelLocationNames
    {
        internal static bool Broken, Applied;

        internal static void Initialize(IntegrationPatches patches)
        {
            Broken = Applied = false;
            if (!StarLevelSystem.Installed || AccessTools.PropertyGetter(typeof(SoftReference<GameObject>), "Name") != null) return;
            bool OldName(MethodReference call) => call.Name == "get_Name" && call.DeclaringType.GetElementType().FullName == "SoftReferenceableAssets.SoftReference`1";
            const string Locations = "StarLevelSystem.Data.LocationResetData", Rooms = "StarLevelSystem.modules.LocationReset.LocationPreload";
            bool locations = RemovedGameCalls.Calls(StarLevelSystem.Assembly, Locations, "SafePrefabName", OldName);
            bool rooms = RemovedGameCalls.Calls(StarLevelSystem.Assembly, Rooms, "SafeName", OldName);
            Broken = locations || rooms;
            if (locations) RemovedGameCalls.Replace(patches, AccessTools.Method(StarLevelSystem.Assembly.GetType(Locations, true), "SafePrefabName", new[] { typeof(ZoneSystem.ZoneLocation) }),
                AccessTools.Method(typeof(StarLevelLocationNames), nameof(LocationName)));
            if (rooms) RemovedGameCalls.Replace(patches, AccessTools.Method(StarLevelSystem.Assembly.GetType(Rooms, true), "SafeName", new[] { typeof(SoftReference<GameObject>) }),
                AccessTools.Method(typeof(StarLevelLocationNames), nameof(RoomName)));
            if (Broken) IntegrationChanges.Defer(() => Applied = true, () => Applied = false);
        }

        private static string LocationName(ZoneSystem.ZoneLocation location)
        {
            try
            {
                if (location.m_prefab.IsValid && !string.IsNullOrEmpty(location.m_prefab.name)) return location.m_prefab.name;
            }
            catch (Exception) { }
            return location.m_prefabName;
        }

        private static string RoomName(SoftReference<GameObject> prefab)
        {
            try
            {
                if (prefab.IsValid && !string.IsNullOrEmpty(prefab.name)) return prefab.name;
            }
            catch (Exception) { }
            return prefab.m_assetID.ToString();
        }
    }
}

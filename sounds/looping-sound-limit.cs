using System.Collections.Generic;
using HarmonyLib;

namespace EpicLootProgressionFix
{
    // The game lets only the nearest few copies of each looping sound play and mutes the rest. It adds a looping sound to that
    // count every time the sound starts and removes it only when its object is destroyed, so a kiln, smelter, windmill or fire
    // that switches on and off is counted once more each time. After a few cycles its own extra entries take every place the
    // limit allows, and the game mutes it and every other sound of its kind, however close. A sound already counted is no
    // longer added again; the limit's own pass, every 16 frames, still decides whether it plays.
    internal static class LoopingSoundLimit
    {
        private static readonly AccessTools.FieldRef<AudioMan, List<ZSFX>> looping = AccessTools.FieldRefAccess<AudioMan, List<ZSFX>>("m_loopingSfx");

        internal static void Initialize(IntegrationPatches patches) =>
            patches.Patch(AccessTools.Method(typeof(AudioMan), "RegisterLoopingSound"),
                prefix: new HarmonyMethod(typeof(LoopingSoundLimit), nameof(Prefix)));

        private static bool Prefix(AudioMan __instance, ZSFX sfx) => !looping(__instance).Contains(sfx);
    }
}

using System;
using EpicLoot.Transformation;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // The Jotun Witch form fights with the creature's own attacks, which dealt the same damage on a first staff as on a fully
    // upgraded and enchanted one, about a tenth of a staff's. Her dodge was an attack that left her open to the hit she dodged,
    // she blocked with that attack's own 12.7 block power instead of her staff's, and casting in the air held her in place.
    // Her blast and bolt now grow with the staff in her hand: they deal BlastFactor and BoltFactor times their base damage,
    // multiplied by how far upgrades and damage enchantments have raised that staff's damage above its base. She blocks and
    // parries with the staff, her dodge is invulnerable for as long as a roll is, and she flies at half speed while casting.
    // EpicLoot's blink replaces the roll entirely, so it trained no Dodge, and other players' games never saw her untouchable:
    // their creatures' hits passed without a perfect dodge. A blink now trains Dodge as a roll does, shares its untouchable
    // time with other games, and pays one perfect dodge per blink, as a roll pays one per roll.
    internal static class HexenFormCombat
    {
        internal const float BlastFactor = 3f, BoltFactor = 2.4f, DodgeInvulnerableSeconds = .5f, CastingFlightSpeed = .5f;
        private static readonly AccessTools.FieldRef<Player, bool> BeenHitWhileDodging = AccessTools.FieldRefAccess<Player, bool>("m_beenHitWhileDodging");
        private static readonly AccessTools.FieldRef<HexenForm, Player> FormPlayer = AccessTools.FieldRefAccess<HexenForm, Player>("_player");
        private static readonly AccessTools.FieldRef<HexenForm, ItemDrop.ItemData> Blast = AccessTools.FieldRefAccess<HexenForm, ItemDrop.ItemData>("_blast");
        private static readonly AccessTools.FieldRef<HexenForm, ItemDrop.ItemData> Bolt = AccessTools.FieldRefAccess<HexenForm, ItemDrop.ItemData>("_bolt");
        private static readonly AccessTools.FieldRef<HexenForm, ItemDrop.ItemData>[] Dodges =
            { AccessTools.FieldRefAccess<HexenForm, ItemDrop.ItemData>("_dodgeLeft"), AccessTools.FieldRefAccess<HexenForm, ItemDrop.ItemData>("_dodgeRight"),
              AccessTools.FieldRefAccess<HexenForm, ItemDrop.ItemData>("_dodgeUp"), AccessTools.FieldRefAccess<HexenForm, ItemDrop.ItemData>("_dodgeDown") };
        private static float dodgeStarted = float.MinValue;
        // A dodge press during a blink starts no new attack, so only a new blink restarts the untouchable time.
        private static Attack dodgeAttack;

        internal static void Initialize(IntegrationPatches harmony)
        {
            var self = typeof(HexenFormCombat);
            harmony.Patch(AccessTools.Method(typeof(ItemDrop.ItemData), nameof(ItemDrop.ItemData.GetDamage), new[] { typeof(int), typeof(float) }),
                postfix: new HarmonyMethod(self, nameof(GrowWithStaff)) { priority = Priority.Last });
            harmony.Patch(AccessTools.Method(typeof(Humanoid), "GetCurrentBlocker"), postfix: new HarmonyMethod(self, nameof(BlockWithStaff)));
            harmony.Patch(AccessTools.Method(typeof(Humanoid), "GetAttackSpeedFactorMovement"), postfix: new HarmonyMethod(self, nameof(FlyWhileCasting)));
            harmony.Patch(AccessTools.Method(typeof(HexenForm), "Dodge"), postfix: new HarmonyMethod(self, nameof(DodgeStarted)));
            harmony.Patch(AccessTools.Method(typeof(Player), nameof(Player.IsDodgeInvincible)), postfix: new HarmonyMethod(self, nameof(DodgeInvulnerable)));
            harmony.Patch(AccessTools.Method(typeof(Player), "UpdateDodge"), prefix: new HarmonyMethod(self, nameof(RememberPerfectDodge)), postfix: new HarmonyMethod(self, nameof(ShareBlink)));
        }

        private static HexenForm ActiveForm(Character character) =>
            character is Player && HexenForm.TryGet(character, out var form) && form.Active ? form : null;

        // How far upgrades and damage enchantments have raised the staff's damage above its base.
        internal static float StaffGrowth(ItemDrop.ItemData staff)
        {
            if (staff == null || staff.m_shared.m_skillType != Skills.SkillType.ElementalMagic) return 1f;
            float baseDamage = staff.m_shared.m_damages.GetTotalDamage();
            return baseDamage > 0f ? Mathf.Max(1f, staff.GetDamage().GetTotalDamage() / baseDamage) : 1f;
        }

        // Attacks are computed by the player who makes them, so only the local witch's own attack items change.
        private static void GrowWithStaff(ItemDrop.ItemData __instance, ref HitData.DamageTypes __result)
        {
            var form = ActiveForm(Player.m_localPlayer);
            if (form == null) return;
            float factor = __instance == Blast(form) ? BlastFactor : __instance == Bolt(form) ? BoltFactor : 0f;
            if (factor > 0f) __result.Modify(factor * StaffGrowth(GameFields.RightItem(Player.m_localPlayer)));
        }

        private static bool IsWitchItem(HexenForm form, ItemDrop.ItemData item)
        {
            if (item == null) return false;
            if (item == Blast(form) || item == Bolt(form)) return true;
            foreach (var dodge in Dodges) if (item == dodge(form)) return true;
            return false;
        }

        private static void BlockWithStaff(Humanoid __instance, ref ItemDrop.ItemData __result)
        {
            var form = ActiveForm(__instance);
            var staff = form != null ? GameFields.RightItem(__instance) : null;
            if (staff != null && IsWitchItem(form, __result)) __result = staff;
        }

        private static void FlyWhileCasting(Humanoid __instance, ref float __result)
        {
            if (__result >= CastingFlightSpeed || !__instance.IsFlying()) return;
            var form = ActiveForm(__instance);
            var weapon = form != null ? GameFields.CurrentAttack(__instance) is Attack attack ? GameFields.AttackWeapon(attack) : null : null;
            if (weapon != null && (weapon == Blast(form) || weapon == Bolt(form))) __result = CastingFlightSpeed;
        }

        private static void DodgeStarted(HexenForm __instance)
        {
            var player = FormPlayer(__instance);
            if (player != Player.m_localPlayer || !(GameFields.CurrentAttack(player) is Attack attack)) return;
            var weapon = GameFields.AttackWeapon(attack);
            if (ReferenceEquals(attack, dodgeAttack)) return;
            foreach (var dodge in Dodges)
                if (weapon == dodge(__instance))
                {
                    dodgeAttack = attack; dodgeStarted = Time.time;
                    BeenHitWhileDodging(player) = false;
                    // The same Dodge training a roll's key press gives.
                    player.GetSkills().RaiseSkill(Skills.SkillType.Dodge, .1f);
                }
        }

        private static bool InBlink(Player player) =>
            Time.time - dodgeStarted <= DodgeInvulnerableSeconds && ActiveForm(player) != null && player.InAttack();

        // Your own game answers for your character; other games read what ShareBlink shares.
        private static void DodgeInvulnerable(Player __instance, ref bool __result)
        {
            if (!__result && __instance == Player.m_localPlayer) __result = InBlink(__instance);
        }

        // The game clears a roll's perfect dodge whenever no roll is playing, which during a blink is every frame.
        private static void RememberPerfectDodge(Player __instance, out bool __state) => __state = BeenHitWhileDodging(__instance);

        // Another game's attack reads whether you are untouchable from your character's shared data, where the game writes only rolls.
        private static void ShareBlink(Player __instance, bool __state)
        {
            if (__instance != Player.m_localPlayer) return;
            if (__state && InBlink(__instance)) BeenHitWhileDodging(__instance) = true;
            var view = GameFields.CharacterView(__instance);
            var zdo = view ? view.GetZDO() : null;
            bool untouchable = __instance.IsDodgeInvincible();
            if (zdo != null && zdo.GetBool(ZDOVars.s_dodgeinv) != untouchable) zdo.Set(ZDOVars.s_dodgeinv, untouchable);
        }
    }
}

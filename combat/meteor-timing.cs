using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using EpicLoot.MagicItemEffects.Shards;
using EpicLoot.src.Magic.MagicItemEffects.Helpers;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // EpicLoot calls the Yagluth meteor on the hit that fills its charge unless the target is dead, but a creature counts as
    // dead only from its next physics step, so the killing hit called it too. Each arrow, bolt or staff projectile is a hit
    // of its own, so the first of a shot's projectiles called it before the next one killed the target. The meteor now waits
    // until the rest of the shot has landed and its hits on creatures another game runs are confirmed, and keeps its full
    // charge for the next hit when the attack killed the target. A swing or staff hit on a creature another game runs has no
    // confirmation, and its health changes here only when that game's update arrives, so the meteor waits for that instead.
    internal static class MeteorTiming
    {
        // A shot's projectiles reach one target within a physics step or two of each other. One that missed keeps flying,
        // so the wait for it is short; a confirmation normally returns within a round trip. A creature's health comes back with
        // that game's next update of it, which a busy game sends later.
        private const float FlightWait = .1f, ConfirmationWait = 1f, HealthWait = 2f, KillMemory = 15f;

        internal sealed class Burst
        {
            internal readonly List<Projectile> Projectiles = new List<Projectile>();
        }

        private sealed class Call
        {
            internal Player Player;
            internal Character Target;
            internal ZDOID TargetId;
            internal Vector3 Spot;
            internal float Fire, Started, Health;
            internal Burst Burst;
            // Run by another game and not confirmed: the hit shows here only in the health that game sends back.
            internal bool Remote;
        }

        private static readonly ConditionalWeakTable<Projectile, Burst> Bursts = new ConditionalWeakTable<Projectile, Burst>();
        private static readonly List<Call> Calls = new List<Call>();
        private static readonly Dictionary<ZDOID, float> Kills = new Dictionary<ZDOID, float>();
        private static readonly AccessTools.FieldRef<int> Charges = AccessTools.StaticFieldRefAccess<int>(
            AccessTools.Field(typeof(MeteorSummoner), "_charges") ?? throw new InvalidOperationException("EpicLoot's meteor charge moved."));
        private static readonly AccessTools.FieldRef<Projectile, bool> DidHit = AccessTools.FieldRefAccess<Projectile, bool>("m_didHit");
        private static Action<Player, Character, float> summon;
        private static Action<Player> showCharge;
        private static Burst firing;
        private static bool releasing;
        private static float nextForget;

        // The shot of the projectile whose impact is running, for the hits it deals.
        internal static Burst Landing { get; private set; }

        internal static void Initialize(IntegrationPatches harmony)
        {
            var self = typeof(MeteorTiming);
            MethodInfo Required(Type type, string method) =>
                AccessTools.Method(type, method) ?? throw new InvalidOperationException("Meteor timing hook moved: " + type.Name + "." + method);
            var summonMeteor = Required(typeof(MeteorSummoner), "SummonMeteor");
            summon = AccessTools.MethodDelegate<Action<Player, Character, float>>(summonMeteor);
            showCharge = AccessTools.MethodDelegate<Action<Player>>(Required(typeof(MeteorSummoner), "ShowIndicator"));
            harmony.Patch(Required(typeof(Attack), "FireProjectileBurst"),
                prefix: new HarmonyMethod(self, nameof(Fire)), finalizer: new HarmonyMethod(self, nameof(Fired)));
            harmony.Patch(Required(typeof(Projectile), nameof(Projectile.Setup)), postfix: new HarmonyMethod(self, nameof(Launched)));
            harmony.Patch(Required(typeof(Projectile), nameof(Projectile.OnHit)),
                prefix: new HarmonyMethod(self, nameof(Impact)) { priority = Priority.First }, finalizer: new HarmonyMethod(self, nameof(Impacted)));
            harmony.Patch(summonMeteor, prefix: new HarmonyMethod(self, nameof(Hold)) { priority = Priority.First });
        }

        internal static Burst Of(Projectile projectile) => projectile && Bursts.TryGetValue(projectile, out var burst) ? burst : null;

        // A confirmed hit that killed the creature another game runs.
        internal static void Killed(ZDOID target)
        {
            if (target != ZDOID.None) Kills[target] = Time.time;
        }

        private static void Fire(Attack __instance, out Burst __state)
        {
            __state = firing;
            firing = GameFields.AttackCharacter(__instance) is Player player && player == Player.m_localPlayer && !HitSource.IsBonusHit ? new Burst() : null;
        }

        private static Exception Fired(Exception __exception, Burst __state)
        {
            firing = __state;
            return __exception;
        }

        private static void Launched(Projectile __instance, Character owner)
        {
            if (firing == null || releasing || owner != Player.m_localPlayer) return;
            Bursts.Remove(__instance);
            Bursts.Add(__instance, firing);
            firing.Projectiles.Add(__instance);
        }

        private static void Impact(Projectile __instance, out Burst __state)
        {
            __state = Landing;
            Landing = Of(__instance);
        }

        private static Exception Impacted(Exception __exception, Burst __state)
        {
            Landing = __state;
            return __exception;
        }

        // EpicLoot has already spent the charge when it calls this.
        private static bool Hold(Player __0, Character __1, float __2)
        {
            if (releasing) return true;
            bool replayed = RangedHitConfirmation.Replayed(__1, out var replayedBurst, out var replayedId, out bool replayedKill);
            var call = new Call { Player = __0, Target = __1, Fire = __2, Started = Time.time,
                TargetId = replayed ? replayedId : __1 ? __1.GetZDOID() : ZDOID.None,
                Spot = replayed || __1 ? RangedHitConfirmation.Center(__1) : Vector3.zero,
                Burst = replayed ? replayedBurst : Landing };
            if (replayedKill || Dead(call)) { Keep(call); return false; }
            var view = !replayed && __1 ? __1.GetComponent<ZNetView>() : null;
            call.Remote = view && view.IsValid() && !view.IsOwner();
            if (call.Remote) call.Health = __1.GetHealth();
            else if (call.Burst == null) return true;
            Calls.Add(call);
            return false;
        }

        internal static void Tick()
        {
            if (Kills.Count > 0 && Time.time >= nextForget)
            {
                nextForget = Time.time + 2f;
                float forget = Time.time - KillMemory;
                foreach (var target in Kills.Where(kill => kill.Value < forget).Select(kill => kill.Key).ToArray()) Kills.Remove(target);
            }
            for (int index = 0; index < Calls.Count;)
            {
                var call = Calls[index];
                float waited = Time.time - call.Started;
                if (waited < FlightWait && call.Burst != null && call.Burst.Projectiles.Any(projectile => projectile && !DidHit(projectile)) ||
                    waited < ConfirmationWait && RangedHitConfirmation.Confirming(call.Burst) ||
                    waited < HealthWait && call.Remote && call.Target && call.Target.GetHealth() >= call.Health) { index++; continue; }
                Calls.RemoveAt(index);
                if (!call.Player || call.Player != Player.m_localPlayer) continue;
                if (Dead(call)) { Keep(call); continue; }
                releasing = true;
                try { RangedHitConfirmation.WithCenter(call.Target, call.Spot, () => summon(call.Player, call.Target, call.Fire)); }
                finally { releasing = false; }
            }
        }

        private static bool Dead(Call call) => !call.Target || call.Target.IsDead() || call.Target.GetHealth() <= 0f || Kills.ContainsKey(call.TargetId);

        private static void Keep(Call call)
        {
            if (!call.Player || call.Player != Player.m_localPlayer) return;
            Charges() = MeteorSummoner.MaxChargeCount;
            showCharge(call.Player);
        }
    }
}

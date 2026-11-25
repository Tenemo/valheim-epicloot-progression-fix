using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace EpicLootProgressionFix
{
    internal static class SummonOwnership
    {
        private const string SummonerKey = Plugin.Id + ".summoner";
        private const string StaffKey = Plugin.Id + ".summoning-staff";
        // The ZDO's string-keyed reads hash the key on every call; bars ask these of every tamed creature each frame.
        private static readonly int SummonerHash = SummonerKey.GetStableHashCode(), StaffHash = StaffKey.GetStableHashCode(),
            RaisedByHash = "el-sumby".GetStableHashCode(), SpiritHash = "el-spirit".GetStableHashCode();
        internal const string SkeletonStaff = "StaffSkeleton", SpiritStaff = "StaffSpiritCaller";
        private static readonly Dictionary<int, string> StaffTypes = new Dictionary<string, string>
        {
            ["Skeleton_Friendly"] = SkeletonStaff,
            ["Bjorn_spiritcaller"] = SpiritStaff,
            ["Moose_spiritcaller"] = SpiritStaff,
            ["Wolf_spiritcaller"] = SpiritStaff,
            ["Boar_spiritcaller"] = SpiritStaff,
            ["staff_greenroots_tentaroot"] = "StaffGreenRoots",
            ["Troll_Summoned"] = "StaffRedTroll"
        }.ToDictionary(pair => pair.Key.GetStableHashCode(), pair => pair.Value);

        internal static void Initialize(IntegrationPatches harmony)
        {
            // SetupAoe receives every created character, including spawns that have no accompanying AOE.
            harmony.Patch(AccessTools.Method(typeof(SpawnAbility), "SetupAoe"),
                postfix: new HarmonyMethod(typeof(SummonOwnership), nameof(RecordCreation)));
            harmony.Patch(AccessTools.Method(typeof(MonsterAI), nameof(MonsterAI.SetFollowTarget)),
                postfix: new HarmonyMethod(typeof(SummonOwnership), nameof(RememberFollow)));
            harmony.Patch(AccessTools.Method(typeof(Tameable), "UnsummonMaxInstances"),
                transpiler: new HarmonyMethod(typeof(SummonOwnership), nameof(ShareSpiritLimit)));
            harmony.Patch(AccessTools.Method(typeof(Tameable), "UnsummonMaxInstances"),
                transpiler: new HarmonyMethod(typeof(SummonOwnership), nameof(ExplainLimit)));
            harmony.Patch(AccessTools.Method(typeof(Tameable), "UnsummonMaxInstances"),
                transpiler: new HarmonyMethod(typeof(SummonOwnership), nameof(SkipReleaseCensusLog)));
            harmony.Patch(AccessTools.Method(typeof(SpawnAbility), nameof(SpawnAbility.Setup)),
                prefix: new HarmonyMethod(typeof(SummonOwnership), nameof(RemoveSharedLimit)));
        }

        // The game also refuses a summon while as many of its kind as the staff allows are loaded, whoever cast them, so other
        // players' summons anywhere nearby blocked a cast. A player's summons count only against their own limit: the game's
        // follower limit for tamed summons, which holds from the first cast when a level-up setting needs no skill, or the one
        // TrollstavSummons keeps per caster for trolls and roots. Set before Setup starts the summoning, which checks at once.
        private static void RemoveSharedLimit(SpawnAbility __instance, Character owner)
        {
            if (owner is Player && __instance.m_levelUpSettings != null && __instance.m_levelUpSettings.Any(setting => setting.m_skillLevel <= 0) &&
                (TrollstavSummons.LimitsPerCaster(__instance) || __instance.m_commandOnSpawn && __instance.m_spawnPrefab.All(prefab => prefab && prefab.GetComponent<Tameable>())))
                __instance.m_maxSpawned = 0;
        }

        // The game's follower limit counts each creature name apart, and the names the summon lists as blockers; all Spirit
        // Caller animals count as one kind. Valheim 1.0.30:
        // if (character.m_name == m_character.m_name || m_character.m_summonNameBlockers.Contains(character.m_name)) ...
        private static IEnumerable<CodeInstruction> ShareSpiritLimit(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var name = AccessTools.Field(typeof(Character), nameof(Character.m_name));
            var equality = AccessTools.Method(typeof(string), "op_Equality", new[] { typeof(string), typeof(string) });
            var sites = Enumerable.Range(4, Math.Max(0, code.Count - 4)).Where(index => code[index].Calls(equality) && code[index - 1].LoadsField(name) &&
                code[index - 2].LoadsField(AccessTools.Field(typeof(Tameable), "m_character")) && code[index - 3].IsLdarg(0) && code[index - 4].LoadsField(name)).ToList();
            if (sites.Count != 1) throw new InvalidOperationException("The native summon-limit census changed.");
            foreach (int index in new[] { sites[0] - 4, sites[0] - 1 })
            {
                code[index].opcode = OpCodes.Call;
                code[index].operand = AccessTools.Method(typeof(SummonOwnership), nameof(SummonKind));
            }
            return code;
        }

        private static string SummonKind(Character character) =>
            StaffFor(GameFields.CharacterView(character)?.GetZDO()) == SpiritStaff ? SpiritStaff : character.m_name;

        // The game shows its notice after it has already sent the oldest summon away for the new one, but words it as if the
        // cast was refused. Spirit Caller animals and Dead Raiser skeletons say what happened; other summons keep the game's text.
        private static IEnumerable<CodeInstruction> ExplainLimit(IEnumerable<CodeInstruction> instructions) =>
            Transpilers.CallInstead(instructions, instruction => instruction.LoadsField(AccessTools.Field(typeof(Tameable), nameof(Tameable.m_maxSummonReached))),
                AccessTools.Method(typeof(SummonOwnership), nameof(LimitNotice)), 1, "The native summon-limit notice changed.");

        // Each census also formats every loaded character's name into a developer log line, which ZLog.DevLog writes only in
        // a development build. That line is built only when it is written; the names come from UnityEngine.Object.ToString,
        // which Character, Humanoid and Player don't override, and the blocker list is never null, so nothing else changes.
        private static IEnumerable<CodeInstruction> SkipReleaseCensusLog(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            int start = code.FindIndex(instruction => instruction.opcode == OpCodes.Ldstr && instruction.operand is string text && text.StartsWith("Summon Name: {0}", StringComparison.Ordinal));
            var log = AccessTools.Method(typeof(ZLog), nameof(ZLog.DevLog));
            int end = code.FindIndex(instruction => instruction.Calls(log));
            if (start < 0 || end <= start || end + 1 >= code.Count || code.FindLastIndex(instruction => instruction.Calls(log)) != end ||
                code.Skip(start).Take(end - start + 1).Any(instruction => instruction.labels.Count > 0 && instruction != code[start] || instruction.Branches(out _)))
                throw new InvalidOperationException("The native summon-limit log changed.");
            var skip = generator.DefineLabel();
            code[end + 1].labels.Add(skip);
            var check = new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(Debug), nameof(Debug.isDebugBuild)));
            check.MoveLabelsFrom(code[start]);
            code.InsertRange(start, new[] { check, new CodeInstruction(OpCodes.Brfalse, skip) });
            return code;
        }

        private static string LimitNotice(Tameable tame)
        {
            var data = tame.GetComponent<ZNetView>()?.GetZDO();
            string staff = StaffFor(data);
            int limit = data?.GetInt(ZDOVars.s_maxInstances) ?? 0;
            if (limit < 1 || staff != SpiritStaff && staff != SkeletonStaff) return tame.m_maxSummonReached;
            return staff == SpiritStaff ? $"Your Spirit Caller holds {limit} {(limit == 1 ? "animal" : "animals")}, so your oldest one left."
                : $"Your Dead Raiser holds {limit} {(limit == 1 ? "skeleton" : "skeletons")}, so your oldest one left.";
        }

        private static void RecordCreation(Character __0, Character ___m_owner, ItemDrop.ItemData ___m_weapon)
        {
            if (!(___m_owner is Player player) || ___m_weapon?.m_dropPrefab == null) return;
            var view = __0 ? GameFields.CharacterView(__0) : null;
            if (!view || !view.IsValid() || !view.IsOwner() || !StaffTypes.ContainsKey(view.GetZDO().GetPrefab())) return;
            view.GetZDO().Set(SummonerKey, player.GetPlayerID());
            view.GetZDO().Set(StaffKey, ___m_weapon.m_dropPrefab.name);
        }

        private static void RememberFollow(MonsterAI __instance, GameObject __0)
        {
            var player = __0 ? __0.GetComponent<Player>() : null;
            if (player) TryGet(__instance.GetComponent<Character>(), out _, out _, player);
        }

        // Dead Raiser skeletons, Spirit Caller animals and Fylgja spirits pick enemies, follow, keep pace and heal by the same rules.
        internal static bool IsFollower(Character character)
        {
            var view = character ? GameFields.CharacterView(character) : null;
            if (!character || !character.IsTamed() || !view || !view.IsValid()) return false;
            var data = view.GetZDO();
            return StaffTypes.TryGetValue(data.GetPrefab(), out var staff) ? staff == SkeletonStaff || staff == SpiritStaff : data.GetLong(SpiritHash, 0L) != 0;
        }

        // Followers and the tames that fight by their rules, read in one pass: the AI hooks ask this of every creature each frame.
        internal enum Companion { None, Follower, Tame }
        internal static Companion CompanionOf(Character character)
        {
            if (!character || !character.IsTamed()) return Companion.None;
            var view = GameFields.CharacterView(character);
            if (!view || !view.IsValid()) return Companion.None;
            var data = view.GetZDO();
            if (StaffTypes.TryGetValue(data.GetPrefab(), out var staff)) return staff == SkeletonStaff || staff == SpiritStaff ? Companion.Follower : Companion.None;
            if (data.GetLong(SpiritHash, 0L) != 0) return Companion.Follower;
            // Shardstone bats and Hel's Harvest raises keep their own rules.
            if (SummonedBats.IsBat(data) || data.GetLong(RaisedByHash, 0L) != 0) return Companion.None;
            return character.GetBaseAI() is MonsterAI ? Companion.Tame : Companion.None;
        }

        // EpicLoot records the player whose Fylgja's Bond summoned the spirit.
        internal static bool IsFylgjaSpirit(ZDO data) => data != null && data.GetLong(SpiritHash, 0L) != 0;
        internal static bool IsFylgjaSpirit(Character character)
        {
            var view = character ? GameFields.CharacterView(character) : null;
            return view && view.IsValid() && IsFylgjaSpirit(view.GetZDO());
        }

        internal static bool TryGet(Character character, out long summoner, out string staff, Player following = null)
        {
            summoner = 0; staff = null;
            var view = character ? GameFields.CharacterView(character) : null;
            if (!view || !view.IsValid() || !StaffTypes.TryGetValue(view.GetZDO().GetPrefab(), out string expected)) return false;
            var data = view.GetZDO();
            summoner = data.GetLong(SummonerHash);
            staff = data.GetString(StaffHash);
            if (summoner != 0) return !string.IsNullOrEmpty(staff);
            if (!IsFollower(character)) return false;
            string name = data.GetString(ZDOVars.s_follow);
            if (!string.IsNullOrEmpty(name))
            {
                var players = Player.GetAllPlayers().Where(player => player.GetPlayerName() == name).Take(2).ToArray();
                if (players.Length != 1 || following && following != players[0]) return false;
                following = players[0];
            }
            if (!following)
            {
                // A player who logged out leaves the follow target destroyed but not null.
                var followed = character.GetComponent<MonsterAI>()?.GetFollowTarget();
                following = followed ? followed.GetComponent<Player>() : null;
            }
            if (!following) return false;
            summoner = following.GetPlayerID(); staff = expected;
            if (view.IsOwner())
            {
                data.Set(SummonerKey, summoner);
                data.Set(StaffKey, staff);
            }
            return true;
        }

        // A creature a player summoned: with a staff, one of the bats a shardstone calls, or one EpicLoot records as a player's,
        // such as a Spirit Animal. The game also counts most of them as tamed.
        internal static bool IsPlayerSummon(Character character)
        {
            var view = character ? GameFields.CharacterView(character) : null;
            return IsPlayerSummon(view && view.IsValid() ? view.GetZDO() : null);
        }
        internal static bool IsPlayerSummon(ZDO data) =>
            data != null && (StaffFor(data) != null || SummonedBats.SummonerId(data) != 0 || data.GetLong(RaisedByHash, 0L) != 0 || data.GetLong(SpiritHash, 0L) != 0);
        // A summon of the local player other than a shardstone bat: a staff summon, a Hel's Harvest raise or a Spirit Animal.
        // A caller that has just found the character is no bat says so instead of having it looked up again.
        internal static bool OwnSummon(Character character, bool notBat = false)
        {
            var player = Player.m_localPlayer;
            if (!player || !character || !character.IsTamed() || !notBat && SummonedBats.IsBat(character)) return false;
            var data = GameFields.CharacterView(character).GetZDO();
            long id = player.GetPlayerID();
            // A tamed creature's view is valid, so TryGet can only find a record on a staff's kind of creature.
            return data.GetLong(RaisedByHash, 0L) == id || data.GetLong(SpiritHash, 0L) == id ||
                StaffTypes.ContainsKey(data.GetPrefab()) && TryGet(character, out long summoner, out _) && summoner == id;
        }
        internal static Player Summoner(Character character)
        {
            var view = character ? GameFields.CharacterView(character) : null;
            long spirit = view && view.IsValid() ? view.GetZDO().GetLong(SpiritHash, 0L) : 0L;
            if (spirit != 0) return Player.GetPlayer(spirit);
            return TryGet(character, out long player, out _) ? Player.GetPlayer(player) : null;
        }
        // The player who summoned any kind of player summon, or 0. The Trollstav's troll is the one untamed summon.
        internal static long SummonerId(Character character)
        {
            long bat = SummonedBats.SummonerId(character);
            if (bat != 0 || !character) return bat;
            if (!character.IsTamed()) return TryGet(character, out long caster, out string staff) && staff == TrollstavSummons.Staff ? caster : 0;
            var data = GameFields.CharacterView(character).GetZDO();
            long raised = data.GetLong(RaisedByHash, 0L);
            if (raised != 0) return raised;
            long spirit = data.GetLong(SpiritHash, 0L);
            if (spirit != 0) return spirit;
            return StaffTypes.ContainsKey(data.GetPrefab()) && TryGet(character, out long summoner, out _) ? summoner : 0;
        }
        private static readonly HashSet<string> Staffs = new HashSet<string>(StaffTypes.Values);
        internal static bool IsStaff(string prefab) => prefab != null && Staffs.Contains(prefab);
        internal static string StaffFor(ZDO data) => data != null && StaffTypes.TryGetValue(data.GetPrefab(), out var staff) ? staff : null;
        internal static bool Recorded(ZDO data, long player, string staff) => data.GetLong(SummonerHash) == player && data.GetString(StaffHash) == staff;
        internal static bool Unrecorded(ZDO data) => data.GetLong(SummonerHash) == 0;
    }
}

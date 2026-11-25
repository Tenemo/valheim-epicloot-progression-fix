using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using EpicLoot.MagicItemEffects;
using HarmonyLib;
using Mono.Cecil;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // EpicLoot 0.15.6 records a bound spirit animal through ZDOExtraData.GetData's list form, which Valheim 1.0.30 replaced,
    // so binding an animal to Fylgja's Bond failed. While SpiritRecord.Capture still makes that call, its caller records the
    // animal through the same steps with the new form.
    internal static class SpiritRecordCapture
    {
        internal static bool Broken, Applied;
        private const string Record = "EpicLoot.MagicItemEffects.SpiritAnimal/SpiritRecord";
        private static Type recordType;
        private static MethodInfo copy, blocked;
        private static FieldInfo floats, vectors, rotations, integers, longs, texts, arrays;
        private static readonly AccessTools.FieldRef<HashSet<int>> SessionOnly = AccessTools.StaticFieldRefAccess<HashSet<int>>(AccessTools.Field(typeof(ZDOExtraData), "s_sessionOnly"));
        private static readonly AccessTools.FieldRef<ZSyncAnimation, int[]> BoolHashes = AccessTools.FieldRefAccess<ZSyncAnimation, int[]>("m_boolHashes"),
            FloatHashes = AccessTools.FieldRefAccess<ZSyncAnimation, int[]>("m_floatHashes"), IntHashes = AccessTools.FieldRefAccess<ZSyncAnimation, int[]>("m_intHashes");

        internal static void Initialize(IntegrationPatches patches)
        {
            Broken = Applied = false;
            if (!RemovedGameCalls.Calls(typeof(SpiritAnimal).Assembly, Record, "Capture", call => call.Name == nameof(ZDOExtraData.GetData) &&
                call.DeclaringType.FullName == nameof(ZDOExtraData) && call.Parameters.Count > 1 && call.Parameters[1].ParameterType.GetElementType().Name == "List`1"))
                return;
            Broken = true;
            recordType = AccessTools.Inner(typeof(SpiritAnimal), "SpiritRecord");
            copy = AccessTools.Method(recordType, "Copy");
            blocked = AccessTools.PropertyGetter(recordType, "Blocked");
            floats = AccessTools.Field(recordType, "_floats"); vectors = AccessTools.Field(recordType, "_vec3s"); rotations = AccessTools.Field(recordType, "_quats");
            integers = AccessTools.Field(recordType, "_ints"); longs = AccessTools.Field(recordType, "_longs"); texts = AccessTools.Field(recordType, "_strings");
            arrays = AccessTools.Field(recordType, "_bytes");
            if (copy == null || blocked == null || new[] { floats, vectors, rotations, integers, longs, texts, arrays }.Any(field => field == null))
                throw new InvalidOperationException("EpicLoot's spirit animal record changed.");
            RemovedGameCalls.Replace(patches, AccessTools.Method(recordType, "Capture", new[] { typeof(Character) }), AccessTools.Method(typeof(SpiritRecordCapture), nameof(Capture)));
            IntegrationChanges.Defer(() => Applied = true, () => Applied = false);
        }

        // SpiritRecord.Capture as EpicLoot 0.15.6 has it, reading the creature's extra data through the new GetData.
        private static object Capture(Character character)
        {
            var data = GameFields.CharacterView(character).GetZDO();
            object record = Activator.CreateInstance(recordType, true);
            AccessTools.Field(recordType, "PrefabHash").SetValue(record, data.GetPrefab());
            AccessTools.Field(recordType, "PrefabName").SetValue(record, Utils.GetPrefabName(character.gameObject));
            AccessTools.Field(recordType, "Level").SetValue(record, Mathf.Max(1, character.GetLevel()));
            AccessTools.Field(recordType, "NameToken").SetValue(record, character.m_name ?? "");
            AccessTools.Field(recordType, "TamedName").SetValue(record, data.GetString(ZDOVars.s_tamedName, ""));
            var skipped = new HashSet<int>((HashSet<int>)blocked.Invoke(null, null));
            skipped.UnionWith(SessionOnly());
            var animation = character.GetComponent<ZSyncAnimation>();
            if (animation != null)
                foreach (var hashes in new[] { BoolHashes(animation), FloatHashes(animation), IntHashes(animation) })
                    if (hashes != null)
                        // ZSyncAnimation stores each animator parameter under this offset from its hash.
                        foreach (int hash in hashes) skipped.Add(438569 + hash);
            ZDOExtraData.GetData(data.m_uid, out var floatValues, out var vectorValues, out var rotationValues, out var integerValues, out var longValues,
                out var textValues, out var arrayValues, out _);
            Copy(floatValues, floats, record, skipped); Copy(vectorValues, vectors, record, skipped); Copy(rotationValues, rotations, record, skipped);
            Copy(integerValues, integers, record, skipped); Copy(longValues, longs, record, skipped); Copy(textValues, texts, record, skipped);
            Copy(arrayValues, arrays, record, skipped);
            return record;
        }

        private static void Copy<T>(FastIterableKeyValues<int, T> values, FieldInfo field, object record, HashSet<int> skipped)
        {
            var list = new List<KeyValuePair<int, T>>(values.Count);
            for (int index = 0; index < values.Count; index++) list.Add(values[index]);
            copy.MakeGenericMethod(typeof(T)).Invoke(null, new[] { list, field.GetValue(record), skipped });
        }
    }
}

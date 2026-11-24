using HarmonyLib;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // Dropped items slide on frictionless ice, so an item on ice is braked from its ice contacts every physics step.
    // The ice reports those contacts through Physics.ContactEvent. Collision callbacks on every item instead made
    // each awake item report every contact it had each step, ice or not, which a harvest's hundreds of falling drops
    // turned into thousands of calls a frame.
    [HarmonyPatch]
    internal static class ItemIceDrag
    {
        // With false, ice contacts are ignored; drivers switch it off to compare the previous per-item callbacks.
        internal static bool ContactsFromIce = true;

        private const int CacheLimit = 1 << 16;
        private static readonly Dictionary<int, bool> IceColliders = new Dictionary<int, bool>();
        private static readonly Dictionary<int, ItemIceContact> Items = new Dictionary<int, ItemIceContact>();
        private static readonly HashSet<string> LocationsWithoutIce = new HashSet<string>();
        private static bool listening;

        internal static bool IsIceMaterial(PhysicsMaterial material) =>
            material && (material.name == "SlipperyIce" || material.name == "SlipperyIce (Instance)");

        private static bool MarkIce(GameObject root)
        {
            bool found = false;
            foreach (var collider in root.GetComponentsInChildren<Collider>(true))
            {
                if (!IsIceMaterial(collider.sharedMaterial)) continue;
                collider.providesContacts = true;
                found = true;
            }
            return found;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(ZNetScene), "Awake")]
        private static void MarkPrefabs(ZNetScene __instance)
        {
            foreach (var prefab in __instance.m_prefabs) if (prefab) MarkIce(prefab);
            foreach (var prefab in __instance.m_nonNetViewPrefabs) if (prefab) MarkIce(prefab);
            if (listening) return;
            Physics.ContactEvent += Contacts;
            listening = true;
        }

        // A location's own ice, such as a frozen pond's surface, comes from the location rather than a networked prefab.
        [HarmonyPostfix, HarmonyPatch(typeof(Location), "Awake")]
        private static void MarkLocation(Location __instance)
        {
            string name = Utils.GetPrefabName(__instance.gameObject);
            if (LocationsWithoutIce.Contains(name)) return;
            if (!MarkIce(__instance.gameObject)) LocationsWithoutIce.Add(name);
        }

        // A dungeon places its rooms after its location wakes, so a room's ice is marked as the room wakes.
        [HarmonyPostfix, HarmonyPatch(typeof(global::Room), "Awake")]
        private static void MarkRoom(global::Room __instance)
        {
            string name = "room " + Utils.GetPrefabName(__instance.gameObject);
            if (LocationsWithoutIce.Contains(name)) return;
            if (!MarkIce(__instance.gameObject)) LocationsWithoutIce.Add(name);
        }

        private static bool IsIce(int id, Collider collider)
        {
            if (IceColliders.TryGetValue(id, out bool ice)) return ice;
            if (IceColliders.Count >= CacheLimit) IceColliders.Clear();
            ice = collider && IsIceMaterial(collider.sharedMaterial);
            IceColliders[id] = ice;
            return ice;
        }

        // The ice contact of the item whose body this is, or null for anything else.
        private static ItemIceContact ItemOf(int id, Component body)
        {
            if (Items.TryGetValue(id, out var contact)) return contact;
            if (Items.Count >= CacheLimit) Items.Clear();
            contact = null;
            if (body is Rigidbody rigidbody && rigidbody.TryGetComponent(out ItemDrop item) && !item.IsPiece())
            {
                var view = item.GetComponent<ZNetView>();
                if (view) contact = item.TryGetComponent(out ItemIceContact existing) ? existing : ItemIceContact.Add(item, rigidbody, view);
            }
            Items[id] = contact;
            return contact;
        }

        internal static void Forget(int body) => Items.Remove(body);

        private static void Contacts(PhysicsScene scene, NativeArray<ContactPairHeader>.ReadOnly headers)
        {
            if (!ContactsFromIce) return;
            for (int index = 0; index < headers.Length; index++)
            {
                var header = headers[index];
                for (int pairIndex = 0; pairIndex < header.PairCount; pairIndex++)
                {
                    ref readonly var pair = ref header.GetContactPair(pairIndex);
                    // Each side on ice brakes as its own collision callback did, with the normal pointing at it.
                    if (header.BodyInstanceID != 0 && IsIce(pair.OtherColliderInstanceID, pair.OtherCollider))
                        ItemOf(header.BodyInstanceID, header.Body)?.Touch(pair, false);
                    if (header.OtherBodyInstanceID != 0 && IsIce(pair.ColliderInstanceID, pair.Collider))
                        ItemOf(header.OtherBodyInstanceID, header.OtherBody)?.Touch(pair, true);
                }
            }
        }
    }

    internal sealed class ItemIceContact : MonoBehaviour
    {
        internal ItemDrop Item;
        internal Rigidbody Body;
        internal ZNetView View;
        private int bodyId;
        private double lastStep = double.MinValue;
        private double lastBrake = double.MinValue;
        private HashSet<Collider> supports;
        private int solverIterations, velocityIterations;
        private bool refinedContacts;

        internal static ItemIceContact Add(ItemDrop item, Rigidbody body, ZNetView view)
        {
            var contact = item.gameObject.AddComponent<ItemIceContact>();
            contact.Item = item; contact.Body = body; contact.View = view; contact.bodyId = body.GetInstanceID();
            contact.enabled = false;
            return contact;
        }

        private void OnDestroy() => ItemIceDrag.Forget(bodyId);

        private void Leave(Collider collider)
        {
            if (supports == null) return;
            supports.Remove(collider);
            CheckSupports();
        }

        private void RestoreContacts()
        {
            if (refinedContacts && Body)
            {
                Body.solverIterations = solverIterations;
                Body.solverVelocityIterations = velocityIterations;
            }
            refinedContacts = false; supports?.Clear(); lastBrake = double.MinValue;
            if (enabled) enabled = false;
        }

        private void OnDisable() => RestoreContacts();

        // Only an awake item touching ice needs this small lifetime check: destroying a supporting collider does not
        // reliably report the contact's end.
        private void FixedUpdate()
        {
            if (!Body || Body.isKinematic || Body.IsSleeping() || !View || !View.IsValid() || !View.IsOwner())
            { RestoreContacts(); return; }
            CheckSupports();
        }

        private static bool HasIceMaterial(Collider collider) =>
            collider && collider.enabled && collider.gameObject.activeInHierarchy && ItemIceDrag.IsIceMaterial(collider.sharedMaterial);

        private void CheckSupports()
        {
            supports?.RemoveWhere(collider => !HasIceMaterial(collider));
            if (supports == null || supports.Count == 0) RestoreContacts();
        }

        private void Support(Collider collider)
        {
            (supports ??= new HashSet<Collider>()).Add(collider);
            if (refinedContacts || Body.IsSleeping()) return;
            solverIterations = Body.solverIterations; velocityIterations = Body.solverVelocityIterations;
            // The game's two position iterations leave convex trophies rocking even from rest on frictionless ice.
            // Resolve those supporting contacts accurately enough to settle; retain each body's settings off ice.
            Body.solverIterations = Mathf.Max(solverIterations, 6);
            Body.solverVelocityIterations = Mathf.Max(velocityIterations, 2);
            refinedContacts = true; enabled = true;
        }

        private bool Usable() => Body && !Body.isKinematic && View && View.IsValid() && View.IsOwner() && !Item.IsPiece();

        // A contact pair with this item's body on the first side, or on the other side when flipped.
        internal void Touch(in ContactPair pair, bool flipped)
        {
            var other = flipped ? pair.Collider : pair.OtherCollider;
            if (pair.IsCollisionExit) { Leave(other); return; }
            // Unity sends a sleeping body no collision stay callbacks; the contact event still lists its contacts.
            if (pair.IsCollisionStay && Body && Body.IsSleeping()) return;
            if (!Usable()) { RestoreContacts(); return; }
            for (int index = 0; index < pair.ContactCount; index++)
            {
                var normal = pair.GetContactPoint(index).Normal;
                if (Contact(other, flipped ? -normal : normal)) return;
            }
            Leave(other);
        }

        // Brakes on a supporting ice contact; false for any other contact.
        private bool Contact(Collider other, Vector3 normal)
        {
            if (normal.y < .5f || !HasIceMaterial(other)) return false;
            Support(other);
            if (Body.IsSleeping() || lastStep == Time.fixedTimeAsDouble) return true;
            lastStep = Time.fixedTimeAsDouble;
            var velocity = Body.linearVelocity;
            var alongSurface = Vector3.ProjectOnPlane(velocity, normal);
            // Turning about the support also slides the contact across the ice; an irregular trophy otherwise
            // keeps spinning in place for minutes. Rocking and bouncing about the other axes stay native.
            var spin = Vector3.Project(Body.angularVelocity, normal);
            if (alongSurface.sqrMagnitude == 0f && spin.sqrMagnitude == 0f) return true;
            // Velocity writes reset PhysX's sleep counter. Near its sleep speed, apply the accumulated
            // braking in half-second intervals so normal contact settling can finish between writes.
            double elapsed = Time.fixedTimeAsDouble - lastBrake;
            bool settling = alongSurface.sqrMagnitude <= Body.sleepThreshold * 8f && spin.sqrMagnitude <= Body.sleepThreshold * 8f;
            if (settling && elapsed < .5) return true;
            float steps = settling && elapsed <= .6 ? (float)elapsed / Time.fixedDeltaTime : 1f;
            float retained = Mathf.Pow(Mathf.Max(0f, 1f - .5f * Time.fixedDeltaTime), steps);
            Body.linearVelocity = velocity - alongSurface * (1f - retained);
            Body.angularVelocity -= spin * (1f - retained);
            lastBrake = Time.fixedTimeAsDouble;
            return true;
        }
    }
}

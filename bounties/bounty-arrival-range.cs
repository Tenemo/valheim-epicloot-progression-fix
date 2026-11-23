using EpicLoot.Adventure;
using UnityEngine;

namespace EpicLootProgressionFix
{
    // A bounty's or treasure's spawner runs only on its owner, and the game hands it to a player whose zone or one of the 8
    // around it holds it. With 64 m zones, a player outside the map circle started the bounty anywhere from about 64 m to
    // more than 128 m from its centre, depending on where the zone lines fell: a serpent bounty 3 m inside its zone's edge
    // stayed empty while its owner waited 77 m from the centre, and spawned the moment they moved 10 m closer.
    //
    // A player within a fixed distance of the circle's centre now gets the spawner too, once their game has the zones around
    // the circle in its near area and loaded. EpicLoot's search waits only for those zones' objects, so a ward in a zone the
    // player's game had not loaded would go unseen. The game's own rule still applies, so no bounty starts later than before.
    internal static class BountyArrivalRange
    {
        private static readonly int SpawnerPrefab = "EL_SpawnController".GetStableHashCode();
        // How far beyond the circle's edge a player starts the bounty, and how much further its owner keeps it, so that drifting
        // back and forth at the edge doesn't restart EpicLoot's search.
        private const float BeyondCircle = 50f, KeepMargin = 32f;

        internal static bool IsSpawner(ZDO data) => data.GetPrefab() == SpawnerPrefab;

        // The spawner stands at the centre of EpicLoot's search, which is a bounty's map circle. A treasure map's circle is drawn
        // up to 80% of its radius off it, still within this reach.
        internal static float Reach => (AdventureDataManager.Config?.TreasureMap == null ? 0f : MinimapController.AreaRadius) + BeyondCircle;

        internal static bool Keeps(ZDO spawner) => Qualifies(spawner, spawner.GetOwner(), true);

        // The game's ownership pass for one player, in place of its own rule for this object.
        internal static void Choose(ZDO spawner, long candidate)
        {
            long owner = spawner.GetOwner();
            if (owner == candidate) { if (!Qualifies(spawner, owner, true)) spawner.SetOwner(0L); return; }
            if ((owner == 0L || !Qualifies(spawner, owner, true)) && Qualifies(spawner, candidate, false)) spawner.SetOwner(candidate);
        }

        // After a mod's ownership pass has applied its own 3x3 rule: hand the spawner to a player within reach that it left out.
        internal static void Claim(ZDO spawner, long candidate)
        {
            long owner = spawner.GetOwner();
            if (owner == candidate || owner != 0L && Qualifies(spawner, owner, true)) return;
            if (Qualifies(spawner, candidate, false)) spawner.SetOwner(candidate);
        }

        private static bool Qualifies(ZDO spawner, long uid, bool keeping)
        {
            if (uid == 0L || ZNet.instance == null || ZoneSystem.instance == null) return false;
            var position = spawner.GetPosition();
            bool local = uid == ZDOMan.GetSessionID();
            var peer = local ? null : ZNet.instance.GetPeer(uid);
            if (!local && peer == null) return false;
            if (CreatureOwnership.NativeActiveArea(position, ZoneSystem.GetZone(local ? ZNet.instance.GetReferencePosition() : peer.GetRefPos()), uid)) return true;
            if (!CreatureOwnership.TryOwner(uid, out var reference, out var distance, out var player)) return false;
            if (Utils.DistanceXZ(position, reference) > Reach + (keeping ? KeepMargin : 0f)) return false;
            var playerZone = ZoneSystem.GetZone(reference);
            var circle = ZoneSystem.GetZone(position);
            for (int y = circle.y - 1; y <= circle.y + 1; y++)
                for (int x = circle.x - 1; x <= circle.x + 1; x++)
                {
                    var sector = new Vector2s(x, y);
                    if (!CreatureOwnership.InNearArea(playerZone, sector, distance) || !CreatureOwnership.Loaded(player, sector)) return false;
                }
            return true;
        }
    }
}

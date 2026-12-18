using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Serilog;

namespace Maple2.Server.Game.Model;

public class FieldSpawnPointNpc : FieldEntity<SpawnPointNPC> {
    private int SpawnId => Value.SpawnPointId;

    private bool active;

    private long checkTick;

    // Named by a combine spawn group of this field (CombineSpawnRules.GroupSpawnIds): the point spawns only when the
    // group picks it (start_combine_spawn, then each group reset), not at field creation or on its own regen.
    // Chosen here: the group's totalCount is how many of its points are up, so a point that filled itself would
    // put up every point of the map at once (82000000: all 1188 at the first field update).
    public bool GroupSpawned { get; }

    public FieldSpawnPointNpc(FieldManager field, int objectId, SpawnPointNPC metadata, bool groupSpawned = false) : base(field, objectId, metadata) {
        GroupSpawned = groupSpawned;
        active = SpawnGroupRules.SelfFills(metadata, groupSpawned);
    }

    public void SpawnOnCreate() {
        if (SpawnGroupRules.SpawnsOnCreate(Value, GroupSpawned)) {
            TriggerSpawn(forceFullSpawn: true);
        }
    }

    public override void Update(long tickCount) {
        if (!active || Value.RegenCheckTime <= 0) {
            return;
        }
        if (checkTick > tickCount) {
            return;
        }

        checkTick = tickCount + (long) TimeSpan.FromSeconds(Value.RegenCheckTime).TotalMilliseconds;
        TriggerSpawn();
    }

    // The npcs and pets this point put up. A point of spawn id 0 (an xblock point with no SpawnPointID) counts only
    // these: every such point of a map shares the id, so three points of one npc (63000056's hungry slimes) each saw
    // the other two up and none refilled until all of them were gone.
    private readonly List<FieldNpc> spawned = [];

    public void TriggerSpawn(bool forceFullSpawn = false) {
        int[] aliveIds = forceFullSpawn ? [] : AliveIds();

        // The point's NpcCount caps the npcs up at once; each list entry's count caps its npc (SpawnPointRules).
        foreach (int npcId in SpawnPointRules.PickNpcs(Value, aliveIds, id => Field.NpcMetadata.TryGet(id, out _), Random.Shared)) {
            if (!Field.NpcMetadata.TryGet(npcId, out NpcMetadata? npcMetadata)) {
                continue;
            }

            // An npc with a pet row comes as a wild pet (FieldAddPet), the one kind the client tames: retail packets
            // carry no FieldAddNpc of a pet's npc, and the client's taming skills look only for field pets
            // (CWorldService::FindPetByKind). As a plain npc the pet's battle npc row made it a monster that fought
            // and died to any attack and could not take candy.
            if (SpawnPointRules.PetItemOf(npcId,
                    id => Field.ItemMetadata.TryGetPetByNpcId(id, out PetMetadata? row) ? row : null,
                    id => Field.ItemMetadata.TryGetPet(id, out ItemMetadata? item) ? item : null) is { } petItem) {
                FieldPet? pet = Field.SpawnPet(new Item(petItem), Value);
                if (pet == null) {
                    continue;
                }
                // FieldManager.SpawnPet set its SpawnPointId. Only a spawn id 0 point keeps its own list (the others
                // find theirs by spawn id).
                if (SpawnId == 0) {
                    spawned.Add(pet);
                }

                Field.Broadcast(FieldPacket.AddPet(pet));
                Field.Broadcast(ProxyObjectPacket.AddPet(pet));
                continue;
            }

            FieldNpc? npc = Field.SpawnNpc(npcMetadata, Value);
            if (npc == null) {
                continue;
            }
            npc.SpawnPointId = SpawnId;
            if (SpawnId == 0) {
                spawned.Add(npc);
            }

            Field.Broadcast(FieldPacket.AddNpc(npc));
            Field.Broadcast(ProxyObjectPacket.AddNpc(npc));
        }
    }

    private int[] AliveIds() {
        spawned.RemoveAll(actor => !Present(actor));
        if (SpawnId == 0) {
            return spawned.Select(actor => actor.Value.Id).ToArray();
        }
        return Field.GetActorsBySpawnId(SpawnId).OfType<FieldNpc>().Select(npc => npc.Value.Id).ToArray();
    }

    // Still in the field: a caught or killed one leaves its list (FieldManager.RemovePet, RemoveNpc).
    private bool Present(FieldNpc actor) {
        FieldNpc? found = actor is FieldPet ? Field.Pets.GetValueOrDefault(actor.ObjectId)
            : Field.Mobs.GetValueOrDefault(actor.ObjectId) ?? Field.Npcs.GetValueOrDefault(actor.ObjectId);
        return ReferenceEquals(found, actor);
    }
}

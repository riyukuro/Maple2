using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Pvp;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Trigger;

public partial class TriggerContext {
    public void AllocateBattlefieldPoints(int boxId, int points) {
        DebugLog("[AllocateBattlefieldPoints] boxId:{BoxId}, points:{Points}", boxId, points);
    }

    public void Announce(int type, string content, bool arg3) {
        DebugLog("[Announce] type:{Type}, content:{Content}", type, content);
    }

    public void ChangeBackground(string dds) {
        DebugLog("[ChangeBackground] dds:{Dds}", dds);
        Field.SetBackground(dds);
    }

    public void EnableLocalCamera(bool enabled) {
        DebugLog("[EnableLocalCamera] enabled:{Enabled}", enabled);
        Field.AddFieldProperty(new FieldPropertyLocalCamera { Enabled = enabled });
    }

    public void LockMyPc(bool isLock) {
        DebugLog("[LockMyPc] isLock:{IsLock}", isLock);
        Held(hold => TriggerHold.Set(hold.Locked, this, isLock));
        if (isLock) {
            Field.AddFieldProperty(new FieldPropertyLockPlayer());
        } else {
            Field.RemoveFieldProperty(FieldProperty.LockPlayer);
        }
    }

    public void SetAmbientLight(Vector3 primary, bool fade, float fadeSeconds) {
        DebugLog("[SetAmbientLight] color:{Color}, fade:{Fade}, fadeSeconds:{FadeSeconds}", primary, fade, fadeSeconds);
        Field.AddFieldProperty(new FieldPropertyAmbientLight { Color = primary, Fade = fade, FadeSeconds = fadeSeconds });
    }

    public void SetDirectionalLight(Vector3 diffuseColor, Vector3 specularColor, bool fade, float fadeSeconds) {
        DebugLog("[SetDirectionalLight] diffuseColor:{DiffuseColor}, specularColor:{SpecularColor}, fade:{Fade}, fadeSeconds:{FadeSeconds}",
            diffuseColor, specularColor, fade, fadeSeconds);
        Field.AddFieldProperty(new FieldPropertyDirectionalLight {
            DiffuseColor = diffuseColor,
            SpecularColor = specularColor,
            Fade = fade,
            FadeSeconds = fadeSeconds,
        });
    }

    public void SetGravity(float gravity) {
        DebugLog("[SetGravity] gravity:{Gravity}", gravity);
        Field.AddFieldProperty(new FieldPropertyGravity(gravity));
    }

    public void SetPhotoStudio(bool enabled) {
        DebugLog("[SetPhotoStudio] enabled:{Enabled}", enabled);
        Field.AddFieldProperty(new FieldPropertyPhotoStudio { Enabled = enabled });
    }

    public void UserTagSymbol(string symbol1, string symbol2) {
        DebugLog("[UserTagSymbol] symbol1:{Symbol1}, symbol2:{Symbol2}", symbol1, symbol2);
        // Kept for players who arrive later: 66200001_gd sets the marks once, as soon as one player is in. They go at the
        // end of the match (GuildVsGameEndGame).
        Field.AddFieldProperty(new FieldPropertyUserTagSymbol { Symbol1 = symbol1, Symbol2 = symbol2 });
    }

    public void VisibleMyPc(bool visible) {
        DebugLog("[VisibleMyPc] visible:{Visible}", visible);
        if (visible) {
            Field.RemoveFieldProperty(FieldProperty.HidePlayer);
        } else {
            Field.AddFieldProperty(new FieldPropertyHidePlayer());
        }
    }

    public void SetWeather(Weather weather) {
        DebugLog("[SetWeather] weatherType:{Type}", weather);
        Field.AddFieldProperty(new FieldPropertyWeather { WeatherType = (WeatherType) weather });
    }

    public void SightRange(bool enabled, int range, int rangeZ, int border) {
        DebugLog("[SightRange] enabled:{Enabled}, range:{Range}, rangeZ:{RangeZ}, border:{Border}", enabled, range, rangeZ, border);
        // The client limits sight while a SightRange property exists, whatever its flags (WorldService::FUN_141bd6810,
        // worldservice_1.cpp:7785: no property resets the limit), so turning it off removes the property.
        if (!enabled) {
            Field.RemoveFieldProperty(FieldProperty.SightRange);
            return;
        }

        // Fades are the height limits up and down and the fade band (worldservice_1.cpp:7846-7848); a missing range_z or
        // border keeps the client's default (FieldPropertySightRange ctor, fieldproperty.cpp:150). Chosen here: range
        // counts blocks of 150 (KR always sends 3, the 450 the server used before).
        var sightRange = new FieldPropertySightRange { Range = range * 150f };
        if (rangeZ > 0) {
            sightRange.Fades[0] = rangeZ;
            sightRange.Fades[1] = rangeZ;
        }
        if (border > 0) {
            sightRange.Opacity = (byte) border;
        }
        Field.AddFieldProperty(sightRange);
    }

    // The PvP zone of a map script. Its type is the client's PvP mode (CPvPInfo m_nMode): 1 the Red Arena's face-offs,
    // 2 the free-for-all of the Crimson Tear Mine, 3 Treasure Island's teams (RedArenaZoneField, PvpZoneField,
    // TeamZoneField), 4 the guild championship's rounds in the guild arena 64000001 (GuildPvpZoneField), 5 and 6
    // 61000035's one punch rounds (PvpZoneField in that mode).
    public void SetPvpZone(int boxId, int prepareTime, int matchTime, int additionalEffectId, int type, params int[] boxIds) {
        if (!Field.StartPvpZone(type, boxId, prepareTime, matchTime, additionalEffectId, boxIds, box => PlayersInBox(box))) {
            ErrorLog("[SetPvpZone] boxId:{BoxId}, prepareTime:{PrepareTime}, matchTime:{MatchTime}, additionalEffectId:{AdditionalEffectId}, type:{Type}, boxIds:{BoxIds}",
                boxId, prepareTime, matchTime, additionalEffectId, type, string.Join(", ", boxIds));
            return;
        }
        DebugLog("[SetPvpZone] boxId:{BoxId}, prepareTime:{PrepareTime}, matchTime:{MatchTime}, additionalEffectId:{AdditionalEffectId}, type:{Type}",
            boxId, prepareTime, matchTime, additionalEffectId, type);
    }

    public void SetTimeScale(bool enabled, float startScale, float endScale, float duration, int interpolator) {
        DebugLog("[SetTimeScale] enabled:{Enabled}, startScale:{StartScale}, endScale:{EndScale}, duration:{Duration}, interpolator:{Interpolator}",
            enabled, startScale, endScale, duration, interpolator);
        // TODO: Does this need to be persisted on the field?
        Broadcast(FieldPropertyPacket.TimeScale(enabled, startScale, endScale, duration, (byte) interpolator));
    }

    public void SetLocalCamera(int cameraId, bool enabled) {
        DebugLog("[SetLocalCamera] cameraId:{Id}, enabled:{Enabled}", cameraId, enabled);
        Broadcast(CameraPacket.Local(cameraId, enabled));
    }

    public void ResetCamera(float interpolationTime) {
        DebugLog("[CameraReset] interpolationTime:{Time}", interpolationTime);
        Broadcast(CameraPacket.Interpolate(interpolationTime));
    }

    public void SelectCamera(int triggerId, bool enabled) {
        DebugLog("[CameraSelect] triggerId:{Id}, enabled:{Enabled}", triggerId, enabled);
        if (!Objects.Cameras.TryGetValue(triggerId, out TriggerObjectCamera? camera)) {
            return;
        }

        camera.Visible = enabled;
        Broadcast(TriggerPacket.Update(camera));
    }

    public void SelectCameraPath(int[] pathIds, bool returnView) {
        DebugLog("[CameraSelectPath] pathIds:{Ids}, returnView:{ReturnView}", string.Join(", ", pathIds), returnView);
        Broadcast(TriggerPacket.CameraStart(pathIds, returnView));
    }

    #region Entities
    public void SetActor(int triggerId, bool visible, string initialSequence, bool arg4, bool arg5) {
        DebugLog("[SetActor] triggerId:{Id}, visible:{Visible}, initialSequence:{InitialSequence}, arg4:{Arg4}, arg5:{Arg5}",
            triggerId, visible, initialSequence, arg4, arg5);
        if (!Objects.Actors.TryGetValue(triggerId, out TriggerObjectActor? actor)) {
            return;
        }

        actor.Visible = visible;
        actor.SequenceName = initialSequence;
        Broadcast(TriggerPacket.Update(actor));
    }

    public void SetAgent(int[] triggerIds, bool visible) {
        DebugLog("[SetAgent] triggerIds:{Ids}, visible:{Visible}", string.Join(", ", triggerIds), visible);
        foreach (int triggerId in triggerIds) {
            if (!Objects.Agents.TryGetValue(triggerId, out TriggerObjectAgent? agent)) {
                continue;
            }

            agent.Visible = visible;
            Field.Navigation?.SetAgent(agent.Id, agent.Metadata.Position, agent.Metadata.Scale, visible);
            Broadcast(TriggerPacket.Update(agent));
        }
    }

    public void SetBreakable(int[] triggerIds, bool enabled) {
        DebugLog("[SetBreakable] triggerIds:{Ids}, enabled:{Enabled}", string.Join(", ", triggerIds), enabled);
        // Starts or stops the move cycle of the moving platforms (the packet's flag, m_nSyncA). It is no show or hide:
        // the hide state (4) fades the object out and drops its collision (CBreakableObject::SetState,
        // breakableobject.cpp:330), while the flag only holds the cycle (breakableobject.cpp:391); 02000011_bf
        // stops its platform 7000 while the lever waits and runs it for 6 s when pulled. A changed one sends its own
        // Update; nothing for one already so (the client replays the state's effect on every packet).
        foreach (int triggerId in triggerIds) {
            if (!Field.TryGetBreakable(triggerId, out FieldBreakable? breakable)) {
                continue;
            }

            breakable.SetMoving(enabled);
        }
    }

    public void SetCube(int[] triggerIds, bool visible, int randomCount) {
        DebugLog("[SetCube] triggerIds:{Ids}, visible:{Visible}, randomCount:{Count}", string.Join(", ", triggerIds), visible, randomCount);
        int count = triggerIds.Length;
        if (randomCount > 0 && randomCount < triggerIds.Length) {
            count = randomCount;
            // A copy: the id list is the parsed action's, which the trigger cache shares between every field of the
            // map (TriggerCache), so a shuffle in place raced other fields' threads and reordered the script for all.
            triggerIds = triggerIds.ToArray();
            Random.Shared.Shuffle(triggerIds);
        }

        for (int i = 0; i < count; i++) {
            if (!Objects.Cubes.TryGetValue(triggerIds[i], out TriggerObjectCube? cube)) {
                continue;
            }
            if (cube.Visible == visible) {
                continue;
            }

            cube.Visible = visible;
            Broadcast(TriggerPacket.Update(cube));
        }
    }

    // Every "on" goes out: the client starts the effect again on each one, also when it is on
    // (TriggerObjectEffect::vfunc_2, triggeractioncli.cpp:785). An "off" of an effect that is off changes nothing.
    // Chosen here, not known from the original server: the "on" of a state that goes straight back to itself is sent
    // once, not again on each step. 02000337_bf and 02010087_bf turn an explosion on this way for as long as a player
    // stands in the box, ten times a second.
    public void SetEffect(int[] triggerIds, bool visible, int startDelay, int interval) {
        bool again = owner.Reentered;
        DebugLog("[SetEffect] triggerIds:{Ids}, visible:{Visible}, startDelay:{StartDelay}, interval:{Interval}", string.Join(", ", triggerIds), visible, startDelay, interval);
        for (int i = 0; i < triggerIds.Length; i++) {
            if (!Objects.Effects.TryGetValue(triggerIds[i], out TriggerObjectEffect? effect)) {
                continue;
            }

            int delay = TriggerStagger.Delay(i, startDelay, interval);
            if (delay > 0) {
                Events.Schedule(() => UpdateEffect(effect), TimeSpan.FromMilliseconds(delay));
            } else {
                UpdateEffect(effect);
            }
        }

        void UpdateEffect(TriggerObjectEffect effect) {
            if (effect.Visible == visible && (!visible || again)) {
                return;
            }

            effect.Visible = visible;
            Broadcast(TriggerPacket.Update(effect));
        }
    }

    public void SetInteractObject(int[] interactIds, int stateValue, bool arg3, bool arg4) {
        var state = (InteractState) stateValue;
        DebugLog("[SetInteractObject] interactIds:{Ids}, state:{State}, arg3:{Arg3}, arg4:{Arg4}", string.Join(", ", interactIds), state, arg3, arg4);
        foreach (FieldInteract interact in Field.EnumerateInteract()) {
            if (interactIds.Contains(interact.Value.Id)) {
                interact.SetState(state);
            }
        }
    }

    public void SetLadder(int[] triggerIds, bool visible, bool animationEffect, int animationDelay) {
        DebugLog("[SetLadder] triggerIds:[{Id}], visible:{Visible}, animationEffect:{Effect}, animationDelay:{Delay}",
            string.Join(",", triggerIds), visible, animationEffect, animationDelay);
        // A missing id skips that ladder only; the ones after it are still set.
        foreach (TriggerObjectLadder ladder in PresentObjects(Objects.Ladders, triggerIds)) {
            ladder.Visible = visible;
            ladder.Animate = animationEffect;
            ladder.Delay = animationDelay;
            Broadcast(TriggerPacket.Update(ladder));
        }
    }

    public static IEnumerable<T> PresentObjects<T>(IReadOnlyDictionary<int, T> objects, int[] triggerIds) {
        foreach (int triggerId in triggerIds) {
            if (objects.TryGetValue(triggerId, out T? value)) {
                yield return value;
            }
        }
    }

    public void SetMesh(int[] triggerIds, bool visible, int delay, int interval, float fade, string desc) {
        DebugLog("[SetMesh] triggerIds:{Ids}, visible:{Visible}, delay:{Delay}, interval:{Interval}, scale:{Scale}",
            string.Join(", ", triggerIds), visible, delay, interval, fade);
        UpdateMesh(triggerIds, visible, delay, interval, (int) fade);
    }

    // Starts (visible 1) or stops the animations of the meshes; whether they are shown is set_mesh's. The recorded server
    // answers a set_mesh and the set_mesh_animation after it with two updates of the mesh: shown, animation as before;
    // then shown with the new animation (52000135: 1 0, 1 1 when it appears, 0 1, 0 0 when it goes). The fade stays the
    // one of the mesh's set_mesh (02000312, mesh 1140: 10 in both).
    // examples: arg3=200, arg4=3
    public void SetMeshAnimation(int[] triggerIds, bool visible, int startDelay, int interval) {
        DebugLog("[SetMeshAnimation] triggerIds:{Ids}, visible:{Visible}, startDelay:{StartDelay}, interval:{Interval}", string.Join(", ", triggerIds), visible, startDelay, interval);
        int wait = startDelay;
        foreach (int triggerId in triggerIds) {
            if (!Objects.Meshes.TryGetValue(triggerId, out TriggerObjectMesh? mesh)) {
                continue;
            }
            wait += interval;
            if (wait > 0) {
                Events.Schedule(() => Animate(mesh), TimeSpan.FromMilliseconds(wait));
            } else {
                Animate(mesh);
            }
        }

        void Animate(TriggerObjectMesh mesh) {
            if (mesh.Animate == visible) {
                return;
            }
            mesh.Animate = visible;
            Broadcast(TriggerPacket.Update(mesh));
        }
    }

    public void SetPortal(int portalId, bool visible, bool enabled, bool minimapVisible, bool arg5) {
        DebugLog("[SetPortal] portalId:{Id}, visible:{Visible}, enabled:{Enabled}, minimapVisible:{MinimapVisible}, arg5:{Arg5}",
            portalId, visible, enabled, minimapVisible, arg5);
        if (!Field.TryGetPortal(portalId, out FieldPortal? portal)) {
            return;
        }

        portal.Visible = visible;
        portal.Enabled = enabled;
        portal.MinimapVisible = minimapVisible;
        Broadcast(PortalPacket.Update(portal));
    }

    // meshCount of the meshes, picked at random, change one per interval, each with the fixed fade: the retail server
    // sends exactly meshCount (16 of 10001-10016 on 02000331, 20 of 1-100 on 61000002) and fade 3 for all 361 KR uses,
    // whatever their arg5 (the interval: 100 ms apart for 100, 1 s for 1000); 0 or more than the list changes them all.
    public void SetRandomMesh(int[] triggerIds, bool visible, int meshCount, int startDelay, int interval) {
        DebugLog("[SetRandomMesh] triggerIds:{Ids}, visible:{Visible}, meshCount:{Count}, startDelay:{StartDelay}, interval:{Interval}",
            string.Join(", ", triggerIds), visible, meshCount, startDelay, interval);
        // A copy, not the cached action's list (see SetCube).
        triggerIds = triggerIds.ToArray();
        Random.Shared.Shuffle(triggerIds);
        int count = meshCount > 0 ? Math.Min(meshCount, triggerIds.Length) : triggerIds.Length;
        UpdateMesh(new ArraySegment<int>(triggerIds, 0, count), visible, startDelay, interval, TriggerObjectMesh.DefaultFade);
    }

    private void UpdateMesh(ArraySegment<int> triggerIds, bool visible, int delay, int interval, int fade = 0) {
        int intervalTotal = 0;
        // A trigger that names a mesh range the map lacks is one warning per call, not one per mesh id.
        List<int>? missing = null;
        // A start delay alone: the list changes together, once it is over. The packet has no delay (TriggerObjectMesh,
        // triggeractioncli.cpp:643-651, applies it as it comes), so the wait is here.
        List<TriggerObjectMesh>? delayed = delay > 0 && interval <= 0 ? [] : null;
        foreach (int triggerId in triggerIds) {
            if (!Objects.Meshes.TryGetValue(triggerId, out TriggerObjectMesh? mesh)) {
                (missing ??= []).Add(triggerId);
                continue;
            }
            if (delayed != null) {
                delayed.Add(mesh);
                continue;
            }
            if (mesh.Visible == visible) {
                continue;
            }

            if (interval > 0) {
                intervalTotal += interval;
                Events.Schedule(() => UpdateSetMesh(mesh), TimeSpan.FromMilliseconds(intervalTotal + delay));
            } else {
                UpdateSetMesh(mesh);
            }
        }

        if (delayed is { Count: > 0 }) {
            Events.Schedule(() => {
                // What a mesh shows is asked now: another action may have changed it since.
                foreach (TriggerObjectMesh mesh in delayed) {
                    if (mesh.Visible != visible) {
                        UpdateSetMesh(mesh);
                    }
                }
            }, TimeSpan.FromMilliseconds(delay));
        }

        if (missing != null) {
            missing.Sort();
            logger.Warning("Invalid mesh: trigger {Trigger} of field {MapId}: {Count} of {Total} ids not on the map: {Ids}",
                owner.Value.Name, Field.MapId, missing.Count, triggerIds.Count, MeshIdList(missing));
        }

        void UpdateSetMesh(TriggerObjectMesh mesh) {
            mesh.Visible = visible;
            mesh.Fade = fade;
            Broadcast(TriggerPacket.Update(mesh));
            // TODO: Should Fade be reset after sending packet?
        }
    }

    // Ids as ranges: "6009, 6018-6030, 6051-6200".
    public static string MeshIdList(IReadOnlyList<int> ids) {
        var parts = new List<string>();
        for (int i = 0; i < ids.Count;) {
            int j = i;
            while (j + 1 < ids.Count && ids[j + 1] == ids[j] + 1) {
                j++;
            }
            parts.Add(i == j ? $"{ids[i]}" : $"{ids[i]}-{ids[j]}");
            i = j + 1;
        }
        return string.Join(", ", parts);
    }

    public void SetRope(int triggerId, bool visible, bool animationEffect, int animationDelay) {
        DebugLog("[SetRope] triggerId:{Id}, visible:{Visible}, animationEffect:{Effect}, animationDelay:{Delay}",
            triggerId, visible, animationEffect, animationDelay);
        if (!Objects.Ropes.TryGetValue(triggerId, out TriggerObjectRope? rope)) {
            return;
        }

        rope.Visible = visible;
        rope.Animate = animationEffect;
        rope.Delay = animationDelay;
        Broadcast(TriggerPacket.Update(rope));
    }

    public void SetSkill(int[] triggerIds, bool enabled) {
        DebugLog("[SetSkill] triggerIds:{Ids}, enabled:{Enabled}", string.Join(", ", triggerIds), enabled);
        foreach (int triggerId in triggerIds) {
            if (enabled) {
                Ms2TriggerSkill? skill = Field.Entities.Trigger.Skills.FirstOrDefault(x => x.TriggerId == triggerId);
                if (skill == null) {
                    continue;
                }

                Field.AddSkill(skill, skill.Position, skill.Rotation, triggerId);
            } else {
                Field.RemoveSkillByTriggerId(triggerId);
            }
        }
    }

    public void SetSound(int triggerId, bool enabled) {
        DebugLog("[SetSound] triggerId:{Id}, enabled:{Enabled}", triggerId, enabled);
        if (!Objects.Sounds.TryGetValue(triggerId, out TriggerObjectSound? sound)) {
            return;
        }

        sound.Visible = enabled;
        Broadcast(TriggerPacket.Update(sound));
    }

    public void SetVisibleBreakableObject(int[] triggerIds, bool visible) {
        DebugLog("[SetVisibleBreakableObject] triggerIds:{Ids}, visible:{Visible}", string.Join(", ", triggerIds), visible);
        var updated = new List<FieldBreakable>(triggerIds.Length);
        foreach (int triggerId in triggerIds) {
            if (!Field.TryGetBreakable(triggerId, out FieldBreakable? breakable)) {
                continue;
            }

            // Shows (2) or hides (4) it; every named one is in the batch.
            breakable.SetVisible(visible);
            updated.Add(breakable);
        }

        Field.Broadcast(BreakablePacket.Update(updated));
    }

    public void AddBuff(int[] boxIds, int buffId, int level, bool ignorePlayer, bool isSkillSet, string feature) {
        DebugLog("[AddBuff] boxIds:{Ids}, buffId:{BuffId}, level:{Level}, ignorePlayer:{ignorePlayer}, isSkillSet:{Arg5}, feature:{Feature}",
            string.Join(", ", boxIds), buffId, level, ignorePlayer, isSkillSet, feature);
        // A row for players with the skill-set flag (arg5) gives its effect only when the effect's level has a skill set of its
        // own, as the KR client takes a skill set only from there (its skill set id: AddSkillSet / ApplySkillSet,
        // additionalcli_2.cpp): the 8 KR rows of the wedding hall 84000006 (99940042 to 99940046). The other ids the scripts
        // pass with the flag have none: 70000040 (12 uses, the rank duel and Red Arena floors every second) would block the
        // job skills (its skillUseDisable mask 62) of everyone fighting there, and the quest rides come from the same row
        // without the flag right after (the original server sent one add for the two). Kept quiet (Debug) since the arenas
        // run it once a second. An npc has no skill set, so a row for npcs (ignore_player) gives its effect whatever the
        // flag: the 14 KR rows with both are Turka's tube in phase 2 (50004563 to 50004566 and 50000348 in 02020140 and
        // 02020142, which the same script later takes off that npc again), the bonus trains' 60170051 and 44100004 of 02200002.
        if (isSkillSet && !ignorePlayer
            && !(Field.SkillMetadata.TryGetEffect(buffId, (short) level, out AdditionalEffectMetadata? effect) && effect.Property.SkillSetId > 0)) {
            logger.Debug("[AddBuff] skill set {BuffId} on boxes {Ids} not applied", buffId, string.Join(", ", boxIds));
            return;
        }

        long startTick = Field.FieldTick;
        if (!ignorePlayer) {
            foreach (IActor player in PlayersInBox(boxIds)) {
                player.Buffs.AddBuff(Field.FieldActor, player, buffId, (short) level, startTick);
            }
        } else {
            // The ids are npc spawn points (every ignore_player row of the KR and NA scripts: Zakum's body is point
            // 2011 / 2012), plus the trigger boxes the ids may name for their monsters.
            // The npc is the caster of its own effect: in every fight of the original server with such a row (51200002
            // and 62000002 in 02020027, 49219001 in 02020019, 62100014 in 02020145, 52100001, 52100002, 52100031) the effect
            // names its holder. So the skill an effect casts (the ring of Turka's tube) hits with the npc's own attack; from
            // the field, which has none, every hit was 1.
            foreach (IActor npc in NpcsOfSpawnPointsOrMonstersInBox(boxIds)) {
                npc.Buffs.AddBuff(npc, npc, buffId, (short) level, startTick);
            }
        }
    }

    // The third argument is is_player (arg3), not add_buff's ignore_player: the 17 KR removes that set it take off
    // effects the players hold. 10 undo an add_buff to players in the same map (70002151, 70002122 in 02020101 and
    // 02020111), deathflower's 62100021-62100023 come from random_additional_effect on pc targets, and 73000004 is
    // the players' mount interact of 02020301/52100301. The 96 removes without it that pair with an add_buff undo one
    // to players too, and none pairs with an add_buff to monsters, so either way the players in the box lose it.
    public void RemoveBuff(int boxId, int buffId, bool isPlayer) {
        DebugLog("[RemoveBuff] boxId:{Id}, buffId:{BuffId}, isPlayer:{IsPlayer}", boxId, buffId, isPlayer);
        foreach (IActor player in PlayersInBox(boxId)) {
            player.Buffs.Remove(buffId, Field.FieldActor.ObjectId);
        }
    }

    public void CreateItem(int[] spawnIds, int triggerId, int itemId, int arg5) {
        DebugLog("[CreateItem] spawnIds:{Ids}, triggerId:{TriggerId}, itemId:{ItemId}, arg5:{Arg5}", string.Join(", ", spawnIds), triggerId, itemId, arg5);

        foreach (int spawnId in spawnIds) {
            ICollection<Item> items = new List<Item>();
            if (itemId != 0) {
                Item? item = Field.ItemDrop.CreateItem(itemId);
                if (item != null) {
                    items.Add(item);
                }
            }

            if (!Field.Entities.EventItemSpawns.TryGetValue(spawnId, out EventSpawnPointItem? spawn)) {
                continue;
            }

            ItemDropManager.SpawnBoxDrops box = SpawnBox(spawn);
            items = items.Concat(box.Shared).ToList();

            if (spawn.GlobalDropBoxId > 0) {
                items = items.Concat(Field.ItemDrop.GetGlobalDropItems(spawn.GlobalDropBoxId, spawn.GlobalDropLevel)).ToList();
            }

            foreach (Item item in items) {
                Field.DropItem(spawn.Position, spawn.Rotation, item, characterId: 0, fixedPosition: true,
                    dropKind: ItemDropKind.Trigger, msDuration: FieldItem.SpawnPointDurationMs(spawn.Lifetime));
            }
            DropQuestItems(spawn, box);
        }
    }

    // A spawn point's individual drop box, rolled once per group with the field's players
    // (ItemDropManager.GetSpawnBoxItems).
    private ItemDropManager.SpawnBoxDrops SpawnBox(EventSpawnPointItem spawn) {
        if (spawn.IndividualDropBoxId <= 0) {
            return new ItemDropManager.SpawnBoxDrops([], []);
        }
        return Field.ItemDrop.GetSpawnBoxItems(spawn.IndividualDropBoxId, Field.Players.Values.Select(player => player.Session).ToList());
    }

    // A spawn point box's picked quest-only rows (52000066's spawn 300: 30000023 for quest 60100070) drop for each
    // player whose started quest still needs the item, as that player's item. A player whose copy still lies on the
    // field gets no other one when the trigger runs again. Chosen here: one owned drop per player, as a shared one could
    // go to a player without the quest. Returns the number dropped.
    private int DropQuestItems(EventSpawnPointItem spawn, ItemDropManager.SpawnBoxDrops box) {
        int dropped = 0;
        foreach ((GameSession session, Item item) in box.Owned) {
            long characterId = session.Player.Value.Character.Id;
            if (Field.HasItemFor(characterId, item.Id)) {
                continue;
            }
            Field.DropItem(spawn.Position, spawn.Rotation, item, characterId: characterId, fixedPosition: true,
                dropKind: ItemDropKind.Trigger, msDuration: FieldItem.SpawnPointDurationMs(spawn.Lifetime));
            dropped++;
        }
        return dropped;
    }

    public void SpawnItemRange(int[] rangeIds, int randomPickCount) {
        DebugLog("[SpawnItemRange] rangeIds:{Ids}, randomPickCount:{Count}", string.Join(", ", rangeIds), randomPickCount);
        // A copy, not the cached action's list (see SetCube).
        rangeIds = rangeIds.ToArray();
        Random.Shared.Shuffle(rangeIds);
        int[] pickedIds = rangeIds.Take(randomPickCount).ToArray();
        int sent = 0;
        Vector3? firstPosition = null;

        foreach (int spawnIds in pickedIds) {
            if (!Field.Entities.EventItemSpawns.TryGetValue(spawnIds, out EventSpawnPointItem? spawn)) {
                continue;
            }

            int dropped = DropSpawnPointItems(spawn, spawn.Lifetime);
            sent += dropped;
            if (dropped > 0) {
                firstPosition ??= spawn.Position;
            }
        }

        // Logged in every build (not only TRIGGER_DEBUG), so a Release run shows what the drops were.
        logger.Information("[SpawnItemRange] map {MapId}, trigger {Trigger}: picked {Picked}, sent {Sent} items, first at {Position}, players {Players}",
            Field.MapId, owner.Value.Name, string.Join(",", pickedIds), sent, firstPosition, Field.Players.Count);
    }

    // The spawn point's shared items (its box and the global drop box) and each player's own quest items, lasting
    // lifetime seconds; the count dropped.
    private int DropSpawnPointItems(EventSpawnPointItem spawn, float lifetime) {
        ItemDropManager.SpawnBoxDrops box = SpawnBox(spawn);
        ICollection<Item> items = box.Shared.ToList();

        if (spawn.GlobalDropBoxId > 0) {
            items = items.Concat(Field.ItemDrop.GetGlobalDropItems(spawn.GlobalDropBoxId, spawn.GlobalDropLevel)).ToList();
        }

        int dropped = 0;
        foreach (Item item in items) {
            Field.DropItem(spawn.Position, spawn.Rotation, item, characterId: 0, fixedPosition: true,
                dropKind: ItemDropKind.Trigger, msDuration: FieldItem.SpawnPointDurationMs(lifetime));
            dropped++;
        }
        return dropped + DropQuestItems(spawn, box);
    }

    // SpawnItemGroup (61000035's item rush): random_pick_count spawn points of each group drop their items like
    // spawn_item_range's, for life_time seconds (the spawn point's own lifetime when 0). Chosen here: the pick is
    // per group, so the drops spread over the groups' areas (every group of the shipped rows has 3 points, 2 picked).
    public void SpawnItemGroup(int[][] groups, int randomPickCount, float lifeTime) {
        DebugLog("[SpawnItemGroup] groups:{Groups}, randomPickCount:{Count}, lifeTime:{LifeTime}",
            string.Join(" | ", groups.Select(group => string.Join(",", group))), randomPickCount, lifeTime);
        int sent = 0;
        foreach (int[] group in groups) {
            foreach (int spawnId in TriggerRandomPick.Pick(group, randomPickCount, Random.Shared)) {
                if (Field.Entities.EventItemSpawns.TryGetValue(spawnId, out EventSpawnPointItem? spawn)) {
                    sent += DropSpawnPointItems(spawn, lifeTime > 0 ? lifeTime : spawn.Lifetime);
                }
            }
        }
        DebugLog("[SpawnItemGroup] sent {Sent} items", sent);
    }

    public void StartCombineSpawn(int[] groupIds, bool isStart) {
        DebugLog("[StartCombineSpawn] groupIds:{Ids}, isStart:{IsStart}", string.Join(", ", groupIds), isStart);
        CombineSpawnTable table = Field.ServerTableMetadata.CombineSpawnTable;
        var npcSpawns = Field.Entities.NpcSpawns.Select(spawn => spawn.SpawnPointId).ToHashSet();
        var missing = new List<int>();
        foreach (int groupId in groupIds) {
            CombineSpawnRules.Find(table, Field.MapId, groupId, npcSpawns.Contains, Field.Entities.RegionSpawns.ContainsKey, out SpawnGroupMetadata? group);
            if (group == null) {
                missing.Add(groupId);
                continue;
            }

            Field.ToggleCombineSpawn(group, isStart);
        }
        if (missing.Count > 0) {
            WarnLog("[StartCombineSpawn] {Count} groups not in the table for this field: {Ids}", missing.Count, string.Join(", ", missing));
        }
    }

    public void SetTimer(string timerId, int seconds, bool autoRemove, bool display, int vOffset, string type, string desc) {
        DebugLog("[SetTimer] timerId:{Id}, seconds:{Seconds}", timerId, seconds);
        Field.Timers[timerId] = new TickTimer(seconds * 1000, autoRemove, vOffset, display, type);
        if (display) {
            Broadcast(TriggerPacket.TimerDialog(Field.Timers[timerId]));
        }
    }

    public void ResetTimer(string timerId) {
        DebugLog("[ResetTimer] timerId:{Id}", timerId);
        if (Field.Timers.TryGetValue(timerId, out TickTimer? timer)) {
            timer.Reset();
            if (timer.Display) {
                Broadcast(TriggerPacket.TimerDialog(timer));
            }
        }
    }

    public void RoomExpire() {
        int count = RoomExpiry.ReturnAll(Field.Players.Values, player => {
            RoomExpiry.DropOwnReturn(player.Value.Character.ReturnMaps, Field.MapId, Constant.DefaultReturnMapId);
            player.Session.ReturnField();
        });
        DebugLog("[RoomExpire] returned:{Count}", count);
    }

    public void FieldWarEnd(bool isClear) {
        // The war's rooms close by their own triggers (FieldGameStart 2 moves the players out); the end moves no one.
        int rewardId = Field.EndFieldWar(isClear);
        DebugLog("[FieldWarEnd] isClear:{IsClear}, reward:{RewardId}", isClear, rewardId);
    }
    #endregion

    #region Conditions
    // Item id 0 is any item: 02000387_bf (the mart's part-time job) has 1352 such conditions, each customer waiting
    // for any liftable put down in its counter box and then telling the asked item from a wrong one.
    // Read as no item, no customer was ever served and the room stopped at its first round.
    public bool DetectLiftableObject(int[] boxIds, int itemId, bool negate) {
        DebugLog("[DetectLiftableObject] boxIds:{Ids}, itemId:{ItemId}", string.Join(", ", boxIds), itemId);

        IEnumerable<TriggerBox> boxes = boxIds
            .Select(boxId => Objects.Boxes.GetValueOrDefault(boxId))
            .Where(box => box != null)!;

        // Gets the list of valid fieldliftables, only check ones that are placed
        var liftables = Field.EnumerateLiftables().Where(x => (itemId == 0 || x.Value.ItemId == itemId) && (x.State == LiftableState.Default || x.State == LiftableState.Disabled));
        foreach (FieldLiftable liftable in liftables) {
            if (boxes.Any(box => box.Contains(liftable.Position))) {
                return !negate;
            }
        }

        return negate;
    }

    public bool ObjectInteracted(int[] interactIds, int stateValue) {
        var state = (InteractState) stateValue;
        DebugLog("[ObjectInteracted] interactIds:{Ids}, state:{State}", string.Join(", ", interactIds), state);
        // Every named object must be in the state (an id is in it when one of its objects is). KMS2 adds Devorak
        // (02000356 bossspawn waits on its three flames 10000259-10000261 in state 2) only after the third flame is
        // put out, not after the first; 02000298's number lock tells the right four of nine buttons from each wrong
        // one with this condition, which an any-of reading opens with the first right button.
        // The check runs every tick: one pass per id (almost every condition names one, none more than 5), no list.
        if (interactIds.Length == 0) {
            return false;
        }
        foreach (int interactId in interactIds) {
            if (!InteractInState(interactId, state)) {
                return false;
            }
        }
        return true;
    }

    private bool InteractInState(int interactId, InteractState state) {
        foreach (FieldInteract interact in Field.EnumerateInteract()) {
            if (interact.Value.Id == interactId && interact.State == state) {
                return true;
            }
        }
        return false;
    }

    public bool PvpZoneEnded(int boxId) {
        return Field.PvpZone is { } zone && zone.BoxId == boxId && zone.Ended;
    }

    // A timer no script of the field has set is not expired: nothing removes a timer once set, so a missing one was
    // never started. Chosen from the KR scripts (the client only reads trigger files, it runs none): 72 time_expired
    // conditions name a timer no script of their map sets, and the one that matters is 02000253_bf start (room
    // 21004001), whose 36 trap rounds each test timer 300 before their own timer and go to the game-over state on
    // it; read as expired, the traps stopped after the first round. The others end in states with no action.
    public bool TimeExpired(string timerId) {
        DebugLog("[TimeExpired] timerId:{TimerId}", timerId);
        return Field.Timers.TryGetValue(timerId, out TickTimer? timer) && timer.Expired();
    }
    #endregion
}

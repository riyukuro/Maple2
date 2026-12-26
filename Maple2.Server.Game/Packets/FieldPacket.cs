using System.Numerics;
using Maple2.Database.Extensions;
using Maple2.Model;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Packets.Helper;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Packets;

public static class FieldPacket {
    // OnAddUser (scenestategame.cpp:11200): bool riding, then the RideOnAction and the passengers as u8 n,
    // n x (i32 rider object id, u8 seat), the map the Join packet fills (PCBase::FUN_141676670). Only the owner rides:
    // a passenger shares the owner's Ride but is drawn on the owner's seat, so it writes no mount of its own.
    internal static void WriteRide(IByteWriter writer, int objectId, Ride? ride) {
        bool owner = ride != null && ride.OwnerId == objectId;
        writer.WriteBool(owner);
        if (!owner) {
            return;
        }

        writer.WriteClass<RideOnAction>(ride!.Action);
        int count = 0;
        foreach (int passenger in ride.Passengers) {
            if (passenger != 0) {
                count++;
            }
        }
        writer.WriteByte((byte) count);
        for (int seat = 0; seat < ride.Passengers.Length; seat++) {
            if (ride.Passengers[seat] != 0) {
                writer.WriteInt(ride.Passengers[seat]);
                writer.WriteByte((byte) seat);
            }
        }
    }

    public static ByteWriter AddPlayer(GameSession session) {
        Player player = session.Player;

        var pWriter = Packet.Of(SendOp.FieldAddUser);
        pWriter.WriteInt(session.Player.ObjectId);
        pWriter.WriteCharacter(session);
        pWriter.WriteClass<SkillInfo>(session.Config.Skill.SkillInfo);
        pWriter.Write<Vector3>(session.Player.Position);
        pWriter.Write<Vector3>(session.Player.Rotation);
        pWriter.WriteByte();
        pWriter.WritePlayerStats(session.Player.Stats.Values);
        pWriter.WriteBool(session.Player.InBattle);

        #region Unknown Cube Section
        pWriter.WriteByte();
        pWriter.WriteClass<HeldCube>(session.HeldCube ?? HeldCube.Default);
        pWriter.WriteInt();
        #endregion

        pWriter.Write<SkinColor>(player.Character.SkinColor);
        pWriter.WriteUnicodeString(player.Character.Picture);
        WriteRide(pWriter, player.ObjectId, session.Ride.Ride);

        // The client calls the held-item setter with this id when it is not 0 (scene state game, field add player), so a
        // late joiner sees the object weapon in the holder's hands.
        pWriter.WriteInt(session.HeldLiftup?.ItemId ?? 0);
        pWriter.WriteLong(DateTimeOffset.UtcNow.ToUnixTimeSeconds()); // ???
        pWriter.WriteInt(player.Home.CurrentArchitectScore);
        pWriter.WriteInt(player.Home.ArchitectScore);

        using (var buffer = new PoolByteWriter()) {
            int count = session.Item.Equips.Gear.Count + session.Item.Equips.Outfit.Count;
            buffer.WriteByte((byte) count);
            foreach (Item item in session.Item.Equips.Gear.Values) {
                buffer.WriteEquip(item);
            }
            foreach (Item item in session.Item.Equips.Outfit.Values) {
                buffer.WriteEquip(item);
            }
            // The second outfit tab's period (CEquipment::SetLayerPeriod); the client does not use the bool.
            buffer.WriteBool(true);
            buffer.WriteLong(player.Character.SkinTabStart);
            buffer.WriteLong(player.Character.SkinTabEnd);
            // The second outfit tab's items.
            buffer.WriteByte((byte) session.Item.Equips.Outfit2.Count);
            foreach (Item item in session.Item.Equips.Outfit2.Values) {
                buffer.WriteEquip(item);
            }

            pWriter.WriteDeflated(buffer.Buffer, 0, buffer.Length);
        }

        using (var buffer = new PoolByteWriter()) {
            buffer.WriteByte(); // Unknown

            pWriter.WriteDeflated(buffer.Buffer, 0, buffer.Length);
        }

        using (var buffer = new PoolByteWriter()) {
            buffer.WriteByte((byte) session.Item.Equips.Badge.Count);
            foreach (Item item in session.Item.Equips.Badge.Values) {
                buffer.WriteBadge(item);
            }

            pWriter.WriteDeflated(buffer.Buffer, 0, buffer.Length);
        }

        List<Buff> buffs = session.Player.Buffs.EnumerateBuffs();
        pWriter.WriteShort((short) buffs.Count);
        foreach (Buff buff in buffs) {
            pWriter.WriteInt(buff.Owner.ObjectId);
            pWriter.WriteInt(buff.ObjectId);
            pWriter.WriteInt(buff.Caster.ObjectId);
            pWriter.WriteClass<Buff>(buff);
        }

        // The death penalty's end tick and count (PC::FUN_141661b20, pc.cpp:2644), 0 and 0 when none runs: a player who
        // enters later sees a tombstone dark, and a pet's revive refused, as those already there do.
        bool penalty = !RevivalRules.PenaltyLapsed(session.Field?.FieldTick ?? 0, player.Character.DeathTick, player.Character.DeathCount);
        pWriter.WriteInt(penalty ? (int) player.Character.DeathTick : 0);
        pWriter.WriteInt(penalty ? player.Character.DeathCount : 0);

        pWriter.WriteByte();

        #region sub_5F1C30
        pWriter.WriteInt();
        pWriter.WriteByte();
        pWriter.WriteByte();
        #endregion

        pWriter.WriteInt(player.Character.Title);
        pWriter.WriteShort(player.Character.Insignia);
        pWriter.WriteBool(InsigniaRules.Shown(session)); // shown flag (PC reads i16 id, u8 shown)

        pWriter.WriteInt();
        pWriter.WriteBool(session.Pet != null);
        if (session.Pet != null) {
            pWriter.WriteInt(session.Pet.Pet.Id);
            pWriter.WriteLong(session.Pet.Pet.Uid);
            pWriter.WriteInt(session.Pet.Pet.Rarity);
            pWriter.WriteClass<Item>(session.Pet.Pet);
        }
        pWriter.WriteLong(player.Account.PremiumTime);
        pWriter.WriteInt();
        // The user tag: a guild vs game player's team (the script's UserTagSymbol marks), 0 elsewhere.
        pWriter.WriteByte(session.Field?.GuildVsGame != null ? (byte) session.Player.TagId : (byte) 0);
        if (ClientVersion.IsGms2) {
            pWriter.WriteInt(); // the squad survival's tail count
            pWriter.WriteInt(); // and its skins: a count, then kind (i32) and value (narrow string) of each
        }
        pWriter.WriteShort();

        return pWriter;
    }

    public static ByteWriter RemovePlayer(int objectId) {
        var pWriter = Packet.Of(SendOp.FieldRemoveUser);
        pWriter.WriteInt(objectId);

        return pWriter;
    }

    public static ByteWriter AddNpc(FieldNpc npc) {
        var pWriter = Packet.Of(SendOp.FieldAddNpc);
        pWriter.WriteInt(npc.ObjectId);
        pWriter.WriteInt(npc.Value.Id);
        pWriter.Write<Vector3>(npc.Position);
        pWriter.Write<Vector3>(npc.Rotation);
        // If NPC is not valid, the packet seems to stop here

        if (npc.Value.IsBoss) {
            pWriter.WriteString(npc.Value.Metadata.Model.Name);
        }

        pWriter.WriteNpcStats(npc.Stats.Values);
        pWriter.WriteBool(npc.IsDead);

        List<Buff> buffs = npc.Buffs.EnumerateBuffs();
        pWriter.WriteShort((short) buffs.Count);
        foreach (Buff buff in buffs) {
            pWriter.WriteInt(buff.Owner.ObjectId);
            pWriter.WriteInt(buff.ObjectId);
            pWriter.WriteInt(buff.Caster.ObjectId);
            pWriter.WriteClass<Buff>(buff);
        }

        pWriter.WriteLong(npc.MaidUid); // CNpc::SetMaidUid: the key of the npc's maid in FieldMaid
        pWriter.WriteBool(npc.Talkable); // CNpc+0xe50: the client offers an npc's interact only while set
        pWriter.WriteInt(npc.Value.Metadata.Basic.Level);
        pWriter.WriteInt();

        if (npc.Value.IsBoss) {
            // CNpc::SetOwnerEffect, as NpcNotice mode 1 sets it (scenestategame.cpp:3566): the mark on the npc's target.
            pWriter.WriteUnicodeString(npc.TargetEffect ?? string.Empty);
            pWriter.WriteInt(npc.Value.Metadata.Skill.Entries.Length);
            foreach (NpcMetadataSkill.Entry skill in npc.Value.Metadata.Skill.Entries) {
                pWriter.WriteInt(skill.Id);
                pWriter.WriteShort(skill.Level);
            }

            pWriter.WriteInt();
        }

        // Read only for an npc with property tag 5: the damage taken so far, which the top hp bar
        // divides by the npc's base health to pick the bar stage.
        if (npc.Value.Metadata.Basic.HasPropertyTag("damaged_hp_upper_hp_bar")) {
            pWriter.WriteLong(npc.AccumulatedDamage);
        }

        pWriter.WriteBool(false);

        return pWriter;
    }

    // InteractNpc 0x0059 (CSceneStateGame::OnInteractNpc): the npc's talkable byte, as in FieldAddNpc.
    public static ByteWriter InteractNpc(int objectId, bool talkable) {
        var pWriter = Packet.Of(SendOp.InteractNpc);
        pWriter.WriteInt(objectId);
        pWriter.WriteBool(talkable);

        return pWriter;
    }

    public static ByteWriter NpcAccumulatedDamage(FieldNpc npc) {
        var pWriter = Packet.Of(SendOp.NpcRide);
        pWriter.WriteInt(npc.ObjectId);
        pWriter.WriteByte(0);
        pWriter.WriteLong(npc.AccumulatedDamage);

        return pWriter;
    }

    public static ByteWriter RemoveNpc(int objectId) {
        var pWriter = Packet.Of(SendOp.FieldRemoveNpc);
        pWriter.WriteInt(objectId);

        return pWriter;
    }

    // The global client has a list of receivers (none = everyone's) and one more number behind the source's object id.
    private static void WriteReceiver(IByteWriter writer, long receiverId) {
        if (!ClientVersion.IsGms2) {
            writer.WriteLong(receiverId);
            return;
        }
        writer.WriteBool(receiverId != 0); // the count
        if (receiverId != 0) {
            writer.WriteLong(receiverId);
        }
    }

    private static void WriteDropSource(IByteWriter writer, FieldItem fieldItem) {
        writer.WriteInt(fieldItem.Owner?.ObjectId ?? 0);
        if (ClientVersion.IsGms2) {
            writer.WriteInt();
        }
    }

    public static ByteWriter DropItem(FieldItem fieldItem) {
        Item item = fieldItem;

        var pWriter = Packet.Of(SendOp.FieldAddItem);
        pWriter.WriteInt(fieldItem.ObjectId);
        pWriter.WriteInt(item.Id);
        pWriter.WriteInt(item.Amount);

        // KMS 2525 CSceneStateGame::OnFieldAddItem (0x141711e70) reads the receiver as a plain int64, no presence bool,
        // and the owner object id is followed directly by the drop type byte.
        WriteReceiver(pWriter, fieldItem.ReceiverId);

        pWriter.Write<Vector3>(fieldItem.Position);
        WriteDropSource(pWriter, fieldItem);
        pWriter.WriteByte((byte) fieldItem.Type);
        pWriter.WriteInt(item.Rarity);
        pWriter.WriteShort(fieldItem.DropKind);
        pWriter.WriteBool(fieldItem.FixedPosition);
        // For a pet item the client plays its trap effect (PetTrapDropItemEffect) and shows the item only after a delay
        // (dropitem.cpp:462-480). Every recorded drop has 0 here, a pet caught with a trap too.
        pWriter.WriteBool(false);

        if (!item.IsMeso()) {
            pWriter.WriteClass<Item>(item);
        }

        return pWriter;
    }

    #region debug
    // This was used for rapid fire placement & repositioning of field items for debug visualization purposes without requiring allocating a whole new FieldItem
    // It was used for debugging npc movement to display important parameters that weren't being replicated properly.
    // Currently there is no easy to use system in place for that, though I do want to make one later
    public static ByteWriter DropDebugItem(FieldItem fieldItem, int objectId, Vector3 position, short unkShort, bool unkBool) {
        Item item = fieldItem;

        var pWriter = Packet.Of(SendOp.FieldAddItem);
        pWriter.WriteInt(objectId);
        pWriter.WriteInt(item.Id);
        pWriter.WriteInt(item.Amount);

        // Same layout as DropItem (client 0x141711e70): plain int64 receiver, owner object id, then the drop type byte.
        WriteReceiver(pWriter, fieldItem.ReceiverId);

        pWriter.Write<Vector3>(position);
        WriteDropSource(pWriter, fieldItem);
        pWriter.WriteByte((byte) fieldItem.Type);
        pWriter.WriteInt(item.Rarity);
        pWriter.WriteShort(unkShort);
        pWriter.WriteBool(fieldItem.FixedPosition);
        pWriter.WriteBool(unkBool);

        if (!item.IsMeso()) {
            pWriter.WriteClass<Item>(item);
        }

        return pWriter;
    }
    #endregion

    public static ByteWriter RemoveItem(int objectId) {
        var pWriter = Packet.Of(SendOp.FieldRemoveItem);
        pWriter.WriteInt(objectId);

        return pWriter;
    }

    public static ByteWriter AddPet(FieldPet pet) {
        var pWriter = Packet.Of(SendOp.FieldAddPet);
        pWriter.WriteInt(pet.ObjectId);
        pWriter.WriteInt(pet.SkinId);
        pWriter.WriteInt(pet.Value.Id);
        pWriter.Write<Vector3>(pet.Position);
        pWriter.Write<Vector3>(pet.Rotation);
        pWriter.WriteFloat(pet.Scale);
        pWriter.WriteInt(pet.OwnerId);
        pWriter.WriteNpcStats(pet.Stats.Values);
        pWriter.WriteLong(pet.Pet.Uid);
        pWriter.WriteByte();
        // The npc level the client keeps for the pet (CSceneStateGame::OnFieldAddPet): KMS2 sends a summoned pet's own
        // level. The name tag shows the name and title only (UINameTag::Entity), so the level is not seen there.
        pWriter.WriteShort(PetRules.FieldLevel(pet.OwnerId != 0, pet.Pet.Pet?.Level, pet.Value.Metadata.Basic.Level));
        pWriter.WriteShort(pet.TamingRank);
        pWriter.WriteInt();
        pWriter.WriteUnicodeString(pet.Pet.Pet?.Name ?? "");

        return pWriter;
    }

    public static ByteWriter RemovePet(int objectId) {
        var pWriter = Packet.Of(SendOp.FieldRemovePet);
        pWriter.WriteInt(objectId);

        return pWriter;
    }

    private static void WriteCharacter(this IByteWriter writer, GameSession session) {
        Account account = session.Player.Value.Account;
        Character character = session.Player.Value.Character;
        int returnMapId = character.ReturnMaps.Peek();
        writer.WriteLong(account.Id);
        writer.WriteLong(character.Id);
        writer.WriteUnicodeString(character.Name);
        writer.Write<Gender>(character.Gender);
        writer.WriteByte(AdminLevel.Of(account.AdminPermissions)); // GM grade: 50 or more shows as a GM
        writer.WriteLong(character.AccountId);
        writer.WriteInt(); // read and discarded by client
        writer.WriteInt(returnMapId);
        writer.WriteInt(character.MapId);
        writer.WriteInt(character.RoomId);
        writer.WriteShort(character.Level);
        writer.WriteShort(character.Channel);
        writer.WriteInt((int) character.Job.Code());
        writer.Write<Job>(character.Job);
        writer.WriteInt((int) session.Stats.Values[BasicAttribute.Health].Total);
        writer.WriteInt((int) session.Stats.Values[BasicAttribute.Health].Current);
        writer.WriteShort(character.DeathCount);
        writer.WriteLong(); // read and discarded by client
        writer.WriteLong(character.StorageCooldown); // charObj+0x1184, set by HomeBank (0xDC)
        writer.WriteLong(character.DoctorCooldown); // charObj+0x1188, set by HomeDoctor (0xDD)
        writer.WriteInt(returnMapId);
        writer.Write<Vector3>(character.ReturnPosition);
        writer.WriteInt(session.Stats.Values.GearScore);
        writer.Write<SkinColor>(character.SkinColor);
        writer.WriteLong(character.CreationTime);
        writer.Write<AchievementInfo>(character.AchievementInfo);
        writer.WriteLong(character.GuildId);
        writer.WriteUnicodeString(character.GuildName);
        writer.WriteUnicodeString(character.Motto);
        writer.WriteUnicodeString(character.Picture);
        writer.WriteByte((byte) character.ClubIds.Count);
        foreach (long clubId in character.ClubIds) {
            bool unk = true;
            writer.WriteBool(unk);
            if (unk) {
                writer.WriteLong(clubId);
                writer.WriteUnicodeString(); // Club Name
            }
        }
        writer.WriteByte((byte) (session.PcBang?.Grade ?? 0)); // charObj+0xff8, the PC bang grade (SetPcBang, 0xB5)
        writer.WriteClass<Mastery>(character.Mastery);
        PlatformBlock.Write(writer); // the region's platform part (PlatformBlock)
        writer.WriteInt(); // count for long list
        writer.Write<MentorRole>(character.MentorRole); // charObj+0x11cc
        writer.WriteBool(false); // read and discarded by client
        writer.WriteLong(account.Birthday); // Birthday (charObj+0x11e8, set by BirthdayCard 0x111)
        writer.WriteInt(session.SuperChatId); // charObj+0x11f0, set/cleared by SuperWorldChat (0x112)
        // charObj+0x11f4/+0x11f8: today's pet fusion count and when it was stored (PC::IsDailyCountExpired).
        (int petFusionCount, long petFusionTime) = PetFusionRules.LoginCount(character.PetFusionCount, character.PetFusionTime,
            PetFusionRules.LastResetTime(), DateTime.Now.ToEpochSeconds());
        writer.WriteInt(petFusionCount);
        writer.WriteLong(petFusionTime);
        writer.WriteInt(account.PrestigeLevel);
        writer.WriteLong(character.LastModified.ToEpochSeconds());
        writer.WriteInt(1); // count for long list (charObj+0x1B8 region)
        writer.WriteLong(session.CharacterId);
        writer.WriteInt(); // count for long list (charObj+0x1E8 region)
        // charObj+0x120c, the Maple Survival level (Unk_UserProxy +0x1ac, PC::FUN_141663b10): at 5 or more the
        // client shows the SURVIVAL_LEVEL nametag icon of the level (nametagsymboltable.cpp:277, 297).
        writer.WriteShort((short) Math.Clamp(account.SurvivalLevel, 0, short.MaxValue));
        writer.WriteLong();
    }
}

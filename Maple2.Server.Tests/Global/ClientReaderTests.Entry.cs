using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Packets.Helper;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Game.PacketHandlers;
using Maple2.Server.Tests.Game.Packets;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ModelStateSync = Maple2.Model.Game.StateSync;
using ReadStateSync = Ms2.Net.Packets.StateSync;
using ServerJobPacket = Maple2.Server.Game.Packets.JobPacket;
using ReadJobPacket = Ms2.Net.Packets.JobPacket;
using ServerSkillPointPacket = Maple2.Server.Game.Packets.SkillPointPacket;
using ReadSkillPointPacket = Ms2.Net.Packets.SkillPointPacket;
using ModelSlot = Maple2.Model.Enum.EquipSlot;

namespace Maple2.Server.Tests.Global;

// The packets of the way from the character list to a map and of the walking there.
public partial class ClientReaderTests {
    internal static void AtEnd(ByteReader reader) => Assert.That(reader.Available, Is.Zero, "the client reads to the end");

    // The movement record's payloads by the server's names: the skill and its level, the vector and text, the number and
    // text, the animation, and the two the global client has alone.
    private static ModelStateSync Moving() => new() {
        State = ActorState.Walk,
        SubState = (ActorSubState) 2,
        Position = new Vector3(100, -200, 300),
        Rotation = 900,
        Animation = 9,
        Speed = new Vector3(4, 5, 6),
        Unknown1 = 2,
        Rotation2 = 7,
        Unknown3 = 8,
        SyncNumber = 77,
    };

    [Test]
    public void CharacterListWithACharacter() {
        var test = new TestGameSession();
        Item gear = test.Store(TestGameSession.Metadata(13000001, slot: ModelSlot.RH, type: 1), group: ItemGroup.Gear, slot: ModelSlot.RH);
        GameSession session = test.Start();
        Player player = session.Player;
        player.Character.DeleteTime = 123;
        var equips = new Dictionary<ItemGroup, List<Item>> { [ItemGroup.Gear] = [session.Item.Equips.Gear[ModelSlot.RH]] };

        foreach (ByteWriter packet in new[] {
                     CharacterListPacket.AddEntries(player.Account, [(player.Character, equips)]),
                     CharacterListPacket.AppendEntry(player.Account, player.Character, equips),
                 }) {
            CharacterListMessage read = CharacterListMessage.Read(Wire(packet, Inbound.CharacterList), "NA", Client);
            CharacterEntry entry = read.Entries.Single();
            Assert.Multiple(() => {
                Assert.That(entry.User.Name, Is.EqualTo(player.Character.Name));
                Assert.That(entry.DeleteTime, Is.EqualTo(123));
                Assert.That(entry.Equips.Single().Uid, Is.EqualTo(gear.Uid));
                Assert.That(entry.Equips.Single().Slot, Is.EqualTo(Ms2.Net.Packets.EquipSlot.RH), "by its name");
                Assert.That(entry.HasSkinTab, Is.False);
            });
        }
    }

    [Test]
    public void CharacterListAnswers() {
        CharacterListMessage Read(ByteWriter packet) => CharacterListMessage.Read(Wire(packet, Inbound.CharacterList), "NA", Client);
        Assert.Multiple(() => {
            Assert.That(Read(CharacterListPacket.StartList()).Command, Is.EqualTo(CharacterListCommand.StartList));
            Assert.That(Read(CharacterListPacket.EndList(true)).CheckNames, Is.True);
            CharacterListMessage delete = Read(CharacterListPacket.DeleteEntry(9, (CharacterDeleteError) 3));
            Assert.That((delete.CharacterId, delete.Error), Is.EqualTo((9L, 3)));
            CharacterListMessage begin = Read(CharacterListPacket.BeginDelete(9, 1000));
            Assert.That((begin.CharacterId, begin.Error, begin.DeleteTime), Is.EqualTo((9L, 0, 1000L)));
            CharacterListMessage cancel = Read(CharacterListPacket.CancelDelete(9));
            Assert.That((cancel.CharacterId, cancel.Error), Is.EqualTo((9L, 0)));
            CharacterCreateAnswer refused = CharacterCreateAnswer.Read(Wire(CharacterListPacket.CreateError(CharacterCreateError.s_char_err_already_taken), Inbound.CharacterCreate));
            Assert.That(refused.Kind, Is.EqualTo((byte) CharacterCreateError.s_char_err_already_taken));
        });
    }

    [Test]
    public void ServerEnterOfAPlayer() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        ServerEnter read = ServerEnter.Read(Wire(ServerEnterPacket.Request(session.Player), Inbound.ServerEnter), Client);
        Assert.Multiple(() => {
            Assert.That(read.ObjectId, Is.EqualTo(session.Player.ObjectId));
            Assert.That(read.CharacterId, Is.EqualTo(session.CharacterId));
            Assert.That(read.Meso, Is.EqualTo(session.Player.Value.Currency.Meso));
            Assert.That(read.Gms2Strings, Has.Length.EqualTo(5));
        });
    }

    [Test]
    public void AnotherPlayerOnTheField() {
        var test = new TestGameSession();
        Item gear = test.Store(TestGameSession.Metadata(13000001, slot: ModelSlot.RH, type: 1), group: ItemGroup.Gear, slot: ModelSlot.RH);
        Item outfit2 = test.Store(TestGameSession.Metadata(11300002, slot: ModelSlot.HR, type: 1), group: ItemGroup.Outfit2, slot: ModelSlot.HR);
        GameSession session = FieldAddUserLayoutTests.Prepare(test);
        session.Player.Value.Character.Title = 0x01020304;
        session.Player.Position = new Vector3(1, 2, 3);

        FieldAddUser read = FieldAddUser.Read(Wire(FieldPacket.AddPlayer(session), Inbound.FieldAddUser), "NA", Client);
        Assert.Multiple(() => {
            Assert.That(read.ObjectId, Is.EqualTo(session.Player.ObjectId));
            Assert.That(read.User.Name, Is.EqualTo(session.Player.Value.Character.Name));
            Assert.That((read.Position.X, read.Position.Y, read.Position.Z), Is.EqualTo((1f, 2f, 3f)));
            Assert.That(read.Title, Is.EqualTo(0x01020304));
            Assert.That(read.Equips.Select(item => (item.Uid, item.Slot)), Is.EqualTo(new[] { (gear.Uid, Ms2.Net.Packets.EquipSlot.RH) }));
            Assert.That(read.Outfit2.Select(item => (item.Uid, item.Slot)), Is.EqualTo(new[] { (outfit2.Uid, Ms2.Net.Packets.EquipSlot.HR) }));
            Assert.That(read.SurvivalSkins, Is.Empty);
            Assert.That(read.WeddingState, Is.Zero);
        });
    }

    [TestCase(Job.Thief)]
    [TestCase(Job.ThiefII)]
    public void JobAndSkills(Job job) {
        var test = new TestGameSession();
        test.Start();
        FieldPlayer player = test.Session.Player;
        foreach ((Func<ByteWriter> make, int mode) in new (Func<ByteWriter>, int)[] {
                     (() => ServerJobPacket.Notify(player, JobLayoutTests.Info(job)), 0),
                     (() => ServerJobPacket.Advance(player, JobLayoutTests.Info(job)), 2),
                     (() => ServerJobPacket.Load(player, JobLayoutTests.Info(job)), 8),
                     (() => ServerJobPacket.Update(player, JobLayoutTests.Info(job)), 9),
                 }) {
            ByteReader reader = Wire(make(), Inbound.Job);
            ReadJobPacket read = ReadJobPacket.Read(reader, Client);
            AtEnd(reader);
            Assert.Multiple(() => {
                Assert.That((read.ObjectId, read.Mode), Is.EqualTo((player.ObjectId, mode)));
                Assert.That((read.Book.Rank, read.Book.JobGroup), Is.EqualTo(((int) job % 10 + 1, (int) JobCode.Thief)));
                Assert.That(read.Book.Skills, Is.EqualTo(new[] { new BookSkill(10700081, 3, true, true, false) }));
            });
        }
    }

    // The ranks are counted from 0 on the wire; the client's reader gives them from 1.
    [Test]
    public void SkillPoints() {
        var points = new SkillPoint();
        points[SkillPointSource.Chapter][1] = 4;
        ByteReader reader = Wire(ServerSkillPointPacket.Sources(points), Inbound.SkillPoint);
        ReadSkillPointPacket read = ReadSkillPointPacket.Read(reader, Client);
        AtEnd(reader);
        Assert.That(read.First, Is.EqualTo(4));
        Assert.That(read.Sources.Single(source => source.Source == (int) SkillPointSource.Chapter).Entries, Does.Contain((2, 4)));
    }

    [Test]
    public void Emotes() {
        var unlock = new Unlock();
        unlock.LearnEmote(90200011, 1700000000);
        ByteReader reader = Wire(EmotePacket.Load(unlock.Emotes.Select(unlock.GetEmote).ToList()), Inbound.Emote);
        var list = (EmoteMessage.List) EmoteMessage.Read(reader, Client);
        AtEnd(reader);
        Assert.That(list.Entries.Single().Id, Is.EqualTo(90200011));

        reader = Wire(EmotePacket.Learn(unlock.GetEmote(90200011)), Inbound.Emote);
        var learned = (EmoteMessage.Learn) EmoteMessage.Read(reader, Client);
        AtEnd(reader);
        Assert.That(learned.Entry.Id, Is.EqualTo(90200011));
    }

    [Test]
    public void UserEnv() {
        UserEnvMessage Read(ByteWriter packet) => UserEnvMessage.Read(Wire(packet, Inbound.UserEnv));
        Assert.Multiple(() => {
            Assert.That(((UserEnvMessage.Titles) Read(UserEnvPacket.LoadTitles(new HashSet<int> { 5, 6 }))).Ids, Is.EqualTo(new uint[] { 5, 6 }));
            Assert.That(((UserEnvMessage.Collection) Read(UserEnvPacket.ItemCollects(new Dictionary<int, byte> { [7] = 2 }))).Grades, Is.EqualTo(new Dictionary<uint, byte> { [7] = 2 }));
            Assert.That(((UserEnvMessage.GatheringCounts) Read(UserEnvPacket.GatheringCounts(new Dictionary<int, int> { [8] = 3 }))).Counts, Is.EqualTo(new Dictionary<int, int> { [8] = 3 }));
        });
    }

    // The gathers in other players' homes are the packet's second list.
    [Test]
    public void GatheringCountsOfOtherHomes() {
        ByteReader reader = Wire(UserEnvPacket.GatheringCounts(new Dictionary<int, int> { [8] = 3, [-8] = 2, [-9] = 1 }), Inbound.UserEnv);
        var counts = (UserEnvMessage.GatheringCounts) UserEnvMessage.Read(reader);
        AtEnd(reader);
        Assert.That(counts.Counts, Is.EqualTo(new Dictionary<int, int> { [8] = 3 }));
        Assert.That(counts.Second, Is.EqualTo(new Dictionary<int, int> { [8] = 2, [9] = 1 }));
    }

    [Test]
    public void FieldProperties() {
        ByteReader reader = Wire(FieldPropertyPacket.Load([
            new FieldPropertyAmbientLight { Color = new Byte3(1, 2, 3), Fade = true, FadeSeconds = 0.5f },
            new FieldPropertyDirectionalLight { DiffuseColor = new Byte3(4, 5, 6), SpecularColor = new Byte3(7, 8, 9), FadeSeconds = 0.25f },
            new FieldPropertyGravity(2.5f),
        ]), Inbound.FieldProperty);
        var list = (FieldPropertyMessage.List) FieldPropertyMessage.Read(reader, Client);
        AtEnd(reader);
        Assert.That(list.Properties.Select(property => property.GetType().Name), Is.EqualTo(new[] { "AmbientLight", "DirectionalLight", "Gravity" }));
    }

    [TestCase(0)]
    [TestCase(4000000001)]
    public void DroppedItem(long receiverId) {
        var fieldItem = new FieldItem(null!, 7001, Gear()) {
            Position = new Vector3(10, 20, 30), ReceiverId = receiverId, Type = DropType.Default, DropKind = ItemDropKind.NpcDeath,
        };
        ByteReader reader = Wire(FieldPacket.DropItem(fieldItem), Inbound.FieldAddItem);
        FieldAddItem read = FieldAddItem.Read(reader, Client);
        AtEnd(reader);
        Assert.Multiple(() => {
            Assert.That((read.ObjectId, read.ItemId, read.Amount, read.OwnerUid), Is.EqualTo((7001, GearId, 6, receiverId)));
            Assert.That((read.Position.X, read.Position.Y, read.Position.Z), Is.EqualTo((10f, 20f, 30f)));
            Assert.That((read.Rarity, read.DropKind), Is.EqualTo((4, (ushort) ItemDropKind.NpcDeath)));
        });
    }

    [Test]
    public void EquipOnAndOff() {
        var test = new TestGameSession();
        test.Start();
        Item item = new(TestGameSession.Metadata(11400001, ModelSlot.CL), 1) { Uid = 0x0102030405, Rarity = 3, Slot = (short) ModelSlot.CL };
        ItemPutOn read = ItemPutOn.Read(Wire(EquipPacket.EquipItem(test.Session.Player, item, 1), Inbound.ItemPutOn), Client);
        Assert.That((read.ObjectId, read.Kind, read.Item.Uid, read.Item.Slot), Is.EqualTo((test.Session.Player.ObjectId, (byte) 1, 0x0102030405L, Ms2.Net.Packets.EquipSlot.CL)));
    }

    [Test]
    public void GuideObjects() {
        FieldGuideObject Guide(IGuideObject value) => new(null!, 17, value) { CharacterId = 900, Position = new Vector3(1, 2, 3) };
        var construction = (GuideObjectMessage.Create) GuideObjectMessage.Read(Wire(GuideObjectPacket.Create(Guide(new ConstructionGuideObject())), Inbound.GuideObject), Client);
        Assert.That((construction.GuideId, construction.OwnerUid), Is.EqualTo((17, 900L)));
        var magic = (GuideObjectMessage.Create) GuideObjectMessage.Read(Wire(GuideObjectPacket.Create(Guide(new SkillMagicControlGuide())), Inbound.GuideObject), Client);
        Assert.That(magic.Magic, Is.Not.Null);
    }

    [Test]
    public void HomeProfile() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        ByteReader reader = Wire(CubePacket.UpdateProfile(session.Player.Value), Inbound.ResponseCube);
        Assert.That(reader.ReadByte(), Is.EqualTo(ResponseCubeHomeInfo.Mode));
        Assert.That(ResponseCubeHomeInfo.Read(reader, Client).Field28, Is.EqualTo(session.Player.Value.Home.Name));
    }

    [Test]
    public void CharacterInfoOfAPlayer() {
        var test = new TestGameSession();
        Item gear = test.Store(TestGameSession.Metadata(13000001, slot: ModelSlot.RH, type: 1), group: ItemGroup.Gear, slot: ModelSlot.RH);
        GameSession session = test.Start();
        ByteReader reader = Wire(PlayerInfoPacket.Load(session), Inbound.CharacterInfo);
        Assert.That((reader.ReadLong(), reader.ReadByte()), Is.EqualTo((session.CharacterId, (byte) 1)));
        PcDataPack read = PcDataPack.Read(reader, Client);
        AtEnd(reader);
        Assert.That(read.Equips.Select(item => (item.Uid, item.Slot)), Is.EqualTo(new[] { (gear.Uid, Ms2.Net.Packets.EquipSlot.RH) }));
    }

    // Each payload alone and all of them: what the server writes, the client's reader reads.
    [TestCase(ModelStateSync.Flag.None)]
    [TestCase(ModelStateSync.Flag.Flag1 | ModelStateSync.Flag.Flag3)]
    [TestCase(ModelStateSync.Flag.Animation)]
    [TestCase(ModelStateSync.Flag.Flag5)]
    [TestCase(ModelStateSync.Flag.Flag6)]
    [TestCase(ModelStateSync.Flag.Flag1 | ModelStateSync.Flag.Flag3 | ModelStateSync.Flag.Animation | ModelStateSync.Flag.Flag5 | ModelStateSync.Flag.Flag6)]
    public void MovementOfAnotherPlayer(ModelStateSync.Flag flags) {
        ModelStateSync sync = Moving();
        sync.Flags = flags;
        sync.Flag1Unknown = 10500001;
        sync.Flag3Unknown = 4;
        sync.AnimationName = "Walk_A";
        sync.Flag5Unknown1 = new Vector3(1, 2, 3);
        sync.Flag5Unknown2 = "five";
        sync.Flag6Unknown1 = 66;
        sync.Flag6Unknown2 = "six";

        using var buffer = new PoolByteWriter();
        buffer.Player(42, sync);
        ReadStateSync read = UserSyncIn.Read(Wire(new ByteWriter(buffer.ToArray(), buffer.Length), Inbound.UserSync), Client).Records.Single();
        Assert.Multiple(() => {
            Assert.That((read.State, read.SubState, read.SyncNumber), Is.EqualTo(((byte) ActorState.Walk, (byte) 2, 77)));
            Assert.That((read.Position.X, read.Position.Y, read.Position.Z), Is.EqualTo(((short) 100, (short) -200, (short) 300)));
            Assert.That((read.Rotation, read.Animation, read.Unknown1, read.Rotation2, read.Unknown3), Is.EqualTo(((short) 900, (byte) 9, (byte) 2, (short) 7, (short) 8)));
            if (flags.HasFlag(ModelStateSync.Flag.Flag1)) Assert.That((read.Flag1Value, read.Flag3Value), Is.EqualTo((10500001, (short) 4)));
            if (flags.HasFlag(ModelStateSync.Flag.Animation)) Assert.That(read.AnimationName, Is.EqualTo("Walk_A"));
            if (flags.HasFlag(ModelStateSync.Flag.Flag5)) Assert.That(read.Flag5Text, Is.EqualTo("five"));
            if (flags.HasFlag(ModelStateSync.Flag.Flag6)) Assert.That((read.Flag2Value, read.Flag2Text), Is.EqualTo((66, "six")));
        });
    }

    // The other way: the client's records, with each of its six payloads, come out as they went in, and the tick of a
    // record is the server's one.
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(4)]
    [TestCase(8)]
    [TestCase(16)]
    [TestCase(32)]
    [TestCase(63)]
    [TestCase(0, ActorState.CoupleEmotion)]
    [TestCase(63, ActorState.CoupleEmotion)]
    public void MovementOfTheClient(int bits, ActorState state = ActorState.Walk) {
        var record = new ReadStateSync {
            State = (byte) state, Gms2Wire = true, Flags = (ReadStateSync.Flag) bits, SyncNumber = 5, Animation = 0x89, Float1 = 1, Float2 = 2,
            Flag1Value = 10500001, Flag3Value = 4, Flag5Text = "five", Flag2Value = 66, Flag2Text = "six", AnimationName = "Walk_A", Flag6Value = 7, Flag6Text = "seven",
            SpecialTail = Enumerable.Range(0, 33).Select(value => (byte) value).ToArray(), Gms2ServerTick = 222,
        };
        var bytes = new ByteWriter();
        record.WriteGms2(bytes);

        ByteReader reader = Request(new UserSyncOut { SyncNumber = 3, ServerTick = 1000, ClientTick = 900, Records = { (record, 111), (record, 112) } }, RecvOp.UserSync);
        Assert.That((reader.ReadByte(), reader.ReadInt(), reader.ReadInt()), Is.EqualTo(((byte) 3, 1000, 900)));
        ModelStateSync[] read = GuideObjectSyncHandler.ReadRecords(reader, out int[] ticks)!;
        AtEnd(reader);
        Assert.That(ticks, Is.EqualTo(new[] { 222, 222 }));
        foreach (ModelStateSync sync in read) {
            var again = new ByteWriter();
            sync.WriteTo(again);
            Assert.That(Convert.ToHexString(again.ToArray()), Is.EqualTo(Convert.ToHexString(bytes.ToArray())));
        }
    }

    // A whole request, as the handler takes it: the player stands where the client says.
    [Test]
    public void WalkingMovesThePlayer() {
        TestGameSession test = SyncNumberTests.Start();
        var record = new ReadStateSync { State = (byte) ActorState.Walk, Gms2Wire = true, Position = new Ms2.Net.Packets.Vector3S(100, 20, 30), Unknown1 = 2 };
        ByteReader reader = Request(new UserSyncOut { ServerTick = 1000, ClientTick = 900, Records = { (record, 111) } }, RecvOp.UserSync);
        new UserSyncHandler().Handle(test.Session, reader);
        AtEnd(reader);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(100).Within(0.01f));
    }

    [Test]
    public void StateSkillOfAnotherPlayer() {
        var test = new TestGameSession();
        test.Start();
        FieldPlayer player = test.Session.Player;
        StateSkill read = StateSkill.Read(Wire(SkillPacket.StateSkill(player, 80010087, 9_000_000_001, 77), Inbound.StateSkill), Client);
        Assert.Multiple(() => {
            Assert.That((read.ActorId, read.CastUid, read.SkillId, read.State), Is.EqualTo((player.ObjectId, 9_000_000_001L, 80010087, (int) player.State)));
            Assert.That((read.ItemId, read.Tick, read.Rest.Length), Is.EqualTo((0, 77, 0)));
        });
    }

    [Test]
    public void EquipRequests() {
        ByteReader reader = Request(new ItemEquipRequest(8001, (byte) Ms2.Net.Packets.EquipSlot.OH, 1), RecvOp.ItemEquip);
        Assert.That((reader.ReadByte(), reader.ReadLong(), reader.ReadSlot(), reader.ReadByte()), Is.EqualTo(((byte) 0, 8001L, ModelSlot.OH, (byte) 1)));
        AtEnd(reader);
        reader = Request(new FittingDollEquipRequest(1, 2, (byte) Ms2.Net.Packets.EquipSlot.CL), RecvOp.FittingDoll);
        Assert.That((reader.ReadByte(), reader.ReadLong(), reader.ReadLong(), reader.ReadSlot()), Is.EqualTo(((byte) 2, 1L, 2L, ModelSlot.CL)));
        AtEnd(reader);
        // Taken off (global client 1409a02e0): the slot by name here too.
        var takeOff = new ByteWriter();
        takeOff.WriteByte(7);
        takeOff.WriteLong(1);
        takeOff.WriteUnicodeString("CL");
        reader = new ByteReader(takeOff.ToArray(), 0);
        Assert.That((reader.ReadByte(), reader.ReadLong(), reader.ReadSlot()), Is.EqualTo(((byte) 7, 1L, ModelSlot.CL)));
        AtEnd(reader);
    }

    // One time behind the two names, that of the state (global client 14041c850); the Korean client reads two.
    [TestCase(MaritalStatus.Single, 0)]
    [TestCase(MaritalStatus.Engaged, 1000)]
    [TestCase(MaritalStatus.Married, 2000)]
    public void CoupleRecord(MaritalStatus status, long time) {
        var writer = new ByteWriter();
        new MarriageInfo { Status = status, CreationTime = 1000, MarriageTime = 2000, Partner1Name = "ab", Partner2Name = "c" }.WriteTo(writer);
        var reader = new ByteReader(writer.ToArray(), 0);
        Assert.That((reader.ReadShort(), reader.ReadUnicodeString(), reader.ReadUnicodeString(), reader.ReadLong()),
            Is.EqualTo(((short) status, "ab", "c", time)));
        AtEnd(reader);
    }

    // Every slot has the same name in both, and a name that is none is no slot.
    [Test]
    public void SlotNames() {
        Assert.Multiple(() => {
            foreach (ModelSlot slot in Enum.GetValues<ModelSlot>().Where(slot => slot != ModelSlot.Unknown)) {
                Assert.That((byte) ItemReader.ParseSlotName(slot.ToString()), Is.EqualTo((byte) slot), slot.ToString());
            }
            Assert.That(EquipPacketHelper.SlotOf("nothing"), Is.EqualTo(ModelSlot.Unknown));
            Assert.That(EquipPacketHelper.SlotOf("1"), Is.EqualTo(ModelSlot.Unknown), "a number is no name");
        });
    }

    // Every trigger packet behind the camera modes: the client's reader takes the mode for the Korean one and reads to the end.
    [Test]
    public void TriggerPackets() {
        var fighter = new TriggerPacket.PvpFighter(1, 2, 3, 4, 5);
        (byte Mode, ByteWriter Packet, Action<ByteReader> Read)[] rows = [
            (TriggerObjects.Ui, TriggerPacket.UiGuide(7), r => Assert.That(TriggerObjects.ReadUi(r).Id, Is.EqualTo(7))),
            (TriggerObjects.Ui, TriggerPacket.UiShowSummary(7, 8, 9), r => Assert.That(TriggerObjects.ReadUi(r).Duration, Is.EqualTo(9))),
            (TriggerObjects.Ui, TriggerPacket.UiHideSummary(7), r => Assert.That(TriggerObjects.ReadUi(r).Id, Is.EqualTo(7))),
            (TriggerObjects.Ui, TriggerPacket.UiStartMovie("a.usm", 2), r => {
                TriggerUiCommand read = TriggerObjects.ReadUi(r);
                Assert.That((read.Sub, read.Path, read.Id), Is.EqualTo((TriggerObjects.UiStartMovie, "a.usm", 2)));
            }),
            (TriggerObjects.Ui, TriggerPacket.UiSkipMovie(2), r => Assert.That(TriggerObjects.ReadUi(r).Sub, Is.EqualTo(TriggerObjects.UiStopMovie))),
            (TriggerObjects.Ui, TriggerPacket.UiEmotionSequence(["a", "b"]), r => Assert.That(TriggerObjects.ReadUi(r).Emotions, Is.EqualTo(new[] { "a", "b" }))),
            (TriggerObjects.Ui, TriggerPacket.UiEmotionLoop("a", 5, true), r => Assert.That(TriggerObjects.ReadUi(r).Value, Is.EqualTo(5))),
            (TriggerObjects.Ui, TriggerPacket.UiFaceEmotion(5, "a"), r => Assert.That(TriggerObjects.ReadUi(r).Text, Is.EqualTo("a"))),
            (TriggerObjects.Ui, TriggerPacket.UiPlayerRotation(new Maple2.Model.Common.Vector3S(0, 0, 90)), r => Assert.That(TriggerObjects.ReadUi(r).Point.Z, Is.EqualTo(90))),
            (TriggerObjects.Ui, TriggerPacket.UiLookAt(new Vector3(1, 2, 3)), r => Assert.That(TriggerObjects.ReadUi(r).Point, Is.EqualTo(new Vector3(1, 2, 3)))),
            (TriggerObjects.Ui, TriggerPacket.UiTypingGame(4, 5), r => Assert.That(TriggerObjects.ReadUi(r).Value, Is.EqualTo(5))),
            (TriggerObjects.Dialog, TriggerPacket.TimerDialog(new TickTimer(1000)), r => Assert.That(TriggerObjects.ReadDialog(r, Client).Duration, Is.EqualTo(1000))),
            (TriggerObjects.Dialog, TriggerPacket.PvpObserverDialog(9, fighter, fighter), r => Assert.That(TriggerObjects.ReadDialog(r, Client).Match.Second.Wins, Is.EqualTo(4))),
            (TriggerObjects.Dialog, TriggerPacket.PvpPlayerDialog(9, fighter, fighter, 3), r => Assert.That(TriggerObjects.ReadDialog(r, Client).Match.Second.Rating, Is.EqualTo(5))),
            (TriggerObjects.Dialog, TriggerPacket.PvpRankingDialog(9), r => Assert.That(TriggerObjects.ReadDialog(r, Client).Duration, Is.EqualTo(9))),
            (TriggerObjects.Dialog, TriggerPacket.PvpTeamScoreDialog(9), r => Assert.That(TriggerObjects.ReadDialog(r, Client).Duration, Is.EqualTo(9))),
            (TriggerObjects.TextPopup, TriggerPacket.EditScript("ab"), r => Assert.That(TriggerObjects.ReadTextPopup(r), Is.EqualTo("ab"))),
            (TriggerObjects.BoxResult, TriggerPacket.ResetScript(), r => Assert.That(TriggerObjects.ReadBoxResult(r), Is.Zero)),
            (TriggerObjects.LoadEffects, TriggerPacket.LoadEffects([(3, "a", true, 1, 90)]), r => Assert.That(TriggerObjects.ReadLoadEffects(r).Count, Is.EqualTo(1))),
            (TriggerObjects.AddEffect, TriggerPacket.AddEffect(3, "a"), r => Assert.That(TriggerEffectNif.Read(r).NifPath, Is.EqualTo("a"))),
            (TriggerObjects.RemoveEffect, TriggerPacket.RemoveEffect(3), r => Assert.That(r.ReadInt(), Is.EqualTo(3))),
            (TriggerObjects.RandomTargetSequence, TriggerPacket.Effect1([3, 4], "a"), r =>
                Assert.That(TriggerObjects.ReadRandomTargetEffect(TriggerObjects.RandomTargetSequence, r).ObjectIds, Is.EqualTo(new[] { 3, 4 }))),
            (TriggerObjects.RandomTargetFlicker, TriggerPacket.Effect2([3, 4], "a"), r =>
                Assert.That(TriggerObjects.ReadRandomTargetEffect(TriggerObjects.RandomTargetFlicker, r).EffectName, Is.EqualTo("a"))),
            (TriggerObjects.RandomTarget3, TriggerPacket.EffectStop(), _ => { }),
            (TriggerObjects.SidePopup, TriggerPacket.SidePopupTalk(script: "a"), r => Assert.That(TriggerObjects.ReadSidePopup(r).NpcOrDuration, Is.Zero)),
            (TriggerObjects.SetVisibleUi, TriggerPacket.SetVisibleUi(true, "a"), r => Assert.That(TriggerObjects.ReadSetVisibleUi(r).Names, Is.EqualTo("a"))),
            (TriggerObjects.DuelHpBar, TriggerPacket.DuelHpBar(true, 3, 4, 5), r => Assert.That(TriggerObjects.ReadDuelHpBar(r).BarCount, Is.EqualTo(5))),
        ];
        for (int i = 0; i < rows.Length; i++) {
            ByteReader reader = Wire(rows[i].Packet, Inbound.Trigger);
            Assert.That(TriggerObjects.ClientType(reader.ReadByte(), Client), Is.EqualTo(rows[i].Mode), $"row {i}");
            rows[i].Read(reader);
            Assert.That(reader.Available, Is.Zero, $"row {i}: the client reads to the end");
        }
    }

    // The later modes are one lower in the global client: the movie's answer is 8, not 9.
    [Test]
    public void TriggerRequests() {
        TestGameSession test = SyncNumberTests.Start();
        typeof(FieldManager).GetField(nameof(FieldManager.Widgets))!.SetValue(test.Session.Field, new Dictionary<string, Maple2.Server.Game.Model.Widget.Widget>());
        foreach (IProfileOutPacket packet in new IProfileOutPacket[] { new CutSceneExitTrigger(1), new GuideServerTriggerEvent(1) }) {
            ByteReader reader = Request(packet, RecvOp.Trigger);
            new TriggerHandler().Handle(test.Session, reader);
            AtEnd(reader);
        }
    }

    // Without the "ride alone" byte: the item's uid is read whole, and the look behind it is left.
    [Test]
    public void RideRequest() {
        TestGameSession test = SyncNumberTests.Start();
        test.EnterMap(TestGameSession.Map(2000001) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) });
        test.Session.Ride = new RideManager(test.Session);
        ByteReader reader = Request(new RideOnItemRequest(50600001, 1, false), RecvOp.RequestRide);
        int look = reader.Available - 22;
        new RideHandler { RideMetadata = null! }.Handle(test.Session, reader);
        Assert.That(reader.Available, Is.EqualTo(look));
    }

    [Test]
    public void InteractRequests() {
        foreach (IProfileOutPacket packet in new IProfileOutPacket[] { new InteractObjectStartRequest("ab"), new InteractObjectCompleteRequest("ab") }) {
            ByteReader reader = Request(packet, RecvOp.InteractObject);
            reader.ReadByte();
            Assert.That(InteractRules.ReadNames(reader), Is.EqualTo(new[] { "ab" }));
            AtEnd(reader);
        }
    }
}

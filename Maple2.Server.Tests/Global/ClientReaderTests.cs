using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Login;
using Maple2.Tools;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ItemStats = Maple2.Model.Game.ItemStats;
using ItemEnchant = Maple2.Model.Game.ItemEnchant;
using ItemLimitBreak = Maple2.Model.Game.ItemLimitBreak;
using ItemSocket = Maple2.Model.Game.ItemSocket;

namespace Maple2.Server.Tests.Global;

// The global client's packets (CLIENT_VERSION=12), read to the last byte by the client's own network library, and the
// requests that library writes, read by this server. Built only with -p:Ms2NetDll=<path of Ms2.Net.dll>, run with
// CLIENT_VERSION=12 in the environment.
[NonParallelizable] // the reader's item tables are process wide
public partial class ClientReaderTests {
    private const int GearId = 11300001;
    private const int BadgeId = 70100001;
    private const int PetId = 60000001;
    private static readonly ProtocolProfile Client = ProtocolProfile.Gms2;

    [OneTimeSetUp]
    public void OneTimeSetUp() {
        if (!Maple2.Tools.ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
        ItemReader.SlotOf = _ => Ms2.Net.Packets.EquipSlot.Unknown;
        ItemReader.ExtraOf = id => id switch { BadgeId => ItemExtra.Gem, PetId => ItemExtra.Pet, _ => ItemExtra.None };
        ItemReader.Known = null;
    }

    // As the send worker sends it: the number changed, then read by the client.
    internal static ByteReader Wire(ByteWriter packet, Inbound op) {
        byte[]? sent = WireNumbers.ForGms2(packet.ToArray());
        Assert.That(sent, Is.Not.Null);
        Assert.That(Client.Is(BitConverter.ToUInt16(sent!), op), Is.True, $"0x{BitConverter.ToUInt16(sent!):X4} is not {op}");
        return new ByteReader(sent!, sizeof(ushort));
    }

    // As the receive loop hands it to a handler: the client's bytes, the number changed, the reader behind it.
    internal static ByteReader Request(IOutPacket packet, RecvOp op) {
        var writer = new ByteWriter();
        writer.Write<ushort>(Client.Number(packet.Op));
        if (packet is IProfileOutPacket byProfile) {
            byProfile.Write(writer, Client);
        } else {
            packet.Write(writer);
        }
        byte[] bytes = writer.ToArray();
        WireNumbers.ReadGms2(bytes, bytes.Length);
        Assert.That((RecvOp) BitConverter.ToUInt16(bytes), Is.EqualTo(op));
        return new ByteReader(bytes, sizeof(ushort));
    }

    private static Item Gear() => new(TestGameSession.Metadata(GearId), 4, 6) {
        Uid = 8001,
        Slot = 12,
        Stats = new ItemStats([
            new() { [BasicAttribute.Strength] = new BasicOption(17), [BasicAttribute.BonusAtk] = new BasicOption(9), [BasicAttribute.Piercing] = new BasicOption(16) },
            new() { [BasicAttribute.Defense] = new BasicOption(210) },
        ], [
            new() { [SpecialAttribute.BossNpcDamage] = new SpecialOption(25) },
            new() { [SpecialAttribute.HpOnKill] = new SpecialOption(300) },
            new(),
            new() { [SpecialAttribute.CriticalDamage] = new SpecialOption(40) },
            new() { [SpecialAttribute.TotalDamage] = new SpecialOption(12) },
        ], 40300001),
        Enchant = new ItemEnchant(7, 3500, 2, 9, new() { [BasicAttribute.MinWeaponAtk] = new BasicOption(251), [BasicAttribute.Health] = new BasicOption(30) }),
        LimitBreak = new ItemLimitBreak(3, new Dictionary<BasicAttribute, BasicOption> { [BasicAttribute.MaxWeaponAtk] = new BasicOption(120), [BasicAttribute.Piercing] = new BasicOption(60) },
            new Dictionary<SpecialAttribute, SpecialOption> { [SpecialAttribute.BossNpcDamage] = new SpecialOption(15) }),
        Socket = new ItemSocket(3, [new ItemGemstone(40000001, new ItemBinding(44, "owner"), new ItemStats()), null]),
    };

    private static void IsGear(EquipItem read) {
        Assert.Multiple(() => {
            Assert.That((read.Id, read.Uid, read.InventorySlot, read.Rarity, read.Amount), Is.EqualTo((GearId, 8001L, (short) 12, 4, 6)));
            Assert.That(read.Options.Stat[0], Is.EquivalentTo(new Dictionary<int, int> { [0] = 17, [33] = 9, [(int) BasicAttribute.Piercing] = 0 }));
            Assert.That(read.Options.StatRate[0][(int) BasicAttribute.Piercing], Is.EqualTo(0.016f));
            Assert.That(read.Options.Stat[1][(int) BasicAttribute.Defense], Is.EqualTo(210));
            Assert.That(read.Options.SpecialRate[0][(int) SpecialAttribute.BossNpcDamage], Is.EqualTo(0.025f));
            Assert.That(read.Options.Special[1][(int) SpecialAttribute.HpOnKill], Is.EqualTo(300));
            Assert.That(read.Options.TitleActive, Is.True);
            Assert.That(read.Options.SpecialRate[4][(int) SpecialAttribute.TotalDamage], Is.EqualTo(0.012f));
            Assert.That(read.Options.MergeIds, Is.EqualTo(new[] { 0, 0, 0, 0, 40300001, 0, 0, 0, 0 }));
            Assert.That((read.Enchant.Level, read.Enchant.OptionRates[(int) BasicAttribute.MinWeaponAtk], read.Enchant.Options[(int) BasicAttribute.Health]), Is.EqualTo((7, 0.251f, 30)));
            Assert.That((read.LimitBreak.Level, read.LimitBreak.StatRate[(int) BasicAttribute.MaxWeaponAtk], read.LimitBreak.SpecialRate[(int) SpecialAttribute.BossNpcDamage]), Is.EqualTo((3, 0.12f, 0.015f)));
            Assert.That(read.LimitBreak.StatRate[(int) BasicAttribute.Piercing], Is.EqualTo(0.06f));
            Assert.That((read.Socket.MaxSlot, read.Socket.Gems.Count, read.Socket.Gems[0].BindName, read.Socket.Gems[1]), Is.EqualTo(((byte) 3, 2, "owner", (SocketGem?) null)));
        });
    }

    [Test]
    public void Hello() {
        LoginSession session = new TestLoginSession().Start();
        byte[] hello = session.WriteHello().ToArray();
        byte[] frame = [0, 0, .. BitConverter.GetBytes(hello.Length), .. hello];

        Assert.That(Handshake.TryParse(frame, out Handshake read, out int consumed, Client), Is.True);
        Assert.That((read.Version, read.BlockIv, consumed), Is.EqualTo((12u, 12u, frame.Length)));
        Assert.That(ProtocolProfile.ForVersion(read.Version), Is.SameAs(Client));
    }

    [Test]
    public void VersionAnswer() {
        var test = new TestLoginSession();
        LoginSession session = test.Start();
        ByteReader packet = Request(ResponseVersion.For(Client), RecvOp.ResponseVersion);
        new Maple2.Server.Login.PacketHandlers.ResponseVersionHandler().Handle(session, packet);

        Assert.That(packet.Available, Is.EqualTo(0));
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(RequestPacket.Login().ToArray()) }));
    }

    [Test]
    public void ServerListLoadAndError() {
        ServerList list = ServerList.Read(Wire(ServerListPacket.Load("Name", [new IPEndPoint(IPAddress.Loopback, 7000)], [1, 2, 5], 3), Inbound.ServerList), Client);
        Assert.That((list.Servers.Count, list.Servers[0].Name), Is.EqualTo((1, "Name")));

        Assert.That(ServerList.Read(Wire(ServerListPacket.Error(), Inbound.ServerList), Client).Usable, Is.False);
    }

    private static ItemMessage Read(ByteWriter packet, params EquipItem[] bag) {
        ByteReader reader = Wire(packet, Inbound.ItemInventory);
        ItemMessage message = ItemMessage.Read(reader, uid => bag.FirstOrDefault(item => item.Uid == uid)!, Client);
        Assert.That(reader.Available, Is.EqualTo(0), message.GetType().Name);
        return message;
    }

    [Test]
    public void ItemInventoryWithItems() {
        var add = (ItemMessage.Add) Read(ItemInventoryPacket.Add(Gear()));
        IsGear(add.Item);

        Item badge = new(TestGameSession.Metadata(BadgeId)) { Uid = 8002, Badge = new ItemBadge(BadgeId, new bool[10]) };
        Item pet = new(TestGameSession.Metadata(PetId)) { Uid = 8003, Pet = new ItemPet { Name = "pet", Exp = 1234, Level = 6 } };
        var load = (ItemMessage.Load) Read(ItemInventoryPacket.Load([Gear(), badge, pet]));
        IsGear(load.Items[0]);
        Assert.That((load.Items[1].Uid, load.Items[1].GemId, load.Items[2].Uid, load.Items[2].PetName), Is.EqualTo((8002L, BadgeId, 8003L, "pet")));

        var tab = (ItemMessage.LoadTab) Read(ItemInventoryPacket.LoadTab(InventoryType.Badge, [badge]));
        Assert.That(tab.Items.Single().Uid, Is.EqualTo(8002));

        var update = (ItemMessage.Update) Read(ItemInventoryPacket.UpdateItem(Gear()), add.Item);
        Assert.That(update.Item.Options.MergeId, Is.EqualTo(40300001));
    }

    [Test]
    public void ItemInventoryWithoutItems() {
        Assert.Multiple(() => {
            Assert.That(Read(ItemInventoryPacket.Remove(8001)), Is.InstanceOf<ItemMessage.Remove>());
            Assert.That(Read(ItemInventoryPacket.UpdateAmount(8001, 5)), Is.EqualTo(new ItemMessage.Amount(8001, 5)));
            Assert.That(Read(ItemInventoryPacket.Move(1, 2, 3, 4)), Is.InstanceOf<ItemMessage.Move>());
            Assert.That(Read(ItemInventoryPacket.NotifyNew(8001, 6)), Is.InstanceOf<ItemMessage.NotifyNew>());
            Assert.That(Read(ItemInventoryPacket.ExpandComplete()), Is.InstanceOf<ItemMessage.ExpandComplete>());
            Assert.That(Read(ItemInventoryPacket.Reset(InventoryType.Lapenshard)), Is.InstanceOf<ItemMessage.Reset>());
            Assert.That(Read(ItemInventoryPacket.ExpandCount(InventoryType.Pets, 6)), Is.InstanceOf<ItemMessage.ExpandCount>());
            Assert.That(Read(ItemInventoryPacket.Error(Maple2.Model.Error.ItemInventoryError.s_err_inventory)), Is.InstanceOf<ItemMessage.Error>());
        });
    }

    // The requests change the bag as the Korean client's do: the numbers 10 and 11 of the global client are its 8 and 9.
    [Test]
    public void ItemInventoryRequests() {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(GearId, type: 4, slotMax: 10));
        GameSession session = test.Start();
        Item item = session.Field!.ItemDrop.CreateItem(GearId)!;
        Assert.That(session.Item.Inventory.Add(item, commit: true), Is.True);
        test.TakeSent();
        var handler = new ItemInventoryHandler();

        void Handle(IProfileOutPacket packet) {
            ByteReader reader = Request(packet, RecvOp.RequestItemInventory);
            handler.Handle(session, reader);
            Assert.That(reader.Available, Is.EqualTo(0));
        }

        Handle(new ItemInventorySortRequest((byte) item.Inventory, false));
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Has.Some.EqualTo(Convert.ToHexString(ItemInventoryPacket.Reset(item.Inventory).ToArray())));
        Handle(new ItemInventoryExpandRequest((byte) item.Inventory));
        Assert.That(test.TakeSentOps(), Is.Not.Empty);
    }

    // Every packet number of the two sides, by the client's own tables of both versions.
    [Test]
    public void PacketNumbers() {
        Assert.Multiple(() => {
            foreach (Inbound op in Enum.GetValues<Inbound>()) {
                // the client names no global number for these two
                if (op is Inbound.DataPatch or Inbound.ShutdownNotice) continue;
                // only the global client has this one (CSceneStateGame::OnItemTitleCount, a title item's new count), and no
                // packet of this server may come out as it: the Korean 0x5F is its 0x60, the Korean 0x60 its 0x62
                if (op == Inbound.ItemTitleCount) {
                    Assert.That(Client.Number(op), Is.EqualTo(0x61), op.ToString());
                    Assert.That(Enum.GetValues<SendOp>().Where(sent => WireNumbers.ToGms2(sent) == 0x61), Is.Empty, op.ToString());
                    continue;
                }
                ushort number = WireNumbers.ToGms2((SendOp) ProtocolProfile.Kms2525.Number(op));
                bool known = Client.TryInbound(number, out Inbound found);
                Assert.That(known ? found : (Inbound?) null, Is.EqualTo(number == WireNumbers.NONE ? (Inbound?) null : op), op.ToString());
            }
            foreach (Outbound op in Enum.GetValues<Outbound>().Where(Client.Has)) {
                // the original global client has no home blocks and cannot be told of them, so the request is not taken
                if (op == Outbound.HomeBlock) continue;
                Assert.That((ushort) WireNumbers.FromGms2(Client.Number(op)), Is.EqualTo(ProtocolProfile.Kms2525.Number(op)), op.ToString());
            }
        });
    }
}

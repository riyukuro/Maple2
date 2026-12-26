using System;
using System.Linq;
using Maple2.Model.Error;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Packets;
using Maple2.Tools;

namespace Maple2.Server.Tests.Core;

// The CLIENT_VERSION setting and the packet numbers of the global client.
public class ClientVersionTests {
    [TestCase(null, 2525u)]
    [TestCase(" ", 2525u)]
    [TestCase("2525", 2525u)]
    [TestCase(" 12 ", 12u)]
    public void TheSettingIsRead(string? value, uint version) {
        Assert.That(ClientVersion.TryRead(value, out uint read, out string error), Is.True);
        Assert.That((read, error), Is.EqualTo((version, string.Empty)));
    }

    [TestCase("13")]
    [TestCase("-12")]
    [TestCase("GMS2")]
    public void AnotherValueIsRefused(string value) {
        Assert.That(ClientVersion.TryRead(value, out _, out string error), Is.False);
        Assert.That(error, Does.Contain(value));
    }

    [TestCase(SendOp.RequestVersion, 0x01)]
    [TestCase(SendOp.ItemInventory, 0x21)]
    [TestCase(SendOp.Stat, 0x2F)]
    [TestCase(SendOp.Buddy, 0x63)]
    [TestCase(SendOp.LimitBreak, 0x130)]
    [TestCase(SendOp.Extension, 0x7E00)]
    [TestCase(SendOp.DpsStat, WireNumbers.NONE)]
    [TestCase(SendOp.HomeBlock, WireNumbers.NONE)]
    public void SentNumbers(SendOp op, int number) {
        Assert.That(WireNumbers.ToGms2(op), Is.EqualTo(number));
    }

    // Every number the global client sends comes in as one packet of this server, and none twice.
    [Test]
    public void ReceivedNumbers() {
        var seen = new System.Collections.Generic.HashSet<RecvOp>();
        for (ushort number = 0; number < 0xC0; number++) {
            RecvOp op = WireNumbers.FromGms2(number);
            Assert.That(seen.Add(op), Is.True, $"0x{number:X}");
            Assert.That((ushort) op > 0xFF, Is.EqualTo(number == 0x38), $"0x{number:X}");
        }
        Assert.That(WireNumbers.FromGms2(0xAC), Is.EqualTo(RecvOp.MapleSurvival));
        Assert.That(WireNumbers.FromGms2(0x39), Is.EqualTo(RecvOp.Ugc));
        Assert.That(WireNumbers.FromGms2(0xAF), Is.EqualTo(RecvOp.Lapenshard));
    }

    // Guild, Party and HideAndSeek answers and guild requests are numbered on without the modes only the Korean client has.
    [TestCase(SendOp.Guild, 48, 48)]
    [TestCase(SendOp.Guild, 50, 49)]
    [TestCase(SendOp.Guild, 53, 51)]
    [TestCase(SendOp.Guild, 97, 95)]
    [TestCase(SendOp.Guild, 99, 96)]
    [TestCase(SendOp.Guild, 120, 117)]
    [TestCase(SendOp.Party, 53, 53)]
    [TestCase(SendOp.Party, 55, 54)]
    [TestCase(SendOp.HideAndSeek, 0, 0)]
    [TestCase(SendOp.HideAndSeek, 2, 1)]
    [TestCase(SendOp.HideAndSeek, 8, 7)]
    [TestCase(SendOp.Club, 99, 99)]
    public void SentModes(SendOp op, byte mode, byte sent) {
        byte[] packet = [(byte) op, (byte) ((ushort) op >> 8), mode, 99];
        byte[] kept = [.. packet];

        Assert.That(WireNumbers.ForGms2(packet)![2..], Is.EqualTo(new byte[] { sent, 99 }));
        Assert.That(packet, Is.EqualTo(kept), "the bytes may wait for a resumed connection");
    }

    [TestCase(48, 48)]
    [TestCase(49, 50)]
    [TestCase(51, 53)]
    [TestCase(95, 97)]
    [TestCase(96, 99)]
    [TestCase(117, 120)]
    [TestCase(255, 255)]
    public void ReceivedGuildModes(byte sent, byte mode) {
        ushort number = 0;
        while (WireNumbers.FromGms2(number) != RecvOp.Guild) number++;
        byte[] packet = [(byte) number, 0, sent, 99];

        WireNumbers.ReadGms2(packet, packet.Length);
        Assert.That(packet, Is.EqualTo(new byte[] { (byte) RecvOp.Guild, 0, mode, 99 }));
        byte[] empty = [(byte) number, 0, sent];
        WireNumbers.ReadGms2(empty, 2);
        Assert.That(empty[2], Is.EqualTo(sent), "a packet without a mode ends before it");
    }

    // Every mode: one the global client lacks is not sent, and the others keep their order without a gap or a number twice.
    // A guild request comes back to the mode its answer has.
    [TestCase(SendOp.Guild, new[] { 49, 52, 98 })]
    [TestCase(SendOp.Party, new[] { 54 })]
    [TestCase(SendOp.HideAndSeek, new[] { 1 })]
    [TestCase(SendOp.Club, new int[0])]
    public void EveryMode(SendOp op, int[] lacking) {
        ushort request = 0;
        while (WireNumbers.FromGms2(request) != RecvOp.Guild) request++;
        int next = 0;
        Assert.Multiple(() => {
            for (int mode = 0; mode <= byte.MaxValue; mode++) {
                byte[] packet = [(byte) op, (byte) ((ushort) op >> 8), (byte) mode, 99];
                bool has = WireNumbers.HasGms2(packet, out string name);
                Assert.That(has, Is.EqualTo(!lacking.Contains(mode)), $"{op} {mode}");
                if (!has) {
                    Assert.That(name, Is.EqualTo($"{op} mode {mode}"));
                    continue;
                }
                Assert.That(WireNumbers.ForGms2(packet)![2], Is.EqualTo(next), $"{op} {mode}");
                if (op is SendOp.Guild) {
                    byte[] sent = [(byte) request, (byte) (request >> 8), (byte) next, 99];
                    WireNumbers.ReadGms2(sent, sent.Length);
                    Assert.That(sent[2], Is.EqualTo(mode), $"request {next}");
                }
                next++;
            }
        });
    }

    // A number the global client never sends is no packet of this server, and the log can tell which it was. Without this
    // 0xC1 would ask for the deletion of an account.
    [TestCase(0x38)]
    [TestCase(0xC0)]
    [TestCase(0xC1)]
    [TestCase(0xC4)]
    [TestCase(0x1234)]
    [TestCase(0x3E00)] // must not come out as the own packet 0x7E00
    [TestCase(0x7DFF)]
    public void AForeignNumber_IsNoPacket(int number) {
        RecvOp op = WireNumbers.FromGms2((ushort) number);
        Assert.That(Enum.IsDefined(op), Is.False, op.ToString());
        Assert.That((ushort) op, Is.EqualTo(0x8000 | number));
    }

    [Test]
    public void WhatTheClientLacks_HasAName() {
        Assert.That(WireNumbers.HasGms2([0x2E, 0x00], out _), Is.True);
        Assert.That(WireNumbers.HasGms2([0x00, 0x7E, 1], out _), Is.True);
        Assert.That(WireNumbers.HasGms2([0x86, 0x00, 7], out string name), Is.False);
        Assert.That(name, Is.EqualTo("DpsStat"));
        Assert.That(WireNumbers.HasGms2(WireNumbers.Lacks(SendOp.ItemMerge, 4).ToArray(), out name), Is.False);
        Assert.That(name, Is.EqualTo("ItemMerge mode 4"));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) WireNumbers.HasGms2([0x86, 0x00, 7], out _);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero, "one goes out with every hit: its name is made once");
        Assert.That(WireNumbers.HasGms2([0x86], out _), Is.False);
        Assert.That(WireNumbers.HasGms2([0xFF, 0xFF], out _), Is.False);
    }

    [TestCase(ShopError.s_err_lack_shopitem, 2)]
    [TestCase(ShopError.s_err_invalid_item, 4)]
    [TestCase(ShopError.s_err_no_notice, 7)]
    [TestCase(ShopError.s_err_lack_meso, 10)]
    [TestCase(ShopError.s_err_lack_guild_require_date, 0x13)]
    [TestCase(ShopError.s_guild_err_buy_no_master, 0x19)]
    [TestCase(ShopError.s_shop_no_star_point_event, 0x1D)]
    [TestCase(ShopError.s_shop_err_change_reset_price, 0x1E)]
    [TestCase(ShopError.s_err_cannot_sell_petitem_summon, 0x20)]
    public void ShopErrors(ShopError error, int code) => Assert.That(ClientCodes.Gms2(error), Is.EqualTo(code));

    [TestCase(BeautyError.lack_currency, 2)]
    [TestCase(BeautyError.s_beauty_msg_error_color, 11)]
    [TestCase(BeautyError.s_beauty_msg_error_style_save_cant_not_beauty_day, 24)]
    [TestCase(BeautyError.s_beauty_msg_error_code, 255)]
    public void BeautyErrors(BeautyError error, int code) => Assert.That(ClientCodes.Gms2(error), Is.EqualTo(code));

    [TestCase(MeretMarketError.LackMerat, 0x88)]
    [TestCase(MeretMarketError.AlreadySale, 0x8D)]
    [TestCase(MeretMarketError.DisableUgcItem, 0x99)]
    [TestCase(MeretMarketError.BanWord, 0xA9)]
    [TestCase(MeretMarketError.CollectFailed, 0xB8)]
    [TestCase(0x91, 0x90)] // a gift of one's own product
    [TestCase(0xA1, 0x68)] // sold out, exchangeable: a text only the Korean client has
    public void MeretMarketErrors(int error, int code) => Assert.That(ClientCodes.Gms2MeretMarket(error), Is.EqualTo(code));

    [Test]
    public void AnotherConnectionsCopyKeepsItsNumber() {
        byte[] packet = [0x2E, 0x00, 7];
        Assert.That(WireNumbers.ForGms2(packet), Is.EqualTo(new byte[] { 0x2F, 0x00, 7 }));
        Assert.That(packet[0], Is.EqualTo(0x2E));
        Assert.That(WireNumbers.ForGms2([0x86, 0x00, 7]), Is.Null);
    }
}

using System;
using System.Linq;
using System.Security.Cryptography;
using Google.Protobuf;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Tests.Core;

// The signatures of a return after a planned restart (ReturnProof) and the extension's packets: each part is bound to
// its plan, its key and its connection, and changing one byte of any of them ends it.
public class ReturnProofTests {
    private static readonly byte[] Plan = Enumerable.Range(1, ReturnProof.PLAN_SIZE).Select(i => (byte) i).ToArray();
    private static readonly byte[] ClientNonce = Enumerable.Repeat((byte) 0xC1, ReturnProof.NONCE_SIZE).ToArray();
    private static readonly byte[] ServerNonce = Enumerable.Repeat((byte) 0x5E, ReturnProof.NONCE_SIZE).ToArray();

    private static byte[] Flip(byte[] bytes, int at) {
        byte[] changed = bytes.ToArray();
        changed[at] ^= 1;
        return changed;
    }

    [Test]
    public void ANote_IsItsPlanItsAccountAndItsClientsKey() {
        using ECDsa noteKey = ReturnProof.NewKey(), client = ReturnProof.NewKey();
        byte[] key = ReturnProof.PublicKey(client);

        byte[] note = ReturnProof.Note(noteKey, Plan, 0x0102030405060708, key, "hash");

        Assert.That(note, Has.Length.EqualTo(153));
        Assert.That(ReturnProof.TryRead(note, out byte[] plan, out long account, out byte[] read), Is.True);
        Assert.Multiple(() => {
            Assert.That(ReturnProof.IsNote(ReturnProof.PublicKey(noteKey), note, "hash"), Is.True);
            Assert.That(plan, Is.EqualTo(Plan));
            Assert.That(account, Is.EqualTo(0x0102030405060708));
            Assert.That(read, Is.EqualTo(key));
            Assert.That(Convert.ToHexString(note.AsSpan(0, 25)), Is.EqualTo("01" + "0102030405060708090A0B0C0D0E0F10" + "0807060504030201"));
        });
    }

    [Test]
    public void AChangedNote_IsNone([Values(0, 1, 17, 25, 88, 89, 152)] int at) {
        using ECDsa noteKey = ReturnProof.NewKey(), client = ReturnProof.NewKey();
        byte[] note = ReturnProof.Note(noteKey, Plan, 7, ReturnProof.PublicKey(client), "hash");

        Assert.That(ReturnProof.IsNote(ReturnProof.PublicKey(noteKey), Flip(note, at), "hash"), Is.False);
    }

    [Test]
    public void ANoteOfAnotherKeyPasswordOrSize_IsNone() {
        using ECDsa noteKey = ReturnProof.NewKey(), other = ReturnProof.NewKey(), client = ReturnProof.NewKey();
        byte[] note = ReturnProof.Note(noteKey, Plan, 7, ReturnProof.PublicKey(client), "hash");

        Assert.Multiple(() => {
            Assert.That(ReturnProof.IsNote(ReturnProof.PublicKey(other), note, "hash"), Is.False);
            Assert.That(ReturnProof.IsNote(ReturnProof.PublicKey(noteKey), note, "another"), Is.False);
            Assert.That(ReturnProof.IsNote(ReturnProof.PublicKey(noteKey), note, null), Is.False);
            foreach (byte[] wrong in new[] { note[..152], [.. note, 0], [] }) {
                Assert.That(ReturnProof.IsNote(ReturnProof.PublicKey(noteKey), wrong, "hash"), Is.False);
                Assert.That(ReturnProof.TryRead(wrong, out _, out _, out _), Is.False);
            }
            Assert.That(ReturnProof.TryRead([2, .. note[1..]], out _, out _, out _), Is.False, "a later version");
        });
    }

    // An account without a password is not one with an empty one.
    [Test]
    public void ANoteOfAnAccountWithoutAPassword_IsGoodWhileItHasNone() {
        using ECDsa noteKey = ReturnProof.NewKey(), client = ReturnProof.NewKey();
        byte[] note = ReturnProof.Note(noteKey, Plan, 7, ReturnProof.PublicKey(client), null);

        Assert.That(ReturnProof.IsNote(ReturnProof.PublicKey(noteKey), note, null), Is.True);
        Assert.That(ReturnProof.IsNote(ReturnProof.PublicKey(noteKey), note, ""), Is.False);
    }

    [Test]
    public void TheServersProof_IsGoodForItsTwoNumbersOnly() {
        using ECDsa server = ReturnProof.NewKey(), other = ReturnProof.NewKey();
        byte[] key = ReturnProof.PublicKey(server);

        byte[] proof = ReturnProof.SignServer(server, Plan, ClientNonce, ServerNonce);

        Assert.Multiple(() => {
            Assert.That(ReturnProof.IsServer(key, Plan, ClientNonce, ServerNonce, proof), Is.True);
            Assert.That(ReturnProof.IsServer(ReturnProof.PublicKey(other), Plan, ClientNonce, ServerNonce, proof), Is.False, "another server");
            Assert.That(ReturnProof.IsServer(key, Plan, Flip(ClientNonce, 0), ServerNonce, proof), Is.False, "an old proof for a new number");
            Assert.That(ReturnProof.IsServer(key, Plan, ClientNonce, Flip(ServerNonce, 31), proof), Is.False);
            Assert.That(ReturnProof.IsServer(key, Flip(Plan, 0), ClientNonce, ServerNonce, proof), Is.False);
            Assert.That(ReturnProof.IsServer(key, Plan, ClientNonce, ServerNonce, Flip(proof, 40)), Is.False);
            Assert.That(ReturnProof.IsServer(key, Plan, ClientNonce, ServerNonce, []), Is.False);
            Assert.That(ReturnProof.IsServer(new byte[64], Plan, ClientNonce, ServerNonce, proof), Is.False, "no key");
        });
    }

    [Test]
    public void TheClientsProof_IsGoodForThisLoginOnThisConnectionOnly() {
        using ECDsa server = ReturnProof.NewKey(), client = ReturnProof.NewKey(), other = ReturnProof.NewKey();
        byte[] serverKey = ReturnProof.PublicKey(server), key = ReturnProof.PublicKey(client);

        byte[] proof = ReturnProof.SignClient(client, 1, Plan, ClientNonce, ServerNonce, serverKey);

        Assert.Multiple(() => {
            Assert.That(ReturnProof.IsClient(key, 1, Plan, ClientNonce, ServerNonce, serverKey, proof), Is.True);
            Assert.That(ReturnProof.IsClient(key, 2, Plan, ClientNonce, ServerNonce, serverKey, proof), Is.False, "the list's proof for the characters");
            Assert.That(ReturnProof.IsClient(key, 1, Plan, ClientNonce, Flip(ServerNonce, 5), serverKey, proof), Is.False, "another connection");
            Assert.That(ReturnProof.IsClient(key, 1, Plan, Flip(ClientNonce, 5), ServerNonce, serverKey, proof), Is.False);
            Assert.That(ReturnProof.IsClient(key, 1, Plan, ClientNonce, ServerNonce, ReturnProof.PublicKey(other), proof), Is.False, "passed on by another server");
            Assert.That(ReturnProof.IsClient(ReturnProof.PublicKey(other), 1, Plan, ClientNonce, ServerNonce, serverKey, proof), Is.False, "another client");
            // The two sides' signatures are of different texts even where the bytes behind the label match.
            Assert.That(ReturnProof.IsServer(key, Plan, ClientNonce, ServerNonce, proof), Is.False);
        });
    }

    // The World starts again with the private number alone.
    [Test]
    public void AKeyReadBackFromItsRow_IsTheSameKey() {
        using ECDsa made = ReturnProof.NewKey();
        using ECDsa back = ReturnProof.FromPrivate(ReturnProof.PrivateKey(made));

        Assert.That(ReturnProof.PrivateKey(made), Has.Length.EqualTo(32));
        Assert.That(ReturnProof.PublicKey(back), Is.EqualTo(ReturnProof.PublicKey(made)));
        Assert.That(ReturnProof.IsServer(ReturnProof.PublicKey(made), Plan, ClientNonce, ServerNonce,
            ReturnProof.SignServer(back, Plan, ClientNonce, ServerNonce)), Is.True);
    }

    [Test]
    public void APointThatIsNotOnTheCurve_IsNoKey() {
        using ECDsa key = ReturnProof.NewKey();
        Assert.Multiple(() => {
            Assert.That(ReturnProof.FromPublic(new byte[64]), Is.Null);
            Assert.That(ReturnProof.FromPublic(Flip(ReturnProof.PublicKey(key), 63)), Is.Null);
            Assert.That(ReturnProof.FromPublic(new byte[63]), Is.Null);
            Assert.That(ReturnProof.FromPublic([]), Is.Null);
        });
    }

    // The packet log and the local test capture show the length alone of the two packets with a note, whole and cut off.
    [Test]
    public void TheLogs_DoNotShowANote() {
        byte[] key = Enumerable.Repeat((byte) 0x11, 64).ToArray(), note = Enumerable.Repeat((byte) 0x22, 153).ToArray();
        byte[] sent = ExtensionPacket.RestartNote(Plan, key, note).ToArray();
        byte[] received = [0x00, 0x7E, 0x0E, 0x02, .. note, .. key];
        byte[] cut = received[..40];
        byte[] ask = [0x00, 0x7E, 0x0E, 0x01, 0xAB], ended = ExtensionPacket.RestartEnded().ToArray();
        Assert.Multiple(() => {
            Assert.That(Session.SendText(sent, sent.Length), Is.EqualTo($"{sent.Length} bytes (a return note: not shown)"));
            Assert.That(Session.RecvText(received), Is.EqualTo($"{received.Length} bytes (a return note: not shown)"));
            Assert.That(Session.TstText(0x7E00, received), Is.EqualTo($"0x7E00\t{received.Length}\t(a return note: not shown)"));
            Assert.That(Session.RecvText(cut), Is.EqualTo("40 bytes (a return note: not shown)"));
            Assert.That(Session.RecvText(ask), Is.EqualTo("00 7E 0E 01 AB"));
            Assert.That(Session.SendText(ended, ended.Length), Is.EqualTo("00 7E 0E 01"));
        });
    }

    [Test]
    public void ThePackets_ByTheByte() {
        var plan = new RestartState { PlanId = ByteString.CopyFrom(Plan), DownSeconds = 600, SpreadSeconds = 5, Reason = "Ab" };
        const string id = "0102030405060708090A0B0C0D0E0F10";
        byte[] key = Enumerable.Repeat((byte) 0x11, 64).ToArray(), note = Enumerable.Repeat((byte) 0x22, 153).ToArray();

        static string Hex(ByteWriter writer) => Convert.ToHexString(writer.ToArray());
        string head = Convert.ToHexString(BitConverter.GetBytes((ushort) SendOp.Extension)) + "0E";
        Assert.Multiple(() => {
            Assert.That(Hex(ExtensionPacket.RestartPlan(plan, 300_000)), Is.EqualTo(head + "00" + id + "E0930400" + "58020000" + "05000000" + "0200" + "41006200"));
            Assert.That(Hex(ExtensionPacket.RestartPlan(plan, long.MaxValue)), Does.Contain("FFFFFF7F"));
            Assert.That(Hex(ExtensionPacket.RestartEnded()), Is.EqualTo(head + "01"));
            Assert.That(Hex(ExtensionPacket.RestartDown(plan)), Is.EqualTo(head + "02" + id + "58020000" + "05000000"));
            Assert.That(Hex(ExtensionPacket.RestartNote(Plan, key, note)), Is.EqualTo(head + "03" + id + Convert.ToHexString(key) + Convert.ToHexString(note)));
            Assert.That(Hex(ExtensionPacket.ReturnProven(ServerNonce, key)), Is.EqualTo(head + "04" + Convert.ToHexString(ServerNonce) + Convert.ToHexString(key)));
            Assert.That(Hex(ExtensionPacket.ReturnNotNow(false)), Is.EqualTo(head + "0500"));
            Assert.That(Hex(ExtensionPacket.ReturnNotNow(true)), Is.EqualTo(head + "0501"));
        });
    }
}

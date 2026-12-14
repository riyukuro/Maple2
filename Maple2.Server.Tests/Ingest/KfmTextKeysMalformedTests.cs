using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Maple2.File.Ingest.Helpers;

namespace Maple2.Server.Tests.Ingest;

// KfmTextKeys on malformed kfm and kf bytes: a file that ends early, lists more than it holds or has a key time that is
// not a finite number gives null, never an exception or a large allocation. Needs no data pack.
public class KfmTextKeysMalformedTests {
    private static void Str(BinaryWriter w, string s) {
        w.Write(s.Length);
        w.Write(Encoding.Latin1.GetBytes(s));
    }

    // A kfm with one sequence and one transition that has a chain of one.
    private static byte[] Kfm(uint count = 1, uint chain = 1) {
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write(Encoding.Latin1.GetBytes(";Gamebryo KFM File Version 30.2.0.3b\n"));
        w.Write((byte) 1);
        Str(w, "npc.nif");
        Str(w, "root");
        w.Write(new byte[16]);
        w.Write(count);
        w.Write(1); // id
        Str(w, "idle.kf");
        Str(w, "Idle_A");
        w.Write(1); // transitions
        w.Write(2); // destination
        w.Write(0); // type: blend
        w.Write(0.2f);
        w.Write(0); // text key pairs
        w.Write(chain);
        w.Write(3);
        w.Write(0.5f);
        return m.ToArray();
    }

    // A kf with a NiSequenceData whose NiTextKeyExtraData has the keys "start" at 0 and "end" at endTime.
    private static byte[] Kf(uint version = 0x1E000203, uint blockCount = 2, uint stringCount = 3, float endTime = 1.5f) {
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write(Encoding.Latin1.GetBytes("Gamebryo File Format, Version 30.2.0.3\n"));
        w.Write(version);
        w.Write((byte) 1);
        w.Write(0); // user version
        w.Write(blockCount);
        w.Write(0); // metadata
        w.Write((ushort) 2);
        Str(w, "NiSequenceData");
        Str(w, "NiTextKeyExtraData");
        w.Write((ushort) 0);
        w.Write((ushort) 1);
        w.Write(12); // NiSequenceData: name, no evaluators, text keys
        w.Write(24); // NiTextKeyExtraData: name, 2 keys
        w.Write(stringCount);
        w.Write(5); // max string length
        Str(w, "Idle_A");
        Str(w, "start");
        Str(w, "end");
        w.Write(0); // groups
        w.Write(0); // name: Idle_A
        w.Write(0); // evaluators
        w.Write(1); // text keys: block 1
        w.Write(-1); // no name
        w.Write(2);
        w.Write(0f);
        w.Write(1);
        w.Write(endTime);
        w.Write(2);
        return m.ToArray();
    }

    private static byte[] Cut(byte[] data, int length) => data.AsSpan(0, length).ToArray();

    [Test]
    public void WellFormedFiles_AreRead() {
        KfmTextKeys.Model? kfm = KfmTextKeys.ReadKfm(Kfm());
        Assert.That(kfm, Is.Not.Null);
        Assert.That(kfm!.Nif, Is.EqualTo("npc.nif"));
        Assert.That(kfm.Sequences, Is.EqualTo(new[] { new KfmTextKeys.Sequence(1, "idle.kf", "Idle_A") }));

        List<KfmTextKeys.KfSequence>? kf = KfmTextKeys.ReadKf(Kf());
        Assert.That(kf, Is.Not.Null);
        Assert.That(kf!, Has.Count.EqualTo(1));
        Assert.That(kf[0].Name, Is.EqualTo("Idle_A"));
        Assert.That(kf[0].Keys, Is.EqualTo(new[] { ("start", 0f), ("end", 1.5f) }));
    }

    [Test]
    public void TruncatedFiles_AreNull() {
        byte[] kfm = Kfm();
        byte[] kf = Kf();
        Assert.Multiple(() => {
            for (int length = 0; length < kfm.Length; length++) {
                Assert.That(KfmTextKeys.ReadKfm(Cut(kfm, length)), Is.Null, $"kfm cut to {length} bytes");
            }
            for (int length = 0; length < kf.Length; length++) {
                Assert.That(KfmTextKeys.ReadKf(Cut(kf, length)), Is.Null, $"kf cut to {length} bytes");
            }
        });
    }

    [Test]
    public void CountsBeyondTheFile_AreNull() {
        Assert.Multiple(() => {
            Assert.That(KfmTextKeys.ReadKfm(Kfm(count: 0xFFFFFFFF)), Is.Null, "sequence count");
            Assert.That(KfmTextKeys.ReadKfm(Kfm(chain: 0xFFFFFFFF)), Is.Null, "transition chain");
            Assert.That(KfmTextKeys.ReadKfm(Kfm(chain: 0x20000000)), Is.Null, "transition chain past int range");
            Assert.That(KfmTextKeys.ReadKf(Kf(blockCount: 0xFFFFFFFF)), Is.Null, "block count");
            Assert.That(KfmTextKeys.ReadKf(Kf(blockCount: 0x40000000)), Is.Null, "block count past int range in bytes");
            Assert.That(KfmTextKeys.ReadKf(Kf(stringCount: 0xFFFFFFFF)), Is.Null, "string count");
        });
    }

    [Test]
    public void NonFiniteKeyTime_IsNull() {
        Assert.Multiple(() => {
            Assert.That(KfmTextKeys.ReadKf(Kf(endTime: float.NaN)), Is.Null);
            Assert.That(KfmTextKeys.ReadKf(Kf(endTime: float.PositiveInfinity)), Is.Null);
        });
    }

    [Test]
    public void VersionBeforeHeaderMetadata_IsNull() {
        // Header metadata is written from 30.0.0.0 on (nif.xml); an older file lays its header out differently.
        Assert.That(KfmTextKeys.ReadKf(Kf(version: 0x14020007)), Is.Null);
    }
}

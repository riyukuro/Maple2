using System;
using System.Collections.Generic;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// About 250 KR npcs name an AI file that does not ship and 21 have no animations: each spawn asked the database again,
// on the thread of the field. A row the data lacks is asked for once, until the tables are read anew.
public class MetadataMissingRowsTests {
    private const int NpcId = 11000001;
    private const string Ai = "AI_Missing.xml", Model = "missing_model";

    private MetadataContext context = null!;

    [SetUp]
    public void SetUp() {
        context = MetadataRows.Database(_ => { });
    }

    [TearDown]
    public void TearDown() {
        MetadataRows.OnRead(null);
        context.Dispose();
    }

    // The row comes into the database after the first look: only a second read would find it.
    private void AddRow(object row) {
        context.Add(row);
        context.SaveChanges();
        context.ChangeTracker.Clear();
    }

    [Test]
    public void AMissingAiFile_IsAskedForOnce() {
        var ais = new AiMetadataStorage(context);
        Assert.That(ais.TryGet(Ai, out _), Is.False);
        AddRow(new AiMetadata(Ai, [], [], [], []));

        Assert.That(ais.TryGet(Ai, out _), Is.False);
        ais.InvalidateCache();
        Assert.That(ais.TryGet(Ai, out AiMetadata? ai), Is.True);
        Assert.That(ai!.Name, Is.EqualTo(Ai));
    }

    [Test]
    public void AMissingNpc_IsAskedForOnce() {
        var npcs = new NpcMetadataStorage(context);
        Assert.That(npcs.TryGet(NpcId, out _), Is.False);
        AddRow(AiStateTests.Npc(NpcId));

        Assert.That(npcs.TryGet(NpcId, out _), Is.False);
        npcs.InvalidateCache();
        Assert.That(npcs.TryGet(NpcId, out _), Is.True);
    }

    [Test]
    public void AMissingAnimation_IsAskedForOnce_AndIsNotTheNpcsMiss() {
        var npcs = new NpcMetadataStorage(context);
        Assert.That(npcs.GetAnimation(Model), Is.Null);
        AddRow(new AnimationMetadata(Model, new Dictionary<string, AnimationSequenceMetadata>()));
        AddRow(AiStateTests.Npc(NpcId));

        Assert.That(npcs.GetAnimation(Model), Is.Null);
        Assert.That(npcs.TryGet(NpcId, out _), Is.True);
        npcs.InvalidateCache();
        Assert.That(npcs.GetAnimation(Model), Is.Not.Null);
    }

    // The tables are read anew: an animation held from before is not kept beside new npcs.
    [Test]
    public void InvalidateCache_ReadsAnAnimationAgain() {
        AddRow(new AnimationMetadata(Model, new Dictionary<string, AnimationSequenceMetadata>()));
        var npcs = new NpcMetadataStorage(context);
        AnimationMetadata? before = npcs.GetAnimation(Model);
        Assert.That(npcs.GetAnimation(Model), Is.SameAs(before));

        npcs.InvalidateCache();
        Assert.That(npcs.GetAnimation(Model), Is.Not.Null.And.Not.SameAs(before));
    }

    [Test]
    public void AFailedRead_IsNoMissingRow() {
        AddRow(new AiMetadata(Ai, [], [], [], []));
        var ais = new AiMetadataStorage(context);
        MetadataRows.OnRead((_, _) => throw new InvalidOperationException("The read failed."));
        Assert.That(() => ais.TryGet(Ai, out _), Throws.InvalidOperationException);

        MetadataRows.OnRead(null);
        Assert.That(ais.TryGet(Ai, out _), Is.True);
    }
}

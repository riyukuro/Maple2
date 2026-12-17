using System;
using System.Collections.Generic;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// A used interact object hides its hide time after the use (at least one trigger tick), also one with no react count;
// its reset time, counted from the use, brings it back. GitHub issue #203: Tria Battlefield's three objects
// 10001074-10001076 (hide 10, reset 60000000, no react count) stayed in state 0 after their use, and tria_seige waits
// on their state 2 before the Devilin Warrior comes.
public class InteractHideTests {
    private static FieldInteract Add(int id, int reactCount, int reset, int hide) {
        var row = new InteractObjectMetadata(id, InteractType.Mesh, Collection: 0, ReactCount: reactCount, TargetPortalId: 0, GuildPosterId: 0,
            WeaponItemId: 0, new InteractObjectMetadataItem(0, 0, 0, 0, 0), new InteractObjectMetadataTime(reset, 500, hide),
            new InteractObjectMetadataDrop(0, [], [], 0, 0), new InteractObjectMetadataEffect([], [], 0, 0), []);
        var test = new TestGameSession();
        test.Start();
        test.SetTable(new InteractObjectTable(new Dictionary<int, InteractObjectMetadata> { [id] = row }));
        var mesh = new Ms2InteractMesh(id, Vector3.Zero, Vector3.Zero);
        return test.Session.Field!.AddInteract(mesh, new InteractMeshObject($"obj-{id}", mesh), row)!;
    }

    [Test]
    public void HideWait_IsAtLeastOneTriggerTick() {
        Assert.Multiple(() => {
            Assert.That(InteractHideRules.HideWait(0), Is.EqualTo(0));
            Assert.That(InteractHideRules.HideWait(1), Is.EqualTo(Constant.NextStateTriggerDefaultTick));
            Assert.That(InteractHideRules.HideWait(10), Is.EqualTo(Constant.NextStateTriggerDefaultTick));
            Assert.That(InteractHideRules.HideWait(1000), Is.EqualTo(1000));
        });
    }

    [Test]
    public void UsedWithoutReactCount_HidesThenComesBack() {
        FieldInteract interact = Add(10001074, reactCount: 0, reset: 60000000, hide: 10);
        long before = Environment.TickCount64;
        Assert.That(interact.React(), Is.True);
        Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        // A trigger tick after the use still sees state 0.
        interact.Update(before + Constant.NextStateTriggerDefaultTick - 1);
        Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        interact.Update(before + 1000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Hidden));
        interact.Update(before + 30000000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Hidden));
        interact.Update(before + 60001000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        Assert.That(interact.React(), Is.True);
    }

    [Test]
    public void NoHideTime_StaysNormalUntilItsReset() {
        FieldInteract interact = Add(10001058, reactCount: 0, reset: 3000, hide: 0);
        long before = Environment.TickCount64;
        Assert.That(interact.React(), Is.True);
        interact.Update(before + 1000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        interact.Update(before + 4000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
    }

    [Test]
    public void UsedUpWithoutHideTime_StaysNormal() {
        FieldInteract interact = Add(10000300, reactCount: 1, reset: 3000, hide: 0);
        long before = Environment.TickCount64;
        Assert.That(interact.React(), Is.True);
        interact.Update(before + 1000);
        interact.Update(before + 10000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
    }

    [Test]
    public void NoResetTime_StaysHidden() {
        FieldInteract interact = Add(10000400, reactCount: 0, reset: 0, hide: 1000);
        long before = Environment.TickCount64;
        Assert.That(interact.React(), Is.True);
        interact.Update(before + 2000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Hidden));
        interact.Update(before + 100000000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Hidden));
    }

    [Test]
    public void ATriggerStateBeforeTheHide_CancelsIt() {
        FieldInteract interact = Add(10001075, reactCount: 0, reset: 60000000, hide: 1000);
        long before = Environment.TickCount64;
        Assert.That(interact.React(), Is.True);
        interact.SetState(InteractState.Reactable);
        interact.Update(before + 2000);
        Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
    }
}

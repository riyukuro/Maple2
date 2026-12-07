using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.DebugGraphics;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// A room whose time runs out (isExpireTimeOut) closes its fields from the field's own update: the room field from its
// RoomTimer, the lobby from DungeonFieldManager.UpdateRoomTimer. Dispose joins the field's thread, so run there it
// waited for itself and the field never closed. The update here runs on a thread set as the field's own.
public class FieldExpiryDisposeTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 90000320;
    private const int Lobby = 90000321;
    private const int Stage1 = 90000322;
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
    }

    private (DungeonFieldManager Lobby, DungeonFieldManager Stage1) Enter() {
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, Lobby) with {
            DurationTick = 900_000,
            FieldIds = [Stage1],
            TimerType = DungeonTimerType.clock,
            IsExpireTimeOut = true,
        };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.Start();
        test.EnterDungeon(room);
        var lobby = (DungeonFieldManager) test.Session.Field!;
        // No one to send back: the test is the close itself.
        lobby.Players.Clear();
        typeof(DungeonFieldManager).GetField("resultLogger", Any)!.SetValue(lobby, Serilog.Log.Logger);
        return (lobby, test.AddRoomField(Stage1));
    }

    private Exception? threadError;

    // Runs the update on a thread that is the field's own, as UpdateLoop does.
    private Thread RunOnFieldThread(FieldManager field, Action update) {
        var thread = new Thread(() => {
            try {
                update();
            } catch (Exception ex) {
                threadError = ex;
            }
        }) { IsBackground = true };
        typeof(FieldManager).GetField("thread", Any)!.SetValue(field, thread);
        typeof(FieldManager).GetField("cancel", Any)!.SetValue(field, new CancellationTokenSource());
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(field, RuntimeHelpers.GetUninitializedObject(typeof(Navigation)));
        typeof(FieldManager).GetField("<DebugGraphicsContext>k__BackingField", Any)!.SetValue(field, new HeadlessGraphicsContext());
        thread.Start();
        return thread;
    }

    [Test]
    public void ARoomTimerRunOut_ClosesItsField() {
        (_, DungeonFieldManager stage1) = Enter();
        stage1.StartRoomTimer();
        stage1.RoomTimer!.Update(1_000);

        Thread thread = RunOnFieldThread(stage1, () => stage1.RoomTimer.Update(901_001));

        Assert.That(() => stage1.Disposed, Is.True.After(3000, 20));
        Assert.That(thread.Join(1000), Is.True, "the field's thread ended");
        Assert.That(threadError, Is.Null);
    }

    [Test]
    public void ALobbyWhoseRoomTimeRanOut_Closes() {
        (DungeonFieldManager lobby, DungeonFieldManager stage1) = Enter();
        stage1.StartRoomTimer();
        stage1.RoomTimer!.Update(1_000);
        MethodInfo updateRoomTimer = typeof(DungeonFieldManager).GetMethod("UpdateRoomTimer", Any)!;

        Thread thread = RunOnFieldThread(lobby, () => updateRoomTimer.Invoke(lobby, [901_001L]));

        Assert.That(() => lobby.Disposed, Is.True.After(3000, 20));
        Assert.That(thread.Join(1000), Is.True, "the field's thread ended");
        Assert.That(threadError, Is.Null);
    }

    // A close from another thread still waits for the field's thread, and a second close does nothing.
    [Test]
    public void AClose_FromAnotherThread_JoinsOnce() {
        (_, DungeonFieldManager stage1) = Enter();
        using var release = new ManualResetEventSlim();
        Thread thread = RunOnFieldThread(stage1, () => release.Wait());

        var closing = new Thread(stage1.Dispose) { IsBackground = true };
        closing.Start();
        Assert.That(closing.Join(200), Is.False, "the close waits for the field's thread");
        stage1.Dispose();
        Assert.That(stage1.Disposed, Is.False, "a second close returns at once");

        release.Set();
        Assert.That(closing.Join(3000), Is.True);
        Assert.That((stage1.Disposed, thread.IsAlive), Is.EqualTo((true, false)));
    }
}

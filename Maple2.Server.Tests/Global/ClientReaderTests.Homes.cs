using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Ms2.Net;
using Ms2.Net.Packets;

namespace Maple2.Server.Tests.Global;

// The packets of homes, events and life skills.
public partial class ClientReaderTests {
    private static InteractCube HomeCube(sbyte x, InteractCubeControlType type, InteractCubeState state = InteractCubeState.Available) =>
        new(new Vector3B(x, (sbyte) 0, (sbyte) 0), new FunctionCubeMetadata(50400000 + x, 0, ConfigurableCubeType.None, state, type, [], 0, null));

    private static FunctionCubeReply ReadCube(ByteWriter packet) {
        ByteReader reader = Wire(packet, Inbound.FunctionCube);
        FunctionCubeReply read = FunctionCubeReply.Read(reader, Client);
        AtEnd(reader);
        return read;
    }

    [Test]
    public void FunctionCubeReplies() {
        InteractCube cube = HomeCube(1, InteractCubeControlType.Farming);

        FunctionCubeReply update = ReadCube(FunctionCubePacket.UpdateFunctionCube(cube));
        FunctionCubeReply use = ReadCube(FunctionCubePacket.UseFurniture(77, cube));
        FunctionCubeReply success = ReadCube(FunctionCubePacket.SuccessLifeSkill(77, cube, 2));
        FunctionCubeReply fail = ReadCube(FunctionCubePacket.FailLifeSkill(77, cube));
        FunctionCubeReply fed = ReadCube(FunctionCubePacket.Feed(77, cube, 1700000000, [501], [601, 602]));
        FunctionCubeReply act = ReadCube(FunctionCubePacket.Feed(77, cube, 1700000000, [501], [], notice: false));
        FunctionCubeReply error = ReadCube(FunctionCubePacket.NurturingError(77, cube, 4));

        Assert.Multiple(() => {
            Assert.That((update.Kind, update.States.Single().Id, update.States.Single().State), Is.EqualTo((FunctionCubeKind.State, cube.Id, (int) cube.State)));
            Assert.That((use.Kind, use.Owner, use.CubeId), Is.EqualTo((FunctionCubeKind.Use, 77L, cube.Id)));
            Assert.That((success.Kind, success.Owner, success.CubeId, success.Count), Is.EqualTo((FunctionCubeKind.LifeSkillSuccess, 77L, cube.Id, 2)));
            Assert.That((fail.Kind, fail.Owner, fail.CubeId), Is.EqualTo((FunctionCubeKind.LifeSkillFail, 77L, cube.Id)));
            Assert.That((fed.Kind, fed.CubeId, fed.Records.MarkTime), Is.EqualTo((FunctionCubeKind.NurtureDone, cube.Id, 1700000000L)));
            Assert.That(fed.Records.Eaten, Is.EqualTo(new[] { 501L }));
            Assert.That(fed.Records.Played, Is.EqualTo(new[] { 601L, 602L }));
            Assert.That(act.Kind, Is.EqualTo(FunctionCubeKind.NurtureUpdate));
            Assert.That((error.Kind, error.CubeId, error.Error), Is.EqualTo((FunctionCubeKind.NurtureError, cube.Id, 4)));
        });
    }

    private static FunctionCubeHandler CubeHandler(TestGameSession test) => new() {
        FunctionCubeMetadataStorage = test.Session.FunctionCubeMetadata,
        ServerTableMetadataStorage = test.ServerTableMetadata,
    };

    // The client's use takes a dialog cube, its close gives it back.
    [Test]
    public void FunctionCubeUseAndClose() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        typeof(GameSession).GetField("<SeatRelease>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, new SeatReleaseEcho());
        InteractCube cube = HomeCube(5, InteractCubeControlType.FunctionUI, InteractCubeState.InUse);
        test.AddFunctionCube(cube).Position = session.Player.Position;

        CubeHandler(test).Handle(session, Request(new FunctionCubeUseRequest(cube.Id), RecvOp.FunctionCube));
        Assert.That(cube.InteractingCharacterId, Is.EqualTo(session.CharacterId));

        CubeHandler(test).Handle(session, Request(new FunctionCubeStoreCloseRequest(cube.Id), RecvOp.FunctionCube));
        Assert.That(cube.InteractingCharacterId, Is.Zero);
        Assert.That(test.Errors, Is.Empty);
    }

    // The Korean start and end of a harvest are not in the global client: such a mode changes nothing.
    [TestCase(0)]
    [TestCase(5)]
    [TestCase(9)]
    public void FunctionCubeModeTheClientLacks_ChangesNothing(byte mode) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        InteractCube cube = HomeCube(5, InteractCubeControlType.FunctionUI, InteractCubeState.InUse);
        test.AddFunctionCube(cube).Position = session.Player.Position;
        test.TakeSent();

        CubeHandler(test).Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(mode);
            writer.WriteInt(1);
            writer.WriteUnicodeString(cube.Id);
            writer.WriteByte(1);
        }));

        Assert.That(cube.InteractingCharacterId, Is.Zero);
        Assert.That(session.CubeStarted, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The client names a harvested cube only at the end, so the server tests the reach there: a cube in reach gives its
    // harvest without a begin, one across the map gives nothing.
    [TestCase(0f, true)]
    [TestCase(1000f, false)]
    public void HarvestNeedsNoBeginButItsReach(float distance, bool gives) {
        const int recipe = 9;
        const int reward = 30000101;
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(reward));
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
            [recipe] = new(recipe, MasteryType.Farming, NoRewardExp: true, RequiredMastery: 0, RequiredMeso: 0, RequiredQuests: [], RequiredLevel: 0,
                RewardExp: 0, RewardMastery: 10, HighRateLimitCount: 5, NormalRateLimitCount: 10, RequiredItems: [], HabitatMapId: [],
                RewardItems: [new ItemComponent(reward, 1, 1, ItemTag.None)]),
        }));
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>>()));
        test.SetTable(new MasteryDifferentialFactorTable(new Dictionary<int, MasteryDifferentialFactorTable.Entry> { [0] = new(0, 10000) }));
        GameSession session = test.Start();
        test.EnterHome();
        test.SetGatheringCounts();
        test.SetServerTable(new ConstantsTable(MasteryObjectInteractionDistance: 150));
        var cube = new InteractCube(new Vector3B(1, 2, 3), new FunctionCubeMetadata(5, recipe, ConfigurableCubeType.None,
            InteractCubeState.Available, InteractCubeControlType.Farming, [], 0, null));
        test.AddFunctionCube(cube).Position = session.Player.Position + new Vector3(distance, 0, 0);
        test.TakeSent();

        CubeHandler(test).Handle(session, Request(new FunctionCubeUseRequest(cube.Id), RecvOp.FunctionCube));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(test.TakeSent().Any(packet => TestGameSession.Op(packet) == SendOp.FieldAddItem), Is.EqualTo(gives));
        Assert.That(session.Config.GatheringCounts.ContainsKey(recipe), Is.EqualTo(gives));
    }
}

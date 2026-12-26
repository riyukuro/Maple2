using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Pvp;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using Ms2.Net;
using Ms2.Net.Packets;
using ReadHomeAction = Ms2.Net.Packets.HomeActionPacket;
using ReadHomeInvite = Ms2.Net.Packets.HomeInvitePacket;
using ServerHomeAction = Maple2.Server.Game.Packets.HomeActionPacket;
using ServerHomeInvite = Maple2.Server.Game.Packets.HomeInvitePacket;

namespace Maple2.Server.Tests.Global;

// What the server sends about homes: the cubes, the plots, the home's own data and the things played there.
public partial class ClientReaderTests {
    // A ResponseCube whose reader starts after the mode.
    private static T ReadHome<T>(ByteWriter packet, byte mode, Func<ByteReader, T> read) => ReadAll(packet, Inbound.ResponseCube, reader => {
        Assert.That(reader.ReadByte(), Is.EqualTo(mode));
        return read(reader);
    });

    private static PlotCube HomePlotCube(long id = 77) => new(TestGameSession.Metadata(GearId), id) {
        Type = PlotCube.CubeType.Construction,
        Position = new Vector3B(1, 2, 3),
        Rotation = 90,
        PlotId = 4,
    };

    private static PlotInfo HomePlot(int apartment = 0) => new(new UgcMapGroup(12, apartment, 1, null!, null!, null!)) {
        Id = 9,
        Number = 12,
        ApartmentNumber = apartment,
        OwnerId = 501,
        Name = "My house",
        MapId = 2000062,
        ExpiryTime = 1900000000,
    };

    [Test]
    public void CubeReplies() {
        PlotCube cube = HomePlotCube();
        ResponseCubePlace placed = ReadAll(CubePacket.PlaceCube(31, HomePlot(5), cube), Inbound.ResponseCube, ResponseCubePlace.Read);
        ResponseCubePlace replaced = ReadAll(CubePacket.ReplaceCube(31, cube), Inbound.ResponseCube, ResponseCubePlace.Read);
        ResponseCubePlace bought = ReadAll(CubePacket.PurchaseCube(31), Inbound.ResponseCube, ResponseCubePlace.Read);
        ResponseCubePlace refused = ReadAll(CubePacket.EditError(CubePacket.Edit.Replace, UgcMapError.s_ugcmap_not_a_buyable, 31), Inbound.ResponseCube, ResponseCubePlace.Read);
        ResponseCubeRemove removed = ReadAll(CubePacket.RemoveCube(31, cube.Position), Inbound.ResponseCube, ResponseCubeRemove.Read);
        ResponseCubeRemove kept = ReadAll(CubePacket.EditError(CubePacket.Edit.Remove, UgcMapError.s_ugcmap_not_a_buyable, 31), Inbound.ResponseCube, ResponseCubeRemove.Read);
        ResponseCubeRotate turned = ReadHome(CubePacket.RotateCube(31, cube), 0xe, ResponseCubeRotate.Read);
        ResponseCubeAwayCubes away = ReadAll(CubePacket.LiftedCubes([(cube.Position, 5000)]), Inbound.ResponseCube, ResponseCubeAwayCubes.Read);
        ResponseCubeHeldItem lift = ReadAll(CubePacket.LiftupError(UgcMapError.s_ugcmap_not_a_buyable, 31), Inbound.ResponseCube, ResponseCubeHeldItem.Read);

        Assert.Multiple(() => {
            Assert.That((placed.Mode, placed.Error, placed.CharacterId, placed.Group, placed.Floor, placed.Cell, placed.Owner, placed.Rotation),
                Is.EqualTo(((byte) 0xa, (byte) 0, 31, 12, 5, CellKey, 77L, 90f)));
            Assert.That((placed.Item.ItemId, placed.Item.InstanceId, placed.Item.Look, placed.NoticeText), Is.EqualTo((GearId, 77L, (UgcLook) null, (string) null)));
            Assert.That((replaced.Mode, replaced.Cell, replaced.Owner, replaced.Item.ItemId, replaced.Rotation), Is.EqualTo(((byte) 0xf, CellKey, 77L, GearId, 90f)));
            Assert.That((bought.Error, bought.CharacterId), Is.EqualTo(((byte) 1, 31)));
            Assert.That((refused.Mode, refused.Error, refused.CharacterId), Is.EqualTo(((byte) 0xf, (byte) UgcMapError.s_ugcmap_not_a_buyable, 31)));
            Assert.That(removed, Is.EqualTo(new ResponseCubeRemove(0, 31, CellKey)));
            Assert.That(kept, Is.EqualTo(new ResponseCubeRemove((byte) UgcMapError.s_ugcmap_not_a_buyable, 31)));
            Assert.That(turned, Is.EqualTo(new ResponseCubeRotate(0, 31, CellKey, 90)));
            Assert.That(away.Cubes, Is.EqualTo(new[] { (CellKey, 5000) }));
            Assert.That((lift.Mode, lift.Error, lift.Id), Is.EqualTo((ResponseCubeHeldItem.ModeHold, (byte) UgcMapError.s_ugcmap_not_a_buyable, 31)));
        });
    }

    [Test]
    public void ACubeWithANotice() {
        PlotCube cube = HomePlotCube();
        cube.Interact = HomeCube(1, InteractCubeControlType.Notice);
        cube.Interact.NoticeSettings = new CubeNoticeSettings { Notice = "Welcome", Distance = 2 };

        ResponseCubePlace placed = ReadAll(CubePacket.PlaceCube(31, cube), Inbound.ResponseCube, ResponseCubePlace.Read);
        var shown = (ReadHomeAction.CubeNotice) ReadAll(ServerHomeAction.SendCubeNoticeSettings(cube), Inbound.HomeAction, ReadHomeAction.Read);
        var edited = (ReadHomeAction.CubeNoticeEdit) ReadAll(ServerHomeAction.SendCubeNoticeSettings(cube, editing: true), Inbound.HomeAction, ReadHomeAction.Read);

        Assert.Multiple(() => {
            Assert.That((placed.NoticeText, placed.NoticeType), Is.EqualTo(("Welcome", (byte) 2)));
            Assert.That((shown.CubeKey, shown.Text, shown.Type), Is.EqualTo((CellKey, "Welcome", (byte) 2)));
            Assert.That((edited.CubeKey, edited.Text, edited.Distance), Is.EqualTo((CellKey, "Welcome", (byte) 2)));
        });
    }

    [Test]
    public void AMapsCubesAndPlots() {
        var plot = new Plot(new UgcMapGroup(12, 5, 1, null!, null!, null!)) { Id = 9, Number = 12, ApartmentNumber = 5, OwnerId = 501, Name = "My house", MapId = 2000062, ExpiryTime = 1900000000 };

        LoadCubes cubes = ReadAll(LoadCubesPacket.Load([HomePlotCube(), HomePlotCube(78)]), Inbound.LoadCubes, LoadCubes.Read);
        LoadCubesPlots states = ReadAll(LoadCubesPacket.PlotState([plot]), Inbound.LoadCubes, LoadCubesPlots.Read);
        LoadCubesPlots owners = ReadAll(LoadCubesPacket.PlotOwners([plot]), Inbound.LoadCubes, LoadCubesPlots.Read);
        LoadCubesPlots sales = ReadAll(LoadCubesPacket.PlotExpiry([plot]), Inbound.LoadCubes, LoadCubesPlots.Read);

        Assert.Multiple(() => {
            Assert.That(cubes.Cubes.Select(cube => (cube.Cell, cube.Owner, cube.Item.ItemId, cube.Group, cube.Rotation)),
                Is.EqualTo(new[] { (CellKey, 77L, GearId, 4, 90f), (CellKey, 78L, GearId, 4, 90f) }));
            Assert.That(states.States, Is.EqualTo(new[] { (12, (byte) 1) }));
            Assert.That(owners.Owners, Is.EqualTo(new[] { new LoadCubesPlots.PlotOwner(12, 5, "My house", 501) }));
            Assert.That(sales.Sales, Is.EqualTo(new[] { new LoadCubesPlots.PlotSale(12, 5, (byte) plot.State, 1900000000) }));
        });
    }

    [Test]
    public void PlotReplies() {
        PlotInfo plot = HomePlot(5);

        ResponseCubeForfeit confirmed = ReadHome(CubePacket.ConfirmForfeitPlot(plot, CubePacket.ForfeitExpired, true), 7, ResponseCubeForfeit.Read);
        ResponseCubeSaleState sale = ReadHome(CubePacket.UpdatePlot(plot), 0x16, ResponseCubeSaleState.Read);
        ResponseCubePlotRelease release = ReadHome(CubePacket.ForfeitPlot(plot), 5, ResponseCubePlotRelease.Read);

        // The buyer's answer: the reader calls the expiry unused.
        ResponseCubePlotOwner bought = ReadHome(CubePacket.BuyPlot(plot), 2, ResponseCubePlotOwner.Read);
        Assert.Multiple(() => {
            Assert.That(bought, Is.EqualTo(new ResponseCubePlotOwner(0, 12, 5, "My house", 1900000000, 501)));
            Assert.That((release.Error, release.Plot, release.Block), Is.EqualTo(((byte) 0, 12, 5)));
            Assert.That((confirmed.Reason, confirmed.Map, confirmed.Plot), Is.EqualTo((CubePacket.ForfeitExpired, 2000062, 12)));
            Assert.That((sale.Plot, sale.Block, sale.State, sale.Value), Is.EqualTo((12, 5, (byte) plot.State, 1900000000L)));
            foreach ((ByteWriter packet, byte mode) in new[] {
                         (CubePacket.ExtendPlot(), (byte) 9), (CubePacket.SetPasscode(), (byte) 0x18),
                         (CubePacket.InteriorCheckInError(UgcMapError.s_ugcmap_ok), (byte) 0x28), (CubePacket.InteriorGradeRewardError(UgcMapError.s_ugcmap_ok), (byte) 0x29),
                     }) {
                Assert.That(ReadHome(packet, mode, reader => reader.ReadByte()), Is.Zero);
            }
            foreach ((ByteWriter packet, byte mode) in new[] {
                         (CubePacket.ConfirmBuyPlot(), (byte) 4), (CubePacket.KickOut(), (byte) 0x1a),
                         (CubePacket.BulkBuild(true), (byte) 0x20), (CubePacket.BulkBuild(false), (byte) 0x21),
                     }) {
                Assert.That(ReadHome(packet, mode, _ => true));
            }
        });
    }

    [Test]
    public void HomeReplies() {
        var home = new Home {
            AccountId = 501,
            Indoor = new PlotInfo(new UgcMapGroup(1, 0, 1, null!, null!, null!)) { Name = "My house", MapId = 62000000 },
            Outdoor = HomePlot(5),
            DecorationLevel = 3,
            DecorationExp = 450,
            DecorationRewardTimestamp = 1700000000,
            InteriorRewardsClaimed = [2, 3],
        };
        var layout = new HomeLayout(2, "Garden", 10, 4, DateTimeOffset.FromUnixTimeSeconds(1700000001), []);

        ResponseCubeHousingGrade grade = ReadHome(CubePacket.DesignRankReward(home), 0x27, reader => ResponseCubeHousingGrade.Read(reader, 501));
        ResponseCubeOwnerTrophies locks = ReadHome(CubePacket.BuildOwnerLocks(3, [(22, 1), (23, 2)]), 0x37, ResponseCubeOwnerTrophies.Read);

        Assert.Multiple(() => {
            Assert.That(ReadHome(CubePacket.SetHomeName(home), 0x15, ResponseCubeHomeName.Read), Is.EqualTo(new ResponseCubeHomeName(0, 501, 12, 5, "My house", 0)));
            Assert.That(ReadHome(CubePacket.SetHomeMessage("Come in"), 0x1d, ResponseCubeHomeMessage.Read), Is.EqualTo(new ResponseCubeHomeMessage(0, "Come in", 0)));
            Assert.That(ReadHome(CubePacket.ConfirmVote(0, 501, 1700000000), 0x19, ResponseCubeHomeVote.Read), Is.EqualTo(new ResponseCubeHomeVote(0, 501, 1700000000)));
            Assert.That(ReadHome(CubePacket.ConfirmVote(3), 0x19, ResponseCubeHomeVote.Read), Is.EqualTo(new ResponseCubeHomeVote(3, 0, 0)));
            Assert.That(ReadHome(CubePacket.ArchitectScore(6, 60), 0x1c, ResponseCubeHomeScore.Read), Is.EqualTo(new ResponseCubeHomeScore(6, 60)));
            Assert.That(ReadHome(CubePacket.ReturnMap(2000062), 0x22, ResponseCubeReturnMap.Read), Is.EqualTo(new ResponseCubeReturnMap(2000062)));
            Assert.That((grade.Mine, grade.DayChangeTime, grade.Grade, grade.Exp), Is.EqualTo((true, 1700000000L, (ushort) 3, 450L)));
            Assert.That(grade.RewardedGrades, Is.EqualTo(new[] { 2, 3 }));
            Assert.That(locks.OwnerGrade, Is.EqualTo(3));
            Assert.That(locks.Trophies, Is.EqualTo(new[] { (22, 1), (23, 2) }));

            // the size
            Assert.That(ReadSize(CubePacket.IncreaseArea(11), 0x25), Is.EqualTo(((byte?) 11, (byte?) null)));
            Assert.That(ReadSize(CubePacket.DecreaseArea(9), 0x26), Is.EqualTo(((byte?) 9, (byte?) null)));
            Assert.That(ReadSize(CubePacket.IncreaseHeight(5), 0x2c), Is.EqualTo(((byte?) null, (byte?) 5)));
            Assert.That(ReadSize(CubePacket.DecreaseHeight(3), 0x2d), Is.EqualTo(((byte?) null, (byte?) 3)));
            Assert.That(ReadSize(CubePacket.UpdateHomeAreaAndHeight(12, 6), 0x3e), Is.EqualTo(((byte?) 12, (byte?) 6)));

            // the look and the rows of the options
            Assert.That(ReadOption(CubePacket.SetBackground(HomeBackground.MoonlitForest), 0x33), Is.EqualTo(2));
            Assert.That(ReadOption(CubePacket.SetLighting(HomeLighting.Cool), 0x34), Is.EqualTo(3));
            Assert.That(ReadOption(CubePacket.SetCamera(HomeCamera.TopView), 0x36), Is.EqualTo(2));
            Assert.That(ReadHome(CubePacket.EnablePermission(HomePermission.Music, true), 0x2a, ResponseCubeRowSwitch.Read), Is.EqualTo(new ResponseCubeRowSwitch(3, true)));
            Assert.That(ReadHome(CubePacket.SetPermission(HomePermission.Music, (HomePermissionSetting) 2), 0x2b, ResponseCubeRowLevel.Read), Is.EqualTo(new ResponseCubeRowLevel(3, 2)));

            // the budget and the helpers
            Assert.That(ReadHome(CubePacket.GrantBuildPermissions(501, 502, 9000, 80), 0x35, ResponseCubeHouseOwner.Read), Is.EqualTo(new ResponseCubeHouseOwner(501, 502, 9000, 80)));
            Assert.That(ReadHome(CubePacket.UpdateBuildBudget(0, 9000, 80), 0x38, ResponseCubeHomeBudget.Read), Is.EqualTo(new ResponseCubeHomeBudget(0, 9000, 80)));
            Assert.That(ReadHome(CubePacket.AddBuildPermission(0, 502), 0x39, reader => ResponseCubeHomeHelper.Read(reader, 0x39)), Is.EqualTo(new ResponseCubeHomeHelper(0x39, 0, 502)));
            Assert.That(ReadHome(CubePacket.RemoveBuildPermission(0, 502), 0x3a, reader => ResponseCubeHomeHelper.Read(reader, 0x3a)), Is.EqualTo(new ResponseCubeHomeHelper(0x3a, 0, 502)));
            Assert.That(ReadHome(CubePacket.LoadBuildPermission([502, 503]), 0x3b, ResponseCubeHomeHelpers.Read).CharacterIds, Is.EqualTo(new[] { 502L, 503L }));

            // layouts and blueprints
            Assert.That(ReadSlot(CubePacket.SaveLayout(501, layout), 0x2e), Is.EqualTo(new ResponseCubeSaveSlot(0x2e, 0, 501, 2, "Garden", 1700000001)));
            Assert.That(ReadSlot(CubePacket.SaveBlueprint(501, layout), 0x40), Is.EqualTo(new ResponseCubeSaveSlot(0x40, 0, 501, 2, "Garden", 1700000001)));
            Assert.That(ReadSlot(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_not_a_buyable), 0x2e).Error, Is.EqualTo((byte) UgcMapError.s_ugcmap_not_a_buyable));
            Assert.That(ReadSlot(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_not_a_buyable, true), 0x40).Error, Is.EqualTo((byte) UgcMapError.s_ugcmap_not_a_buyable));
            Assert.That(ReadHome(CubePacket.PreviewBlueprintAgain(66), 0x45, reader => reader.ReadLong()), Is.EqualTo(66));
            Assert.That(ReadHome(CubePacket.ConstructExpOverTime(), 0x3d, ResponseCubeConstructExp.Read).Sub, Is.EqualTo(1));
            Assert.That(ReadHome(CubePacket.FunctionCubeError((FunctionCubeError) 3), 0x47, ResponseCubeSummonError.Read).Type, Is.EqualTo(3));
        });

        static (byte?, byte?) ReadSize(ByteWriter packet, byte mode) {
            ResponseCubeResize read = ReadHome(packet, mode, reader => ResponseCubeResize.Read(reader, mode));
            Assert.That(read.Error, Is.Zero);
            return (read.Area, read.Height);
        }

        static byte ReadOption(ByteWriter packet, byte mode) {
            ResponseCubeHomeOption read = ReadHome(packet, mode, reader => ResponseCubeHomeOption.Read(reader, mode));
            Assert.That(read.Error, Is.Zero);
            return read.Value;
        }

        static ResponseCubeSaveSlot ReadSlot(ByteWriter packet, byte mode) => ReadHome(packet, mode, reader => ResponseCubeSaveSlot.Read(reader, mode));
    }

    [Test]
    public void TheBillsOfALayoutAndOfABlueprint() {
        var costs = new Dictionary<FurnishingCurrencyType, long> { [FurnishingCurrencyType.Meso] = 120000, [FurnishingCurrencyType.Meret] = 90 };
        KeyValuePair<int, long>[] expected = [new(1, 120000), new(3, 90)];

        ResponseCubeBill layout = ReadHome(CubePacket.BuyCubes(costs, 14), 0x24, reader => ResponseCubeBill.Read(reader, 0x24));
        ResponseCubeBill blueprint = ReadHome(CubePacket.CalculateEstimate(costs, 14, preview: true), 0x43, reader => ResponseCubeBill.Read(reader, 0x43));

        Assert.Multiple(() => {
            Assert.That((layout.Arg, blueprint.Arg, blueprint.Preview), Is.EqualTo((14, 14, true)));
            Assert.That(layout.Amounts, Is.EqualTo(expected));
            Assert.That(blueprint.Amounts, Is.EqualTo(expected));
        });
    }

    [Test]
    public void ANewBlueprint() {
        var blueprint = new ItemBlueprint {
            BlueprintUid = 66, Length = 10, Width = 11, Height = 4, CreationTime = DateTimeOffset.FromUnixTimeSeconds(1700000001),
            AccountId = 501, CharacterId = 77, CharacterName = "Mei",
        };

        ResponseCubeBlueprintUpload made = ReadHome(CubePacket.CreateBlueprint(55, blueprint), 0x3f, ResponseCubeBlueprintUpload.Read);
        ResponseCubeBlueprintUpload failed = ReadHome(CubePacket.CreateBlueprintFailed(), 0x3f, ResponseCubeBlueprintUpload.Read);

        UgcBlueprint read = made.Blueprint;
        Assert.Multiple(() => {
            Assert.That((made.Ok, made.ItemUid, failed.Ok), Is.EqualTo((true, 55L, false)));
            Assert.That((read.Uid, read.Length, read.Width, read.Height, read.CreationTime), Is.EqualTo((66L, 10, 11, 4, 1700000001L)));
            Assert.That((read.Type, read.AccountId, read.CharacterId, read.CharacterName), Is.EqualTo(((int) blueprint.Type, 501L, 77L, "Mei")));
        });
    }

    [Test]
    public void HomeInvitesVotesAndServices() {
        HomeServiceUsed Service(Type handler, string name, Inbound op) => ReadAll(
            (ByteWriter) handler.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [1700000000L])!, op, HomeServiceUsed.Read);

        Assert.Multiple(() => {
            Assert.That(ReadAll(ServerHomeInvite.Invite(501, "Mei"), Inbound.HomeInvite, ReadHomeInvite.Read), Is.EqualTo(new ReadHomeInvite.Request(501, "Mei")));
            Assert.That(ReadAll(ServerHomeInvite.Result(ServerHomeInvite.InviteResult.Declined, "Mei"), Inbound.HomeInvite, ReadHomeInvite.Read), Is.EqualTo(new ReadHomeInvite.Result(2, "Mei")));
            Assert.That(ReadAll(HomeCommandPacket.LoadHome(501, 1700000000), Inbound.HomeCommand, HomeCommandVoteTime.Read), Is.EqualTo(new HomeCommandVoteTime(0, 501, 1700000000)));
            Assert.That(Service(typeof(HomeBankHandler), "HomeBank", Inbound.HomeBank).Time, Is.EqualTo(1700000000));
            Assert.That(Service(typeof(HomeDoctorHandler), "HomeDoctor", Inbound.HomeDoctor).Time, Is.EqualTo(1700000000));
        });
    }

    private static ReadHomeAction ReadAction(ByteWriter packet) => ReadAll(packet, Inbound.HomeAction, ReadHomeAction.Read);

    [Test]
    public void ASurvey() {
        var survey = new HomeSurvey(8, "Which cake?", true);
        survey.AddOption("Apple");
        survey.AddOption("Berry");
        SurveyMessage Read(ByteWriter packet) => ((ReadHomeAction.Survey) ReadAction(packet)).Message;

        var listing = (SurveyListing) Read(ServerHomeAction.SurveyProgress(survey));
        SurveyMessage question = Read(ServerHomeAction.SurveyQuestion(survey));
        SurveyMessage option = Read(ServerHomeAction.SurveyAddOption(survey));
        survey.Start(77, []);
        survey.Options["Apple"].Add("Mei");
        var started = (SurveyStarted) Read(ServerHomeAction.SurveyStart(survey));
        var result = (SurveyResult) Read(ServerHomeAction.SurveyEnd(survey));

        Assert.Multiple(() => {
            Assert.That(Read(ServerHomeAction.SurveyMessage()), Is.EqualTo(new SurveyNone()));
            Assert.That((listing.Name, listing.Named), Is.EqualTo(("Which cake?", true)));
            Assert.That(listing.Answers, Is.EqualTo(new[] { "Apple", "Berry" }));
            Assert.That(question, Is.EqualTo(new SurveyStopped("Which cake?", true)));
            Assert.That(option, Is.EqualTo(new SurveyChanged("Which cake?", true, "Berry", true)));
            Assert.That((started.Owner, started.Id, started.Named, started.Text), Is.EqualTo((77L, 8L, true, "Which cake?")));
            Assert.That(started.Answers, Is.EqualTo(new[] { "Apple", "Berry" }));
            Assert.That(Read(ServerHomeAction.SurveyAnswer("Mei")), Is.EqualTo(new SurveyAnswered("Mei")));
            Assert.That((result.Id, result.Named, result.Name), Is.EqualTo((8L, true, "Which cake?")));
            Assert.That(result.Rows.Select(row => (row.Answer, row.Votes)), Is.EqualTo(new[] { ("Apple", 1), ("Berry", 0), ((string) null, 0) }));
            Assert.That(result.Rows[0].Voters, Is.EqualTo(new[] { "Mei" }));
        });
    }

    [Test]
    public void TheVotersOfASecretSurveyAreNotSent() {
        var survey = new HomeSurvey(8, "Which cake?", false);
        survey.AddOption("Apple");
        survey.Start(77, []);
        survey.Options["Apple"].Add("Mei");

        var result = (SurveyResult) ((ReadHomeAction.Survey) ReadAction(ServerHomeAction.SurveyEnd(survey))).Message;

        Assert.That((result.Named, result.Rows[0].Votes, result.Rows[0].Voters.Count), Is.EqualTo((false, 1, 0)));
    }

    [Test]
    public void ThingsPlayedInAHome() {
        var ball = new FieldGuideObject(null!, 41, new BallGuideObject(30)) { CharacterId = 77, Position = new Vector3(1, 2, 3) };
        UgcBallMessage Ball(ByteWriter packet) => ((ReadHomeAction.Ball) ReadAction(packet)).Message;
        PlotCube cube = HomePlotCube();
        cube.Interact = HomeCube(1, InteractCubeControlType.Portal);
        cube.Interact.PortalSettings = new CubePortalSettings { PortalName = "Gate", Method = (PortalActionType) 1, Destination = (CubePortalDestination) 2, DestinationTarget = "Attic" };

        var portal = (ReadHomeAction.PortalSettings) ReadAction(ServerHomeAction.SendCubePortalSettings(cube, ["Attic", "Cellar"]));
        var roll = (ReadHomeAction.ChatLine) ReadAction(ServerHomeAction.Roll(new Character { Id = 77, Name = "Mei", Mastery = new Mastery() }, 42));
        var alarm = (ReadHomeAction.Notice) ReadAction(ServerHomeAction.HostAlarm("Party at eight"));
        var pvp = (ReadHomeAction.UgcPvp) ReadAction(ServerHomeAction.PvpControl(new HomePvpSettings(1, 2, 3, 4, 5, 6)));

        Assert.Multiple(() => {
            Assert.That(Ball(ServerHomeAction.AddBall(ball)), Is.EqualTo(new UgcBallMessage.Add(41, 77, 1, 2, 3, 30)));
            Assert.That(Ball(ServerHomeAction.UpdateBall(ball, new Vector3(4, 5, 6), new Vector3(7, 8, 9))), Is.EqualTo(new UgcBallMessage.Update(41, 77, 1, 2, 3, 4, 5, 6, 7, 8, 9)));
            Assert.That(Ball(ServerHomeAction.HitBall(ball, new Vector3(4, 5, 6), new Vector3(7, 8, 9))), Is.EqualTo(new UgcBallMessage.Hit(41, 77, 4, 5, 6, 7, 8, 9)));
            Assert.That(Ball(ServerHomeAction.RemoveBall(ball)), Is.EqualTo(new UgcBallMessage.Remove(41)));
            Assert.That((portal.CubeKey, portal.Name, portal.Trigger, portal.TargetType, portal.Target), Is.EqualTo((CellKey, "Gate", (byte) 1, (byte) 2, "Attic")));
            Assert.That(portal.Names, Is.EqualTo(new[] { "Attic", "Cellar" }));
            Assert.That((roll.CharacterId, roll.Name, roll.Text.Formatted), Is.EqualTo((77L, "Mei", true)));
            Assert.That(roll.Text.Args, Is.EqualTo(new[] { "Mei", "42" }));
            Assert.That(alarm.Text.Text, Is.EqualTo("Party at eight"));
            Assert.That(pvp.Control, Is.EqualTo(new UgcPvpControl(1, 2, 3, 4, 5, 6)));
        });
    }

    [Test]
    public void AHomesQuiz() {
        HomeActionMessage Read(ByteWriter packet) => ((ReadHomeAction.UgcOx) ReadAction(packet)).Event;
        var rules = new UgcOxRules("Mei", 5000, 30, 80);

        Assert.Multiple(() => {
            Assert.That(((UgcOxFees) Read(ServerHomeAction.UgcOxFees([100, 5000]))).Fees, Is.EqualTo(new[] { 100, 5000 }));
            Assert.That(((Ms2.Net.Packets.UgcOxPromote) Read(ServerHomeAction.UgcOxPromote(1, 2000, 3, 4000))).State, Is.EqualTo(new UgcOxPromoteState(1, 2000, 3, 4000)));
            Assert.That(((UgcOxCreateConfirm) Read(ServerHomeAction.UgcOxConfirm("Mei", 5000, 30, 80))).Rules, Is.EqualTo(rules));
            Assert.That(Read(ServerHomeAction.UgcOxCreated(5000, 1, 2000, 3, 4000)), Is.EqualTo(new UgcOxCreated(5000, new UgcOxPromoteState(1, 2000, 3, 4000))));
            Assert.That(Read(ServerHomeAction.UgcOxMove(61000017, 2, 501, "Mei", 5000, 30, 80)), Is.EqualTo(new UgcOxMove(61000017, 2, 501, rules)));
            Assert.That(Read(ServerHomeAction.UgcOxHostDialog(ServerHomeAction.UgcOxHostMode.SelectAnswer, 4)), Is.EqualTo(new UgcOxHostState(3, 4)));
            Assert.That(Read(ServerHomeAction.UgcOxStage(501, ServerHomeAction.UgcOxStageStep.Round, 2, 7000, 8000)), Is.EqualTo(new UgcOxStage(13, 501, 11, 2, 7000, 8000)));
        });
    }

    [Test]
    public void TrophyReplies() {
        var trophy = new Achievement(TestGameSession.Trophy(23000001, ConditionType.item_pickup, [10, 50, 100])) { CurrentGrade = 2, RewardGrade = 1, Counter = 55, Favorite = true };

        AchieveMessage Read(ByteWriter packet) => ReadAll(packet, Inbound.Achieve, AchieveMessage.Read);
        (int Id, int Grade, AchieveProgress Progress) row = ((AchieveMessage.Rows) Read(AchievementPacket.Load([trophy]))).List.Single();
        var update = (AchieveMessage.Update) Read(AchievementPacket.Update(trophy));

        Assert.Multiple(() => {
            Assert.That(Read(AchievementPacket.Initialize()), Is.InstanceOf<AchieveMessage.Reload>());
            Assert.That((row.Id, row.Grade, row.Progress.Count, row.Progress.Bookmark), Is.EqualTo((23000001, 2, 55L, true)));
            Assert.That((update.Id, update.Progress.CurGrade, update.Progress.Count), Is.EqualTo((23000001, row.Progress.CurGrade, 55L)));
        });
    }
}

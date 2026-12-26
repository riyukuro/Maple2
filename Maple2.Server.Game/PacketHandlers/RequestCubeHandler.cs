using System.Numerics;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.PacketHandlers;

public class RequestCubeHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestCube;

    public BanWordStorage? BanWordStorage { private get; init; }

    // The client offers the shrink buttons only with HousingDownsize on (UIHomeResizeDialog::OnShrinkArea and
    // OnShrinkHeight, uihomeresizedialog.cpp:134/159; the dialog and the housing point page grey them out, :274 and
    // uiugchousingpointdialog.cpp:331), so with it off only a forged request shrinks a home.
    public const string DownsizeFeature = "HousingDownsize";
    // The party menu entry that adds a build helper is registered only with UGCMapDelegator on (UIPopUpMenu,
    // uipartydialog.cpp:2440/3425). The chat command AddUGCMapPriv sends the same request without the check
    // (usercommandcli.cpp:1151); with the feature off it adds no helper either.
    public const string DelegatorFeature = "UGCMapDelegator";

    private enum Command : byte {
        BuildState = 0,
        HoldCube = 1,
        BuyPlot = 2,
        OwnPlotSign = 5,
        ForfeitPlot = 6,
        ExtendPlot = 9,
        PlaceCube = 10,
        PlaceAttachedCube = 11,
        RemoveCube = 12,
        RemoveCube13 = 13,
        RotateCube = 14,
        ReplaceCube = 15,
        ReplaceAttachedCube = 16,
        LiftupObject = 17,
        LiftupDrop = 18,
        GodModeIndex = 19,
        SetHomeName = 21,
        SetPasscode = 24,
        VoteHome = 25,
        SetHomeMessage = 29,
        HomeSummon = 30,
        ClearCubes = 31,
        RequestLayout = 35,
        IncreaseArea = 37,
        DecreaseArea = 38,
        InteriorDesignCheckIn = 40,
        InteriorDesignReward = 41,
        EnablePermission = 42,
        SetPermission = 43,
        IncreaseHeight = 44,
        DecreaseHeight = 45,
        SaveLayout = 46,
        DecorPlannerLoadLayout = 47,
        LoadLayout = 48,
        KickOut = 49,
        SetBackground = 51,
        SetLighting = 52,
        SetCamera = 54,
        SetBuildBudget = 56,
        AddBuildPermission = 57,
        RemoveBuildPermission = 58,
        CreateBlueprint = 63,
        SaveBlueprint = 64,
        LoadBlueprint = 65,
        CalculateEstimate = 66,
        PreviewBlueprint = 68,
        ApplyBlueprint = 70,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.HoldCube:
                HandleHoldCube(session, packet);
                return;
            case Command.BuyPlot:
                HandleBuyPlot(session, packet);
                return;
            case Command.ForfeitPlot:
                HandleForfeitPlot(session);
                break;
            case Command.ExtendPlot:
                HandleExtendPlot(session);
                break;
            case Command.PlaceCube:
            case Command.PlaceAttachedCube:
                HandlePlaceCube(session, packet, command == Command.PlaceAttachedCube);
                break;
            case Command.RemoveCube:
                HandleRemoveCube(session, packet);
                break;
            case Command.RotateCube:
                HandleRotateCube(session, packet);
                break;
            case Command.ReplaceCube:
            case Command.ReplaceAttachedCube:
                HandleReplaceCube(session, packet, command == Command.ReplaceAttachedCube);
                break;
            case Command.LiftupObject:
                HandleLiftupObject(session, packet);
                break;
            case Command.LiftupDrop:
                HandleLiftupDrop(session);
                break;
            case Command.SetHomeName:
                HandleSetHomeName(session, packet);
                break;
            case Command.SetPasscode:
                HandleSetPasscode(session, packet);
                break;
            case Command.VoteHome:
                HandleVoteHome(session);
                break;
            case Command.SetHomeMessage:
                HandleSetHomeMessage(session, packet);
                break;
            case Command.ClearCubes:
                HandleClearCubes(session);
                break;
            case Command.RequestLayout:
                HandleRequestLayout(session, packet);
                break;
            case Command.IncreaseArea:
                HandleIncreaseArea(session);
                break;
            case Command.DecreaseArea:
                HandleDecreaseArea(session);
                break;
            case Command.InteriorDesignCheckIn:
                HandleInteriorDesignCheckIn(session);
                break;
            case Command.InteriorDesignReward:
                HandleInteriorDesignReward(session, packet);
                break;
            case Command.EnablePermission:
                HandleEnablePermission(session, packet);
                break;
            case Command.SetPermission:
                HandleSetPermission(session, packet);
                break;
            case Command.IncreaseHeight:
                HandleIncreaseHeight(session);
                break;
            case Command.DecreaseHeight:
                HandleDecreaseHeight(session);
                break;
            case Command.SaveLayout:
                HandleSaveLayout(session, packet);
                break;
            case Command.DecorPlannerLoadLayout:
            case Command.LoadLayout:
                HandleLoadLayout(session, packet);
                break;
            case Command.KickOut:
                HandleKickOut(session);
                break;
            case Command.SetBackground:
                HandleSetBackground(session, packet);
                break;
            case Command.SetLighting:
                HandleSetLighting(session, packet);
                break;
            case Command.SetCamera:
                HandleSetCamera(session, packet);
                break;
            case Command.CreateBlueprint:
                HandleCreateBlueprint(session);
                break;
            case Command.SaveBlueprint:
                HandleSaveBlueprint(session, packet);
                break;
            case Command.LoadBlueprint:
                HandleLoadBlueprint(session, packet);
                break;
            case Command.CalculateEstimate:
                HandleCalculateEstimate(session, packet);
                break;
            case Command.PreviewBlueprint:
                HandlePreviewBlueprint(session, packet);
                break;
            // Sub-types the KMS 2525 client sends that have no logic here yet: read and log only.
            case Command.BuildState: { // sent with 0 before HoldCube in build mode, with 1 from the cube palette
                // The client changes its cube mode only on the answer (ResponseCube 0), so the field gets it back.
                int mode = packet.ReadInt();
                if (mode is 0 or 1) {
                    session.Field?.Broadcast(CubePacket.BuildMode(session.Player.ObjectId, mode));
                }
                break;
            }
            case Command.RemoveCube13: // cube position
                Logger.Debug("RequestCube {Command} from {CharacterId}: {Value}", command, session.CharacterId, packet.ReadInt());
                break;
            // CGodModeInfo::SendRequestCube (godmodeinfo.cpp:121): a debug index stepped with two keys, sent only
            // while a client debug switch is on. Nothing in the client turns that switch on; it is only cleared
            // (mypc.cpp:4531). GM accounts only, then logged.
            case Command.GodModeIndex:
                if (!GmCheck.Allow(session, OpCode, (int) command)) {
                    return;
                }

                Logger.Debug("RequestCube {Command} from {CharacterId}: {Value}", command, session.CharacterId, packet.ReadInt());
                break;
            // CUgcSignCinematicComponent::vfunc_2 (cinematiccomponent.cpp:1034): the action key in the talk scene of
            // a plot's sign. The account that owns the plot sends 5 (plot number, 0); any other account sends the
            // purchase, 2, from the same place. The only answer the client reads under sub-type 5
            // (scenestategame.cpp:9945) takes the owner off the plot, which is what a sale (6) already sends.
            // Whether 5 is a second way to sell is not settled, and a guess could remove a home: read and logged.
            case Command.OwnPlotSign:
                Logger.Debug("RequestCube {Command} from {CharacterId}: plot {Plot}, {Value}", command, session.CharacterId, packet.ReadInt(), packet.ReadInt());
                break;
            // UIHomeSummonDialog::Summon (unit_141299650_uihomesummondialog.cpp:137): the dialog of a function cube
            // of sub-kind 7 (CFunctionCubeObject::OpenSubKindDialog) sends the cube's id string and a typed name of
            // two or more letters. The dialog is for a cube with UseUiFunction "Summon" (commonfiles/objectdata.cpp:170),
            // and no function cube in the data has it.
            case Command.HomeSummon:
                HandleHomeSummon(session, packet.ReadUnicodeString(), packet.ReadUnicodeString());
                break;
            // UIHomeInfoDialog::FUN_1412c7ff0 (uihomeinfodialog.cpp:776) and the user command SetUgcMapBalance
            // (usercommandcli.cpp:1145): meso, merat. The budget of the sender's own home, which pays for the
            // cubes its build helpers place; the answer is ResponseCube 0x38.
            case Command.SetBuildBudget: {
                long meso = packet.ReadLong();
                long merat = packet.ReadLong();
                session.Housing.SetBuildBudget(meso, merat);
                break;
            }
            // UIPopUpMenu::SendRequestCube (uipartydialog.cpp:3428, a menu entry that needs client feature 0x100)
            // and the user command AddUgcMapPriv (usercommandcli.cpp:1151): character name. Adds a build helper
            // to the sender's own home; the answer is ResponseCube 0x39.
            case Command.AddBuildPermission:
                if (session.ServerTableMetadata.FeatureTable.IsOn(DelegatorFeature)) {
                    session.Housing.AddBuilder(packet.ReadUnicodeString());
                }
                break;
            // UIHomeInfoDialog::SendRequestCubeMode58 (uihomeinfodialog.cpp:674, the remove button of the helper
            // list) and the user command RemoveUgcMapPriv (usercommandcli.cpp:1157): character name. The answer
            // is ResponseCube 0x3a.
            case Command.RemoveBuildPermission:
                session.Housing.RemoveBuilder(packet.ReadUnicodeString());
                break;
            case Command.ApplyBlueprint:
                HandleApplyBlueprint(session, packet);
                break;
        }
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    private void HandleHoldCube(GameSession session, IByteReader packet) {
        var cubeItem = packet.ReadClass<PlotCube>();

        if (session.GuideObject == null || session.GuideObject.Value.Type != GuideObjectType.Construction) {
            return;
        }

        if (session.Item.Furnishing.Held(cubeItem) is not { } held) {
            return;
        }
        session.HeldCube = held;
        session.Field?.Broadcast(CubePacket.HoldCube(session.Player.ObjectId, held));
    }

    private void HandleBuyPlot(GameSession session, IByteReader packet) {
        int plotNumber = packet.ReadInt();
        int concept = packet.ReadInt(); // the model house of the first purchase, -1 = empty (HousingManager.ConceptTemplate)

        if (session.Housing.BuyPlot(plotNumber)) {
            session.Send(CubePacket.ConfirmBuyPlot());
            session.Housing.InitHomeForConcept(concept);
        }
    }

    private void HandleForfeitPlot(GameSession session) {
        PlotInfo? plot = session.Housing.ForfeitPlot();
        if (plot != null) {
            session.Send(CubePacket.ConfirmForfeitPlot(plot, CubePacket.ForfeitByOwner));
        }
    }

    private void HandleExtendPlot(GameSession session) {
        session.Housing.ExtendPlot();
    }

    private void HandlePlaceCube(GameSession session, IByteReader packet, bool attached = false) {
        var position = packet.Read<Vector3B>();
        var cubeItem = packet.ReadClass<HeldCube>();
        float rotation = packet.ReadFloat();
        if (attached) {
            packet.ReadByte(); // the side the cube is attached to; the rotation above is the angle of that side
        }

        if (session.Field?.DesignLabCubes is { } lab) {
            LabPlace(session, lab, CubePacket.Edit.Place, cubeItem, position, rotation);
            return;
        }
        session.Field?.PlaceCube(session, cubeItem, position, rotation);
    }

    #region design lab
    // A design lab room builds on its cube layer (FieldManager.DesignLabCubes), not on a plot: its owner's build tool
    // places, replaces, turns and removes cubes there for free. Nothing comes from or goes to the inventory, and no
    // decoration score, exp or trophy counts.
    private static bool LabBuilder(GameSession session, CubePacket.Edit edit) {
        if (session.Field?.DesignLabOwner == session.CharacterId) {
            return true;
        }
        session.Send(CubePacket.EditError(edit, UgcMapError.s_ugcmap_dont_have_ownership, session.Player.ObjectId));
        return false;
    }

    private static void LabPlace(GameSession session, DesignLabCubes lab, CubePacket.Edit edit, HeldCube cubeItem, in Vector3B position, float rotation) {
        if (!LabBuilder(session, edit)) return;
        // Only the cube the build tool holds, as on a plot (PlaceCube).
        if (session.HeldCube is not PlotCube held || held.ItemId != cubeItem.ItemId) {
            session.Send(CubePacket.EditError(edit, UgcMapError.s_ugcmap_null_cube_item_info, session.Player.ObjectId));
            return;
        }
        DesignLabCubes.Result result = lab.Place(cubeItem.ItemId, position.X, position.Y, position.Z, rotation, session.Player.ObjectId, out _,
            replace: edit == CubePacket.Edit.Replace);
        LabRefused(session, edit, result);
    }

    // The answer to a refused lab edit, in the client's own build error texts.
    private static void LabRefused(GameSession session, CubePacket.Edit edit, DesignLabCubes.Result result) {
        UgcMapError? error = result switch {
            DesignLabCubes.Result.Taken => UgcMapError.s_ugcmap_create_on_non_empty_area,
            DesignLabCubes.Result.Empty => edit switch {
                CubePacket.Edit.Rotate => UgcMapError.s_ugcmap_no_cube_to_rotate,
                CubePacket.Edit.Replace => UgcMapError.s_ugcmap_no_cube_to_replace,
                _ => UgcMapError.s_ugcmap_no_cube_to_remove,
            },
            DesignLabCubes.Result.OutOfBounds => UgcMapError.s_ugcmap_area_limit,
            DesignLabCubes.Result.StartFloor => edit switch {
                CubePacket.Edit.Remove => UgcMapError.s_ugcmap_cant_remove_default_cube,
                CubePacket.Edit.Rotate => UgcMapError.s_ugcmap_cant_rotate_default_cube,
                _ => UgcMapError.s_ugcmap_cant_create_on_place,
            },
            DesignLabCubes.Result.Cap => UgcMapError.s_ugcmap_building_count,
            DesignLabCubes.Result.NotCube => UgcMapError.s_ugcmap_null_cube_item_info,
            DesignLabCubes.Result.Closed or DesignLabCubes.Result.BadRotation => UgcMapError.s_ugcmap_cant_be_created,
            _ => null,
        };
        if (error is { } code) {
            session.Send(CubePacket.EditError(edit, code, session.Player.ObjectId));
        }
    }
    #endregion

    private void HandleRemoveCube(GameSession session, IByteReader packet) {
        if (session.Field == null) return;
        var position = packet.Read<Vector3B>();

        if (session.Field.DesignLabCubes is { } lab) {
            if (LabBuilder(session, CubePacket.Edit.Remove)) {
                LabRefused(session, CubePacket.Edit.Remove, lab.RemoveAt(position.X, position.Y, position.Z, session.Player.ObjectId));
            }
            return;
        }

        // No plot to build on here: the client's own answer for a cube not the player's (FUN_1410c6980 mode 4 failing,
        // cubecraft_2.cpp:1146), 40 s_ugcmap_cant_remove_default_cube.
        Plot? plot = session.Housing.GetBuildFieldPlot(out GameSession owner);
        if (plot == null) {
            session.Send(CubePacket.EditError(CubePacket.Edit.Remove, UgcMapError.s_ugcmap_cant_remove_default_cube, session.Player.ObjectId));
            return;
        }

        if (!owner.Housing.TryRemoveCube(plot, position, out PlotCube? cube, owner == session ? null : session)) {
            return;
        }

        session.Field.Broadcast(CubePacket.RemoveCube(session.Player.ObjectId, position));
        if (plot.MapId is not Constant.DefaultHomeMapId) {
            session.World.TellPlotChange(new FieldPlotRequest {
                IgnoreChannel = GameServer.GetChannel(),
                MapId = session.Field.MapId,
                PlotNumber = plot.Number,
                UpdateBlock = new FieldPlotRequest.Types.UpdateBlock {
                    X = position.X,
                    Y = position.Y,
                    Z = position.Z,
                    Remove = new FieldPlotRequest.Types.UpdateBlock.Types.Remove(),
                },
            });
        }
        if (plot.IsPlanner) {
            return;
        }

        session.ConditionUpdate(ConditionType.uninstall_item, codeLong: cube.ItemId);
    }

    private void HandleRotateCube(GameSession session, IByteReader packet) {
        if (session.Field == null) return;
        var position = packet.Read<Vector3B>();
        bool clockwise = packet.ReadBool();

        if (session.Field.DesignLabCubes is { } lab) {
            if (LabBuilder(session, CubePacket.Edit.Rotate)) {
                LabRefused(session, CubePacket.Edit.Rotate, lab.Rotate(position.X, position.Y, position.Z, clockwise, session.Player.ObjectId, out _));
            }
            return;
        }

        // No plot to build on here: the client's own answer for a cube not the player's (FUN_1410c6980 mode 3 failing,
        // cubecraft_2.cpp:1091), 27 s_ugcmap_cant_rotate_default_cube.
        Plot? plot = session.Housing.GetBuildFieldPlot(out GameSession owner);
        if (plot == null) {
            session.Send(CubePacket.EditError(CubePacket.Edit.Rotate, UgcMapError.s_ugcmap_cant_rotate_default_cube, session.Player.ObjectId));
            return;
        }
        // A build helper turns the owner's cube through the owner's manager, as a place or a remove.
        if (!owner.Housing.TryRotateCube(plot, position, clockwise, out PlotCube? cube)) {
            session.Send(CubePacket.EditError(CubePacket.Edit.Rotate, UgcMapError.s_ugcmap_no_cube_to_rotate, session.Player.ObjectId));
            return;
        }

        session.Field.Broadcast(CubePacket.RotateCube(session.Player.ObjectId, cube));
        if (plot.MapId is not Constant.DefaultHomeMapId) {
            session.World.TellPlotChange(new FieldPlotRequest {
                IgnoreChannel = GameServer.GetChannel(),
                MapId = session.Field.MapId,
                PlotNumber = plot.Number,
                UpdateBlock = new FieldPlotRequest.Types.UpdateBlock {
                    X = position.X,
                    Y = position.Y,
                    Z = position.Z,
                    Rotate = new FieldPlotRequest.Types.UpdateBlock.Types.Rotate {
                        Clockwise = clockwise,
                    },
                },
            });
        }

        if (plot.IsPlanner) {
            return;
        }

        session.ConditionUpdate(ConditionType.rotate_cube, codeLong: cube.ItemId);
    }

    private void HandleReplaceCube(GameSession session, IByteReader packet, bool attached = false) {
        if (session.Field == null) return;

        var position = packet.Read<Vector3B>();
        var cubeItem = packet.ReadClass<HeldCube>();
        float rotation = packet.ReadFloat();
        if (attached) {
            packet.ReadByte(); // the side the cube is attached to; the rotation above is the angle of that side
        }

        if (session.Field.DesignLabCubes is { } lab) {
            LabPlace(session, lab, CubePacket.Edit.Replace, cubeItem, position, rotation);
            return;
        }

        // A carried liftable put on a taken cell: the client asks for a replace whatever stands there and whose it is
        // (ConfirmPlacement, cubecraft_2.cpp:1007). Never done: the cube is a plot's furniture, and its owner would lose it,
        // or another liftable. The client shows a carrier the text of a taken cell for any code (0x6c9,
        // scenestategame.cpp:10134) and keeps the liftable in hand for another cell.
        if (session.HeldCube is LiftableCube) {
            session.Send(CubePacket.EditError(CubePacket.Edit.Replace, UgcMapError.s_ugcmap_create_on_non_empty_area, session.Player.ObjectId));
            return;
        }

        // No plot to build on here (given up or run out while the cube was held).
        Plot? plot = session.Housing.GetBuildFieldPlot(out GameSession owner);
        if (plot == null) {
            session.Send(CubePacket.EditError(CubePacket.Edit.Replace, UgcMapError.s_ugcmap_dont_have_ownership, session.Player.ObjectId));
            return;
        }

        if (!session.ItemMetadata.TryGet(cubeItem.ItemId, out ItemMetadata? metadata)) {
            session.Send(CubePacket.EditError(CubePacket.Edit.Replace, UgcMapError.s_ugcmap_null_cube_item_info, session.Player.ObjectId));
            return;
        }

        // The client replaces a cell with the cube it holds, as for a place (Unk_PCCubeCraft::ConfirmPlacement,
        // cubecraft_2.cpp:1007-1033); a replace with nothing held, or of another item than the one held, replaced
        // any cube with any furnishing. Refused with the place's answer, s_ugcmap_null_cube_item_info.
        if (session.HeldCube is not PlotCube held || held.ItemId != cubeItem.ItemId) {
            session.Send(CubePacket.EditError(CubePacket.Edit.Replace, UgcMapError.s_ugcmap_null_cube_item_info, session.Player.ObjectId));
            return;
        }

        if (!owner.Housing.TryPlaceCube(cubeItem, plot, metadata, position, rotation, out PlotCube? placedCube, isReplace: true, helper: owner == session ? null : session, byPlayer: true)) {
            return;
        }

        // A replace is the client's place onto a taken cell (the same confirm, cubecraft_2.cpp:1007-1033), so it counts
        // as a place: the owner's decoration score trophy and the placer's install_item. It counted for neither.
        if (!plot.IsPlanner) {
            owner.ConditionUpdate(ConditionType.interior_point, counter: HousingManager.DecorationScore(plot));
        }
        session.Field.ShowPlacedCube(placedCube, CubePacket.ReplaceCube(session.Player.ObjectId, placedCube));

        if (plot.MapId is not Constant.DefaultHomeMapId) {
            session.World.TellPlotChange(new FieldPlotRequest {
                IgnoreChannel = GameServer.GetChannel(),
                MapId = session.Field.MapId,
                PlotNumber = plot.Number,
                UpdateBlock = new FieldPlotRequest.Types.UpdateBlock {
                    BlockUid = placedCube.Id,
                    Replace = new FieldPlotRequest.Types.UpdateBlock.Types.Replace { },
                },
            });
        }
        // As for a place: a planner's cube is only shown, so it counts for nothing.
        if (!plot.IsPlanner) {
            session.ConditionUpdate(ConditionType.install_item, codeLong: cubeItem.ItemId);
        }
    }

    private void HandleLiftupObject(GameSession session, IByteReader packet) {
        var position = packet.Read<Vector3B>();

        if (session.Field == null || session.HeldLiftup != null) {
            session.Send(CubePacket.LiftupError(UgcMapError.s_ugcmap_not_allowed_item, session.Player.ObjectId));
            return;
        }

        if (session.Field.Entities.ObjectWeapons.TryGetValue(position, out ObjectWeapon? objectWeapon)
            && !LiftupRules.InReach(objectWeapon.Position, session.Player.Position, objectWeapon.ActiveDistance)) {
            session.Send(CubePacket.LiftupError(UgcMapError.s_ugcmap_no_cube_to_lift, session.Player.ObjectId));
            return;
        }

        if (!session.Field.LiftupCube(position, out LiftupWeapon? weapon, out int respawnTick)) {
            session.Send(CubePacket.LiftupError(UgcMapError.s_ugcmap_no_cube_to_lift, session.Player.ObjectId));
            return;
        }

        session.HeldLiftup = weapon;
        session.Field.Broadcast(CubePacket.LiftupObject(session.Player, session.HeldLiftup, respawnTick));
        session.Player.InBattle = true;
    }

    private void HandleLiftupDrop(GameSession session) {
        if (session.Field == null || session.HeldLiftup == null) {
            return;
        }

        session.HeldLiftup = null;
        session.Field.Broadcast(CubePacket.LiftupDrop(session.Player));
    }

    private void HandleSetHomeName(GameSession session, IByteReader packet) {
        string name = packet.ReadUnicodeString();
        // The dialogs check the name with the text mask before they send (CheckHomeName, uihomeinfoeditdialog.cpp:191,
        // uirealestatedialog.cpp:327; mask 0xD9, 0xD8 without the length bit); a refusal is the centre error as for a name
        // that is too long.
        if (BanWordStorage?.ContainsBannedWord(name, BanTextChecks.Text) == true) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_center));
            return;
        }
        session.Housing.SetName(name);
    }

    private void HandleSetPasscode(GameSession session, IByteReader packet) {
        // MyPC::SendHouseSetting: the kind (0 public, 1 password, 2 private), the password text, then a flag byte
        // (UIHomePasswordDialog sends no flag). The home option dialog's untouched password field keeps the passcode.
        byte kind = packet.ReadByte();
        string text = packet.ReadUnicodeString();
        if (!HomeOpenRules.TryGetPasscode(kind, text, session.Player.Value.Home.Passcode, out string passcode)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_center));
            return;
        }

        session.Housing.SetPasscode(passcode);
    }

    // CommendHome: the account commends the home it stands in, once a day (HomeCommendRules). The voter gets the time
    // of its commendation (ResponseCube 0x19, which turns its recommend button off), the field the home's new scores
    // (ResponseCube 0x1c for the home info dialog, HomeCommand 1 for the owner, in whichever field and channel it is).
    private void HandleVoteHome(GameSession session) {
        if (session.Field is not HomeFieldManager home) {
            session.Send(CubePacket.ConfirmVote((byte) UgcMapError.s_ugcmap_no_owner_to_commend));
            return;
        }
        long ownerId = home.OwnerId;
        if (CharacterLimits.RefuseLookup(session, Environment.TickCount64)) {
            session.Send(CubePacket.ConfirmVote((byte) UgcMapError.s_ugcmap_add_commend_home_fail_from_db));
            return;
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using GameStorage.Request db = session.GameStorage.Context();
        long last = db.GetLastHomeCommend(session.AccountId);
        if (HomeCommendRules.Check(ownerId, session.AccountId, last, now, TimeZoneInfo.Local) is { } error) {
            session.Send(CubePacket.ConfirmVote((byte) error));
            return;
        }
        if (!db.AddHomeCommend(ownerId, session.AccountId, now)) {
            session.Send(CubePacket.ConfirmVote((byte) UgcMapError.s_ugcmap_add_commend_home_fail_from_db));
            return;
        }

        (long monthBegin, long monthEnd) = HomeCommendRules.MonthSpan(now, TimeZoneInfo.Local);
        (int current, int total) = db.GetHomeCommendScore(ownerId, monthBegin, monthEnd);

        session.Send(CubePacket.ConfirmVote(0, session.AccountId, now));
        // This channel's copies at once (the owner may be in any field here), the other channels through the World.
        HomeArchitectScore.Apply(home, session.FindSessionByAccountId(ownerId), current, total);
        try {
            session.World.UpdateFieldPlot(HomeArchitectScore.Request(home.MapId, ownerId, current, total, GameServer.GetChannel()));
        } catch (RpcException ex) {
            Logger.Warning(ex, "Architect score of home {OwnerId} not sent to the other channels", ownerId);
        }
        session.ConditionUpdate(ConditionType.commend_home);
    }

    private void HandleSetHomeMessage(GameSession session, IByteReader packet) {
        string message = packet.ReadUnicodeString();
        // Checked with the name's mask. The client's dialog checks only the name (uihomeinfoeditdialog.cpp:191), so the
        // player gets the text that says why.
        if (BanWordStorage?.ContainsBannedWord(message, BanTextChecks.Text) == true) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_ban_word_included));
            return;
        }
        session.Housing.SetHomeMessage(message);
    }

    private void HandleClearCubes(GameSession session) {
        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot == null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        foreach (PlotCube cube in session.Housing.RemoveCubes(plot, _ => true)) {
            session.Field?.Broadcast(CubePacket.RemoveCube(session.Player.ObjectId, cube.Position));
        }

        session.Send(NoticePacket.Message(StringCode.s_ugcmap_package_automatic_removal_completed, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
    }

    private void HandleRequestLayout(GameSession session, IByteReader packet) {
        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot == null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        if (plot.Cubes.Count != 0) {
            session.Send(NoticePacket.Message(StringCode.s_err_ugcmap_package_clear_indoor_first, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
            return;
        }

        int slot = packet.ReadInt();

        // A slot the server has no layout in is answered with 0x02 s_ugcmap_db (13), as a layout load is (RequestCube
        // 48): the client shows it with ShowBuildNotice (scenestategame.cpp:9913). Before, it got no answer at all.
        HomeLayout? layout = session.Player.Value.Home.Layouts.FirstOrDefault(homeLayout => homeLayout.Id == slot);
        if (layout == null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        SendLayoutBill(session, layout);
    }

    private static void SendLayoutBill(GameSession session, HomeLayout layout) {
        if (session.Housing.ShowBill(layout, out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) result)) {
            session.Send(CubePacket.BuyCubes(result.cubeCosts, result.cubeCount));
        }
    }

    // An apply that would now take more than the bill the player confirmed is refused before anything changes; a
    // planner's apply takes nothing. The caller sends the new bill, which the client opens again with the new price
    // (FUN_140ee8190 and FUN_140ee83f0, uiugccubebilldialog.cpp:229, :283): newBill. A wallet that is too short gets only
    // its error: the bill has not changed.
    private static bool BillHolds(GameSession session, Plot plot, HomeLayout layout, out bool newBill) {
        UgcMapError refusal = plot.IsPlanner ? UgcMapError.s_ugcmap_ok : session.Housing.ConfirmBill(layout);
        newBill = refusal == UgcMapError.s_ugcmap_not_for_sale;
        if (refusal == UgcMapError.s_ugcmap_ok) {
            return true;
        }
        session.Send(CubePacket.Error(refusal));
        return false;
    }

    private void HandleIncreaseArea(GameSession session) {
        if (session.Field is null || !MayChangeHome(session)) return;
        if (session.Player.Value.Home.IsPlanner) {
            int decorArea = session.Player.Value.Home.PlannerArea + 1;
            if (session.Player.Value.Home.SetPlannerArea(decorArea)) {
                session.Field.Broadcast(CubePacket.IncreaseArea((byte) decorArea));
            }
            return;
        }

        int area = session.Player.Value.Home.Area + 1;
        if (session.Player.Value.Home.SetArea(area) && SaveHome(session, () => session.Player.Value.Home.SetArea(area - 1))) {
            session.Field.Broadcast(CubePacket.IncreaseArea((byte) area));
        }
    }

    private void HandleDecreaseArea(GameSession session) {
        if (session.Field is null || !session.ServerTableMetadata.FeatureTable.IsOn(DownsizeFeature) || !MayChangeHome(session)) return;
        // The client sends this only when its area table has a smaller step (uihomeresizedialog.cpp, OnShrinkArea);
        // a decrease that does not change the area (at the minimum, or a save that failed) removes no cube.
        int newArea;
        if (session.Player.Value.Home.IsPlanner) {
            newArea = session.Player.Value.Home.PlannerArea - 1;
            if (!session.Player.Value.Home.SetPlannerArea(newArea)) {
                return;
            }
        } else {
            newArea = session.Player.Value.Home.Area - 1;
            if (!session.Player.Value.Home.SetArea(newArea)) {
                return;
            }
            if (!SaveHome(session, () => session.Player.Value.Home.SetArea(newArea + 1))) {
                return;
            }
        }
        session.Field.Broadcast(CubePacket.DecreaseArea((byte) newArea));

        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot == null) {
            return;
        }

        // Remove cubes that are now outside the new area
        foreach (PlotCube cube in session.Housing.RemoveCubes(plot, cube => session.Housing.IsCoordOutsideArea(cube.Position))) {
            session.Field.Broadcast(CubePacket.RemoveCube(session.Player.ObjectId, cube.Position));
        }

        Vector3 safeCoord = session.Player.Value.Home.CalculateSafePosition(plot.Cubes.Values.ToList());

        foreach (FieldPlayer fieldPlayer in session.Field.Players.Values) {
            fieldPlayer.MoveToPosition(safeCoord, default);
        }
    }

    private void HandleIncreaseHeight(GameSession session) {
        if (session.Field is null || !MayChangeHome(session)) return;
        if (session.Player.Value.Home.IsPlanner) {
            int decorHeight = session.Player.Value.Home.PlannerHeight + 1;
            if (session.Player.Value.Home.SetPlannerHeight(decorHeight)) {
                session.Field.Broadcast(CubePacket.IncreaseHeight((byte) decorHeight));
            }
            return;
        }

        int height = session.Player.Value.Home.Height + 1;
        if (session.Player.Value.Home.SetHeight(height) && SaveHome(session, () => session.Player.Value.Home.SetHeight(height - 1))) {
            session.Field.Broadcast(CubePacket.IncreaseHeight((byte) height));
        }
    }

    private void HandleDecreaseHeight(GameSession session) {
        if (session.Field is null || !session.ServerTableMetadata.FeatureTable.IsOn(DownsizeFeature) || !MayChangeHome(session)) return;
        // As the area: at the minimum height (3) SetHeight keeps the height, and the cubes of the top layer stayed in
        // bounds but were taken off the plot.
        int newHeight;
        if (session.Player.Value.Home.IsPlanner) {
            newHeight = session.Player.Value.Home.PlannerHeight - 1;
            if (!session.Player.Value.Home.SetPlannerHeight(newHeight)) {
                return;
            }
        } else {
            newHeight = session.Player.Value.Home.Height - 1;
            if (!session.Player.Value.Home.SetHeight(newHeight)) {
                return;
            }
            if (!SaveHome(session, () => session.Player.Value.Home.SetHeight(newHeight + 1))) {
                return;
            }
        }
        session.Field.Broadcast(CubePacket.DecreaseHeight((byte) newHeight));

        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot == null) {
            return;
        }

        // Remove cubes that are now outside the new height
        foreach (PlotCube cube in session.Housing.RemoveCubes(plot, cube => cube.Position.Z > newHeight)) {
            session.Field.Broadcast(CubePacket.RemoveCube(session.Player.ObjectId, cube.Position));
        }

        Vector3 safeCoord = session.Player.Value.Home.CalculateSafePosition(plot.Cubes.Values.ToList());
        foreach (FieldPlayer fieldPlayer in session.Field.Players.Values) {
            fieldPlayer.MoveToPosition(safeCoord, default);
        }
    }

    private void HandleInteriorDesignCheckIn(GameSession session) {
        Plot? plot = session.Housing.GetFieldPlot();
        if (plot == null) {
            session.Send(CubePacket.InteriorCheckInError(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        // Another player's home: the check-in's own answer (0x28) with the error the generic one carried.
        if (plot.OwnerId != session.AccountId) {
            session.Send(CubePacket.InteriorCheckInError(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        // The score is that of the plot's cubes, and a planner's cubes cost nothing.
        if (plot.IsPlanner) {
            session.Send(CubePacket.InteriorCheckInError(UgcMapError.s_err_cannot_use_in_design_home));
            return;
        }

        session.Housing.InteriorCheckIn(plot);
    }

    private void HandleInteriorDesignReward(GameSession session, IByteReader packet) {
        byte rewardId = packet.ReadByte();
        session.Housing.InteriorReward(rewardId);
    }

    // The options are the owner's (HomePermissionRules.MayChange). They are saved at once: a player who enters
    // the home later gets them from the database (LoadUgcMapHandler), not from the owner's session.
    private static bool InOwnHome(GameSession session) {
        return session.Field is HomeFieldManager home && HomePermissionRules.MayChange(home.OwnerId, session.AccountId);
    }

    // Whether the player changes this home's settings now. A refusal is answered (0x02, which the client shows with
    // ShowBuildNotice, scenestategame.cpp:9913): a click past the save limit changed nothing and said nothing.
    private static bool MayChangeHome(GameSession session) {
        if (!InOwnHome(session)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return false;
        }
        if (CharacterLimits.RefuseSave(session, Environment.TickCount64)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return false;
        }
        return true;
    }

    // Stores a setting just changed; undo puts the old one back when it cannot be stored, and the player is told.
    private static bool SaveHome(GameSession session, Action undo) {
        if (session.Housing.SaveHome(undo)) {
            return true;
        }
        session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
        return false;
    }

    private void HandleEnablePermission(GameSession session, IByteReader packet) {
        var permission = packet.Read<HomePermission>();
        bool enabled = packet.ReadBool();
        if (session.Field is null || !MayChangeHome(session)) return;

        Action undo = KeepPermission(session.Player.Value.Home, permission);
        if (HomePermissionRules.Enable(session.Player.Value.Home.Permissions, permission, enabled) && SaveHome(session, undo)) {
            // The field keeps the home it loaded; its rows are the ones the server checks (InstrumentHandler).
            if (session.Field is HomeFieldManager home && home.Home != session.Player.Value.Home) {
                HomePermissionRules.Enable(home.Home.Permissions, permission, enabled);
            }
            // A home PvP match's row stays as the match has it; the match puts the saved row back at its end.
            if (!MatchHolds(session, permission)) {
                session.Field.Broadcast(CubePacket.EnablePermission(permission, enabled));
            }
            if (permission == HomePermission.Pvp && session.Field is HomeFieldManager field) {
                HomeRowCheck.DismissBlockedPets(field);
            }
        }
    }

    private void HandleSetPermission(GameSession session, IByteReader packet) {
        var permission = packet.Read<HomePermission>();
        var setting = packet.Read<HomePermissionSetting>();
        if (session.Field is null || !MayChangeHome(session)) return;

        Action undo = KeepPermission(session.Player.Value.Home, permission);
        if (HomePermissionRules.Set(session.Player.Value.Home.Permissions, permission, setting) is { } applied && SaveHome(session, undo)) {
            if (session.Field is HomeFieldManager home && home.Home != session.Player.Value.Home) {
                HomePermissionRules.Set(home.Home.Permissions, permission, setting);
            }
            if (!MatchHolds(session, permission)) {
                session.Field.Broadcast(CubePacket.SetPermission(permission, applied));
            }
            if (permission == HomePermission.Pvp && session.Field is HomeFieldManager field) {
                HomeRowCheck.DismissBlockedPets(field);
            }
        }
    }

    // Puts the permission's row back as it is now, for a change that cannot be stored.
    private static Action KeepPermission(Home home, HomePermission permission) {
        bool had = home.Permissions.TryGetValue(permission, out HomePermissionSetting before);
        return () => {
            if (had) {
                home.Permissions[permission] = before;
            } else {
                home.Permissions.Remove(permission);
            }
        };
    }

    private static bool MatchHolds(GameSession session, HomePermission permission) {
        return session.Field is HomeFieldManager { PvpZone: HomePvpField match } && match.Overlays(permission);
    }

    // The save slot dialog's name box holds 0x14 characters (UIHomeSaveSlotDialog, uihomesaveslotdialog.cpp:452 for a
    // layout, :485 for a blueprint, SetInput's nMax); a longer name, or one with a control character, is not the
    // client's and is not stored (it was saved and sent back as it came).
    public const int LayoutNameMax = 0x14;

    private void HandleSaveLayout(GameSession session, IByteReader packet) {
        int slot = packet.ReadInt();
        string name = packet.ReadUnicodeString();

        Home home = session.Player.Value.Home;
        if (slot is > Constant.HomeMaxLayoutSlots or < 0) {
            return;
        }
        if (!UgcRules.DesignNameValid(name, LayoutNameMax)) {
            return;
        }

        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot == null) {
            session.Send(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }
        if (CharacterLimits.RefuseSave(session, Environment.TickCount64)) {
            session.Send(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_db));
            return;
        }

        byte area = home.IsPlanner ? home.PlannerArea : home.Area;
        byte height = home.IsPlanner ? home.PlannerHeight : home.Height;
        // The slot keeps the home's look (background, lighting, camera) with its size and cubes, as a blueprint does:
        // the Saved Layouts and the blueprint designer share one slot dialog and one "save the home" text in the client
        // (UIHomeSaveSlotDialog, which sends 0x2e or 0x40 and shows only a name and a time), and a load that left the
        // look as it was brought the furniture back in another interior.
        HomeLayout? layout = StoreLayoutSlot(session, home.Layouts, new HomeLayout(slot, name, area, height, DateTimeOffset.Now, SlotCubes(plot)) {
            Background = home.Background,
            Lighting = home.Lighting,
            Camera = home.Camera,
        }, CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_db));
        if (layout is null) {
            Logger.Error("Failed to save layout for {AccountId}", session.AccountId);
            return;
        }

        session.Send(CubePacket.SaveLayout(session.AccountId, layout));
    }

    // The cubes a slot keeps: all but the assistants. With one placed, both clients say before they save a layout or a
    // blueprint that assistants are not saved (UIHomeMenuDialog::OnDesignSave and OnBlueprintSave, text
    // s_err_ugcmap_cant_save_maid). Before, a load placed the assistant too, and hired a new one when none was in storage.
    private static List<PlotCube> SlotCubes(Plot plot) => plot.Cubes.Values.Where(cube => cube.Metadata.Housing?.MaidId is not > 0).ToList();

    // Puts a new layout in its slot of the home's saved layouts or blueprints. The new layout, the home row (which
    // lists the slots) and the removal of the slot's old layout are one transaction, and the slots in memory are put
    // back when it is not stored: null then, the slot still has its old layout, and the player was sent refusal. Before,
    // the old one was removed first, so a failed save lost both.
    private HomeLayout? StoreLayoutSlot(GameSession session, List<HomeLayout> slots, HomeLayout layout, ByteWriter refusal) {
        HomeLayout[] before = slots.ToArray();
        HomeLayout[] replaced = slots.Where(slot => slot.Id == layout.Id).ToArray();

        bool? stored = false;
        using GameStorage.Request db = session.GameStorage.Context();
        db.BeginTransaction();
        try {
            HomeLayout? saved = db.SaveHomeLayout(layout);
            if (saved is not null) {
                slots.RemoveAll(replaced.Contains);
                slots.Add(saved);
                if (db.SaveHome(session.Player.Value.Home) && replaced.All(old => db.RemoveHomeLayout(old.Uid))) {
                    stored = CommitLayout(session, db, saved.Uid, refusal);
                }
                if (stored == true) {
                    return saved;
                }
            }
        } finally {
            if (stored != true) {
                slots.Clear();
                slots.AddRange(before);
            }
        }
        if (stored == false) { // unknown: told before the session's end (CommitLayout)
            session.Send(refusal);
        }
        return null;
    }

    // When the commit throws, the new layout's row tells whether it was kept. Taken for a failed store, a kept one left
    // the old slots in memory, and the next save of the home listed the removed layout: both were lost. A row that
    // cannot be read (null) ends the session after its refusal is sent, and nothing more of it is stored
    // (GameSession.EndUnknownStore).
    private bool? CommitLayout(GameSession session, GameStorage.Request db, long layoutUid, ByteWriter refusal) {
        try {
            return db.Commit();
        } catch (Exception ex) {
            bool? kept = db.SettleCommit(() => {
                try {
                    session.MarkReadFault?.Invoke();
                    using GameStorage.Request read = session.GameStorage.Context();
                    return read.HomeLayoutStored(layoutUid, GameSession.MarkLockWaitSeconds);
                } catch (Exception readEx) {
                    Logger.Error(readEx, "Layout {LayoutUid} not read after a commit that threw", layoutUid);
                    return null;
                }
            });
            Logger.Error(ex, "The commit of layout {LayoutUid} threw, kept: {Kept}", layoutUid, kept);
            if (kept == null) {
                session.EndUnknownStore("HomeLayout", refusal);
            }
            return kept;
        }
    }

    private void HandleLoadLayout(GameSession session, IByteReader packet) {
        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot is null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        if (plot.Cubes.Count != 0) {
            session.Send(NoticePacket.Message(StringCode.s_err_ugcmap_package_clear_indoor_first, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
            return;
        }

        int slot = packet.ReadInt();

        Home home = session.Player.Value.Home;

        // The client sends 48 only from the bill of a saved layout (UIUGCCubeBillDialog::SendRequestCube kind 1,
        // uiugccubebilldialog.cpp:216, :256) with the layout's id, slot 0 included; a blueprint is confirmed with 70
        // and its item uid (kind 3). Slot 0 applied the staged blueprint, unchecked against the item, instead of the
        // layout saved in slot 0.
        HomeLayout? layout = home.Layouts.FirstOrDefault(homeLayout => homeLayout.Id == slot);
        if (layout is null) {
            Logger.Error("Failed to find layout {Slot} for {AccountId}", slot, session.AccountId);
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        if (!BillHolds(session, plot, layout, out bool newBill)) {
            if (newBill) {
                SendLayoutBill(session, layout);
            }
            return;
        }

        session.Housing.StagedItemBlueprint = null;
        session.Housing.StagedBlueprintItemUid = 0;
        // The slot's look is applied with its cubes (isBlueprint is the look's switch).
        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);
    }

    // The client confirms the bill of a blueprint item (UIUGCCubeBillDialog::SendRequestCube and FUN_140ee83f0,
    // uiugccubebilldialog.cpp:222, :302): long uid of the item whose use opened the bill.
    private void HandleApplyBlueprint(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();

        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot is null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        if (plot.Cubes.Count != 0) {
            session.Send(NoticePacket.Message(StringCode.s_err_ugcmap_package_clear_indoor_first, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
            return;
        }

        if (!BlueprintBillRule.Confirms(session.Housing.StagedItemBlueprint != null, session.Housing.StagedBlueprintItemUid, itemUid)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db)); // as for a layout slot that holds none
            return;
        }

        ApplyStagedBlueprint(session, plot);
    }

    private void ApplyStagedBlueprint(GameSession session, Plot plot) {
        if (session.Housing.StagedItemBlueprint is null) {
            return;
        }

        HomeLayout? layout;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            layout = db.GetHomeLayout(session.Housing.StagedItemBlueprint.BlueprintUid);
        }
        if (layout is null) {
            Logger.Error("Failed to load layout for {AccountId}", session.AccountId);
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        // The blueprint stays staged, so the new bill can be confirmed.
        if (!BillHolds(session, plot, layout, out bool newBill)) {
            if (newBill && session.Housing.ShowBill(layout, out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) result)) {
                session.Send(CubePacket.CalculateEstimate(result.cubeCosts, result.cubeCount, preview: false));
            }
            return;
        }

        session.Housing.StagedItemBlueprint = null;
        session.Housing.StagedBlueprintItemUid = 0;
        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);
    }


    // UIHomeOptionDialog::SendRequestCubeMode49 (uihomeoptiondialog.cpp:278, the "send everyone out" button of the
    // home options): no fields. The owner's client shows its own notice. Every visitor of another account gets
    // ResponseCube 0x1a (leave within 10 seconds, or Exit now) and, if that same field entry is still in the home
    // after the delay, goes back to the return map.
    private void HandleKickOut(GameSession session) {
        if (session.Field is not HomeFieldManager home) return;
        var told = new Dictionary<int, FieldPlayer>();
        foreach ((int objectId, FieldPlayer visitor) in home.Players) {
            if (HomeVisitorRules.SentOutWithAll(home.OwnerId, session.AccountId, visitor.Value.Account.Id)) {
                visitor.Session.Send(CubePacket.KickOut());
                told[objectId] = visitor;
            }
        }
        if (told.Count == 0) return;

        home.Scheduler.Schedule(() => SendOutStillThere(home, told), HomeVisitorRules.SendOutDelay);
    }

    // The send-everyone-out timer: only the field entries told to leave that are still in the home go.
    internal static void SendOutStillThere(FieldManager home, IReadOnlyDictionary<int, FieldPlayer> told) {
        foreach (FieldPlayer visitor in HomeVisitorRules.StillToSendOut(told, home.Players)) {
            visitor.Session.SendBack();
        }
    }

    private void HandleSetBackground(GameSession session, IByteReader packet) {
        if (session.Field is null || !MayChangeHome(session)) return;
        var background = packet.Read<HomeBackground>();
        HomeBackground before = session.Player.Value.Home.Background;
        if (session.Player.Value.Home.SetBackground(background) && SaveHome(session, () => session.Player.Value.Home.SetBackground(before))) {
            session.Field.Broadcast(CubePacket.SetBackground(background));
        }
    }

    private void HandleSetLighting(GameSession session, IByteReader packet) {
        if (session.Field is null || !MayChangeHome(session)) return;
        var lighting = packet.Read<HomeLighting>();
        HomeLighting before = session.Player.Value.Home.Lighting;
        if (session.Player.Value.Home.SetLighting(lighting) && SaveHome(session, () => session.Player.Value.Home.SetLighting(before))) {
            session.Field.Broadcast(CubePacket.SetLighting(lighting));
        }
    }

    private void HandleSetCamera(GameSession session, IByteReader packet) {
        if (session.Field is null || !MayChangeHome(session)) return;
        var camera = packet.Read<HomeCamera>();
        HomeCamera before = session.Player.Value.Home.Camera;
        if (session.Player.Value.Home.SetCamera(camera) && SaveHome(session, () => session.Player.Value.Home.SetCamera(before))) {
            session.Field.Broadcast(CubePacket.SetCamera(camera));
        }
    }

    // Every refusal is answered with 0x3f result 0 as well (CreateBlueprintFailed): the client closes its upload dialog
    // and shows its own notice only on that answer (ugcmanager_4.cpp:3934-3964); before, a refusal left it open.
    private void HandleCreateBlueprint(GameSession session) {
        if (!CreateBlueprint(session)) {
            session.Send(CubePacket.CreateBlueprintFailed());
        }
    }

    private bool CreateBlueprint(GameSession session) {
        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot is null) {
            return false;
        }

        if (!TableMetadata.UgcDesignTable.Entries.TryGetValue(Constant.BlueprintId, out UgcDesignTable.Entry? design)) {
            Logger.Error("Failed to find design {BlueprintId}", Constant.BlueprintId);
            return false;
        }

        long blueprintCost = design.CreatePrice;

        // Nothing is paid or written before the bag is known to take the blueprint: the merets were taken first and
        // a full bag lost them, with the layout row saved for no item.
        Item? item = session.Field?.ItemDrop.CreateItem(Constant.BlueprintId);
        if (item is null) {
            return false;
        }
        lock (session.Item) {
            if (!session.Item.Inventory.CanAdd(item)) {
                session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory));
                return false;
            }

            // Taken here without a packet (another thread can take merets too: a wedding hall paid by the partner),
            // given back when a row cannot be made, and shown where the take was before.
            if (!session.Currency.TryTakeMeret(blueprintCost, notify: false)) {
                session.Send(CubePacket.Error(UgcMapError.s_err_ugcmap_not_enough_merat_balance));
                return false;
            }
        }

        Home home = session.Player.Value.Home;
        byte area = home.PlannerArea;
        byte height = home.PlannerHeight;
        var homeLayout = new HomeLayout(0, "Blueprint", area, height, DateTimeOffset.Now, plot.Cubes.Values.ToList()) {
            Background = home.Background,
            Lighting = home.Lighting,
            Camera = home.Camera,
        };

        // The layout row, the item row and the merets are stored together (TrySavePurchase): the rows were written
        // at once and the merets left to the next session save, so a crash between them kept the blueprint unpaid.
        // A refused store writes neither row and gives the merets back.
        Item? created = null;
        bool stored = session.TrySavePurchase(db => {
            HomeLayout? layout = db.SaveHomeLayout(homeLayout);
            if (layout is null) {
                return false;
            }
            item.Blueprint = new ItemBlueprint {
                BlueprintUid = layout.Uid,
                Width = home.PlannerArea,
                Length = home.PlannerArea,
                Height = home.PlannerHeight,
                CreationTime = DateTimeOffset.Now,
                AccountId = session.AccountId,
                CharacterId = session.CharacterId,
                CharacterName = session.PlayerName,
            };
            // The answer carries the bag item's uid and the client looks the item up by it (CUgcManager::FUN_14188ff10,
            // ugcmanager_4.cpp:3939-3942); the add of a new item puts a copy with the new row's uid in the bag, so the
            // answer sent uid 0 and the staged item was not the bag's. The row is made here and that item added.
            created = db.CreateItem(session.CharacterId, item);
            return created is not null;
        }, () => session.Currency.ReturnMeret(blueprintCost));
        if (!stored || created is null) {
            Logger.Error("Failed to store blueprint layout and item for {CharacterId}", session.CharacterId);
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return false;
        }

        session.Currency.NotifyMeretTaken(blueprintCost);
        // The room was checked before the store; should another add have taken it since, the paid item goes by mail,
        // and the request is answered with a failure so the client's upload dialog does not wait on it (before, no
        // answer was sent). Chosen here: no extra notice says the blueprint was mailed.
        if (!session.Item.Inventory.Add(created, notifyNew: true, commit: true)) {
            if (!session.Item.MailHeldItem(created)) {
                Logger.Error("Blueprint {Uid} of {CharacterId} was neither added nor mailed", created.Uid, session.CharacterId);
            }
            return false;
        }
        // create_blueprint (23500025 "Create a blueprint once").
        session.ConditionUpdate(ConditionType.create_blueprint);

        session.StagedUgcItem = created;
        session.Send(CubePacket.CreateBlueprint(created.Uid, created.Blueprint!));
        return true;
    }

    private void HandleSaveBlueprint(GameSession session, IByteReader packet) {
        int slot = packet.ReadInt();
        string name = packet.ReadUnicodeString();

        Home home = session.Player.Value.Home;
        if (slot is > Constant.HomeMaxLayoutSlots or < 0) {
            return;
        }
        if (!UgcRules.DesignNameValid(name, LayoutNameMax)) {
            return;
        }

        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot == null) {
            session.Send(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_dont_have_ownership, blueprint: true));
            return;
        }
        if (CharacterLimits.RefuseSave(session, Environment.TickCount64)) {
            session.Send(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_db, blueprint: true));
            return;
        }

        byte area = home.PlannerArea;
        byte height = home.PlannerHeight;
        var homeLayout = new HomeLayout(slot, name, area, height, DateTimeOffset.Now, SlotCubes(plot)) {
            Background = home.Background,
            Lighting = home.Lighting,
            Camera = home.Camera,
        };
        HomeLayout? layout = StoreLayoutSlot(session, home.Blueprints, homeLayout, CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_db, blueprint: true));
        if (layout is null) {
            Logger.Error("Failed to save layout for {AccountId}", session.AccountId);
            return;
        }

        session.Send(CubePacket.SaveBlueprint(session.AccountId, layout));
    }

    private void HandleLoadBlueprint(GameSession session, IByteReader packet) {
        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot is null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        if (plot.Cubes.Count != 0) {
            session.Send(NoticePacket.Message(StringCode.s_err_ugcmap_package_clear_indoor_first, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
            return;
        }

        int slot = packet.ReadInt();

        Home home = session.Player.Value.Home;
        // A missing slot gets 0x02 s_ugcmap_db, as a layout load and a layout bill do; before, no answer.
        HomeLayout? layout = home.Blueprints.FirstOrDefault(homeLayout => homeLayout.Id == slot);
        if (layout is null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        // The client loads a slot only in the blueprint planner (SendRequestCubeMode65) and has no bill for it.
        if (!BillHolds(session, plot, layout, out _)) {
            return;
        }

        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);
    }

    private void HandleCalculateEstimate(GameSession session, IByteReader packet) {
        long blueprintId = packet.ReadLong();
        packet.ReadBool(); // always true

        if (CharacterLimits.RefuseLookup(session, Environment.TickCount64)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        // As for a preview: only a blueprint in the own bag or listed on the market, not any stored layout by uid.
        bool inOwnBag = session.Item.Inventory.Filter(item => item.Blueprint != null && item.Blueprint.BlueprintUid == blueprintId).Count > 0;
        bool listed = !inOwnBag && db.IsUgcMarketBlueprintListed(blueprintId);
        if (!BlueprintPreviewRule.BlueprintAllows(listed, inOwnBag)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db)); // sold or taken off the market meanwhile
            return;
        }

        HomeLayout? layout = db.GetHomeLayout(blueprintId);
        if (layout is null) {
            Logger.Error("Failed to load layout for {AccountId}", session.AccountId);
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        if (session.Housing.RequestLayout(layout, out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) result)) {
            session.Send(CubePacket.CalculateEstimate(result.cubeCosts, result.cubeCount));
        }
    }

    private void HandlePreviewBlueprint(GameSession session, IByteReader packet) {
        long blueprintId = packet.ReadLong();

        Plot? plot = session.Housing.GetOwnFieldPlot();
        if (plot is null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        // A preview builds only in the model home, never in a real home or another planner.
        if (!BlueprintPreviewRule.PlotAllows(plot.PlotMode)) {
            return;
        }

        if (CharacterLimits.RefuseLookup(session, Environment.TickCount64)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        bool inOwnBag = session.Item.Inventory.Filter(item => item.Blueprint != null && item.Blueprint.BlueprintUid == blueprintId).Count > 0;
        bool listed = !inOwnBag && db.IsUgcMarketBlueprintListed(blueprintId);
        if (!BlueprintPreviewRule.BlueprintAllows(listed, inOwnBag)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db)); // sold or taken off the market meanwhile
            return;
        }

        HomeLayout? layout = db.GetHomeLayout(blueprintId);
        if (layout is null) {
            Logger.Error("Failed to load layout for {AccountId}", session.AccountId);
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        if (BlueprintPreviewRule.ClearsFirst(plot.Cubes.Count)) {
            // The model home still shows an earlier preview: take it down and ask the client to send the request
            // again. The client holds that second request until its own cube changes are done.
            foreach (PlotCube cube in session.Housing.RemoveCubes(plot, _ => true)) {
                session.Field?.Broadcast(CubePacket.RemoveCube(session.Player.ObjectId, cube.Position));
            }
            if (!BlueprintPreviewRule.ClearsFirst(plot.Cubes.Count)) {
                session.Send(CubePacket.PreviewBlueprintAgain(blueprintId));
            }
            return;
        }

        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);
    }

    // The answer is ResponseCube 0x47 with the first check that fails (HomeSummonRules); a summon that passes them
    // moves the named character of the same home to the cube, as a portal cube to another of the home does
    // (FieldManager.UsePortal, PortalInHome): the home's floor is its cubes, which the field's navmesh does not hold.
    private static void HandleHomeSummon(GameSession session, string cubeId, string name) {
        // only a summon cube opens the dialog (FunctionCubeMetadata.Summon); any other cube is answered as not placed
        FieldFunctionInteract? cube = session.Field is HomeFieldManager && session.Field.TryGetFieldFunctionInteract(cubeId) is { Value.Summon: true } summon
            ? summon : null;
        FieldPlayer? target = null;
        bool targetIndoor = cube != null && session.Field!.TryGetPlayer(name, out target);
        FunctionCubeError error = HomeSummonRules.Check(cube != null, session.Player.Position, cube?.Position ?? default, targetIndoor);
        if (error != FunctionCubeError.ok) {
            session.Send(CubePacket.FunctionCubeError(error));
            return;
        }
        target!.Session.Send(PortalPacket.MoveByPortal(target, cube!.Position, cube.Rotation));
    }
}

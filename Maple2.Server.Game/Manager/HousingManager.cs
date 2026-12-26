using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Serilog;
using Maple2.Tools;

namespace Maple2.Server.Game.Manager;

public class HousingManager {
    private readonly GameSession session;
    private readonly TableMetadataStorage tableMetadata;
    private Home Home => session.Player.Value.Home;

    private readonly ILogger logger = Log.Logger.ForContext<HousingManager>();

    public ItemBlueprint? StagedItemBlueprint = null;
    // Uid of the blueprint item the staged blueprint came from; the client names it when it confirms the bill.
    public long StagedBlueprintItemUid;
    // The last bill the player was shown to confirm, by the layout's uid.
    private (long LayoutUid, Dictionary<FurnishingCurrencyType, long> Costs)? shownBill;

    public HousingManager(GameSession session, TableMetadataStorage tableMetadata) {
        this.session = session;
        this.tableMetadata = tableMetadata;
    }

    public void SetPlot(PlotInfo? plot) {
        Home.Outdoor = plot;

        session.Field?.Broadcast(CubePacket.UpdateProfile(session.Player));
    }

    public void SetName(string name) {
        if (session.Field is null) return;
        if (!TrophyReportRules.HomeNameAllowed(name, Constant.HomeNameMaxLength)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_center));
            return;
        }

        // The home takes its outdoor plot's name (Home.Name), so the owner of a plot can name a home that was never
        // made. It is made here: with a name alone it would count as made, without its size, level and expiry. The
        // cubes an unnamed home holds stay in it.
        if (string.IsNullOrEmpty(Home.Indoor.Name) && !InitNewHome(name, null)) {
            return;
        }

        string indoorBefore = Home.Indoor.Name;
        Home.Indoor.Name = name;
        PlotInfo? plot = Home.Outdoor;
        using GameStorage.Request db = session.GameStorage.Context();
        if (plot != null) {
            string plotBefore = plot.Name;
            plot.Name = name;
            if (!db.SavePlotInfoName(plot.Id, name)) {
                RestoreName(plot, plotBefore);
                RestoreName(Home.Indoor, indoorBefore);
                session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
                return;
            }
            UpdatePlotOnChannel(plot);
            UpdatePlotOnOtherChannels(plot);
        } else {
            if (!db.SavePlotInfo(Home.Indoor)) {
                RestoreName(Home.Indoor, indoorBefore);
                session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
                return;
            }
        }

        session.Field.Broadcast(CubePacket.SetHomeName(Home));
        session.Field.Broadcast(CubePacket.UpdateProfile(session.Player));
    }

    // The setter of Name ignores a blank one, so a home that had no name would keep the refused one.
    private static void RestoreName(PlotInfo plot, string before) {
        plot.ClearName();
        plot.Name = before;
    }

    public void SetHomeMessage(string message) {
        if (message.Length > Constant.HomeMessageMaxLength) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_center));
            return;
        }

        string before = Home.Message;
        Home.Message = message;
        if (!SaveHome(() => Home.Message = before)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        session.Field?.Broadcast(CubePacket.SetHomeMessage(Home.Message));
    }

    public void SetPasscode(string passcode) {
        if (passcode.Length != 0 && !HomeOpenRules.IsPrivate(passcode) && !HomeOpenRules.IsPasscode(passcode)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_center));
            return;
        }

        string? before = Home.Passcode;
        Home.Passcode = passcode;
        if (!SaveHome(() => Home.Passcode = before)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        session.Send(CubePacket.SetPasscode());
        // The reply changes nothing on the client: the option dialog shows the open type of the house info, so
        // the owner gets it again with the new type.
        session.Send(CubePacket.UpdateProfile(session.Player));

        if (!HomeOpenRules.IsPrivate(passcode)) {
            return;
        }
        // A home set to private keeps no visitors: they leave the way a kicked visitor does. The owner can
        // change the setting from any map.
        HomeVisitors.MoveOutEverywhere(session, 0);
    }

    public bool SaveHome() {
        using GameStorage.Request db = session.GameStorage.Context();
        return db.SaveHome(Home);
    }

    // Stores a setting just changed in Home. When it cannot be stored, undo puts the old value back: the player was
    // told it failed, and the next save of the session would store the new one after all.
    public bool SaveHome(Action undo) {
        if (SaveHome()) {
            return true;
        }
        undo();
        return false;
    }

    public bool SavePlots() {
        using GameStorage.Request db = session.GameStorage.Context();
        return db.SavePlotInfo(Home.Indoor);
    }

    // Retrieves plot directly from field which includes cube data.
    public Plot? GetFieldPlot() {
        if (session.Field == null) {
            return null;
        }

        Plot? plot;
        if (session.Field.MapId == Home.Indoor.MapId) {
            session.Field.Plots.TryGetValue(Home.Indoor.Number, out plot);
            return plot;
        }

        if (Home.Outdoor == null) {
            return null;
        }

        session.Field.Plots.TryGetValue(Home.Outdoor.Number, out plot);
        return plot;
    }

    // The field plot when it belongs to this account: the plot a session may edit.
    public Plot? GetOwnFieldPlot() {
        Plot? plot = GetFieldPlot();
        return plot != null && HomeEditRules.OwnsPlot(plot.OwnerId, session.AccountId) ? plot : null;
    }

    public Plot? GetIndoorPlot() {
        if (session.Field is not HomeFieldManager homeField) {
            return null;
        }

        if (session.AccountId != homeField.OwnerId || session.Field.MapId != Home.Indoor.MapId) return null;

        session.Field.Plots.TryGetValue(Home.Indoor.Number, out Plot? plot);
        return plot;
    }

    public bool SaveFieldPlot(int number) {
        if (session.Field?.Plots.TryGetValue(number, out Plot? plot) != true) {
            return false;
        }

        return true;
    }

    public bool BuyPlot(int plotNumber) {
        PlotInfo? plotInfo = Home.Outdoor;
        if (plotInfo != null) {
            session.Send(plotInfo.Number == plotNumber
                ? CubePacket.Error(UgcMapError.s_ugcmap_my_house)
                : CubePacket.Error(UgcMapError.s_ugcmap_cant_buy_more_than_two_house));
            return false;
        }

        if (session.Field == null || !session.Field.Plots.TryGetValue(plotNumber, out Plot? plot)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_not_a_buyable));
            return false;
        }

        if (!HomeEditRules.SoldAsOnePlot(plot.Metadata.Type)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_not_a_buyable));
            return false;
        }

        if (plot.OwnerId != 0 || plot.State != PlotState.Open) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_already_owned));
            return false;
        }

        UgcMapGroup.Cost contract = plot.Metadata.ContractCost;

        int costAmount = contract.Amount;
        if (EventSaleRules.PlotSale(session.FindEvent(GameEventType.UGCMapContractSale))?.Metadata.Data is UGCMapContractSale sale) {
            costAmount = EventSaleRules.PlotSaleCost(costAmount, sale.DiscountAmount);
        }

        // The check and the charge are one step: the merets can also be taken on another thread (a partner's paid
        // wedding hall), so a charge after the save could fail with the plot already saved.
        if (!TryRemoveCost(session, contract.ItemId, costAmount)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_not_enough_money));
            return false;
        }

        // The cost is stored in the plot's transaction (TrySavePurchase): left to the next session save, a crash
        // after the plot row was written kept the plot unpaid. A failed buy (owned on another channel, or a failed
        // save) costs nothing: the cost is given back before the account lock is, and the home's outdoor plot is
        // left as it was.
        PlotInfo? bought = null;
        if (!session.TrySavePurchase(db => (bought = db.BuyPlot(session.PlayerName, session.AccountId, plot, TimeSpan.FromDays(contract.Days))) != null,
                () => RefundCost(session, contract.ItemId, costAmount))) {
            bought = null;
        }
        plotInfo = bought;
        if (plotInfo == null) {
            logger.Warning("Failed to buy plot: {PlotId}, {OwnerId}", plot.Id, plot.OwnerId);
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return false;
        }

        session.ConditionUpdate(ConditionType.buy_house);
        // The plot is stored and paid: a field that does not take the change is logged, and the plot is still the player's.
        UpdatePlotOnChannel(plotInfo);
        session.Field.Broadcast(CubePacket.BuyPlot(plotInfo));
        SetPlot(plotInfo);
        UpdatePlotOnOtherChannels(plotInfo);
        return true;
    }

    public PlotInfo? ForfeitPlot() {
        PlotInfo? plotInfo = Home.Outdoor;
        if (plotInfo == null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return null;
        }

        // An expired plot is not forfeited: World takes it back as soon as it expires (FieldPlotExpiryCheck), and the
        // storage refuses it too. The client has no rule of its own; this error is the server's.
        if (plotInfo.ExpiryTime < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_not_extension_date));
            return null;
        }

        if (!session.FindField(plotInfo.MapId, out FieldManager? fieldManager)) {
            // Should we instantiate a field manager instead of giving an error?
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_system_error));
            return null;
        }

        if (!fieldManager.Plots.TryGetValue(plotInfo.Number, out Plot? plot)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_system_error));
            return null;
        }

        plotInfo = StoreForfeit(plot);
        if (plotInfo == null) {
            logger.Warning("Failed to forfeit plot: {PlotId}, {OwnerId}", plot.Id, plot.OwnerId);
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return null;
        }

        // The plots are the field thread's, and the owner can give the plot up from any map.
        if (session.Field == fieldManager) {
            ForfeitPlotOnField(fieldManager, plot, plotInfo, session.AccountId);
        } else {
            FieldManager plotField = fieldManager;
            PlotInfo forfeited = plotInfo;
            long accountId = session.AccountId;
            plotField.RunOnField(() => ForfeitPlotOnField(plotField, plot, forfeited, accountId));
        }
        SetPlot(null);
        session.World.TellPlotChange(new FieldPlotRequest {
            IgnoreChannel = GameServer.GetChannel(),
            MapId = fieldManager.MapId,
            PlotNumber = plotInfo.Number,
            UpdatePlot = new FieldPlotRequest.Types.UpdatePlot {
                AccountId = session.AccountId,
                Forfeit = true,
            },
        });
        return plotInfo;
    }

    // The plot without its owner, stored together with its furnishings on their way back: to furnishing storage, the
    // ones storage does not take by mail, as when a plot runs out (GameStorage.ExpirePlot). The client's contract
    // window says it: "the outdoor materials will be returned" (s_realestate_sell_desc). Null when nothing is stored.
    private PlotInfo? StoreForfeit(Plot plot) {
        // Each stack that changes has its packet: in the bulk build bracket the client prints no line per cube.
        bool bulk = plot.Cubes.Count > 0;
        if (bulk) {
            session.Send(CubePacket.BulkBuild(true));
        }
        try {
            FurnishingManager furnishing = session.Item.Furnishing;
            PlotInfo? forfeited = null;
            CubeReturn? back = null;
            List<long> returned = [];
            List<(long CharacterId, long MailId)> mailed = [];
            bool stored = StoreHolding(plot.EditLock, session.Item, db => db.SaveCubes(plot, [], session.CharacterId, mailed, cubes => {
                returned = cubes.Select(cube => cube.Id).ToList();
                return back = furnishing.PlanReturn(cubes, session.CharacterId);
            }) != null && (forfeited = db.ForfeitPlot(session.AccountId, plot)) != null, () => false, () => {
                if (back != null) {
                    furnishing.ApplyReturn(back, returned);
                }
            }, new Stack<Action>(), unknown: () => plot.Unsettled = true);
            if (!stored) {
                return null;
            }
            FieldManager.NotifyMailed(session, mailed);
            return forfeited;
        } finally {
            if (bulk) {
                session.Send(CubePacket.BulkBuild(false));
            }
        }
    }

    // Puts a stored forfeit on the field of the plot. Not when the field has read the rows of a new owner since.
    private void ForfeitPlotOnField(FieldManager field, Plot plot, PlotInfo forfeited, long previousOwnerId) {
        if (plot.OwnerId != 0 && plot.OwnerId != previousOwnerId) {
            return;
        }
        UpdatePlotOnField(field, forfeited);
        // The plot's cubes are back with their owner (StoreForfeit): they leave the plot here as well, or its next owner
        // would have them.
        field.ForfeitPlotOnField(plot, previousOwnerId);
        field.Broadcast(CubePacket.ForfeitPlot(forfeited));
    }

    public void ExtendPlot() {
        if (Home.Outdoor == null) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_dont_have_ownership));
            return;
        }

        if (Home.Outdoor.State != PlotState.Taken || Home.Outdoor.ExpiryTime <= DateTime.UtcNow.ToEpochSeconds()) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_expired_salable_group));
            return;
        }

        // Both sides in epoch seconds: FromEpochSeconds gives the local time, which less the UTC clock was off by the
        // server's UTC offset.
        if (Home.Outdoor.ExpiryTime - DateTimeOffset.UtcNow.ToUnixTimeSeconds() > (long) TimeSpan.FromDays(30).TotalSeconds) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_not_extension_date));
            return;
        }

        UgcMapGroup.Cost extension = Home.Outdoor.Metadata.ExtensionCost;

        int costAmount = extension.Amount;
        if (EventSaleRules.PlotSale(session.FindEvent(GameEventType.UGCMapExtensionSale))?.Metadata.Data is UGCMapExtensionSale sale) {
            costAmount = EventSaleRules.PlotSaleCost(costAmount, sale.DiscountAmount);
        }

        if (!TryRemoveCost(session, extension.ItemId, costAmount)) {
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_need_extension_pay));
            return;
        }

        // Stored with the cost, as a buy (BuyPlot). A failed extension costs nothing: the cost is given back.
        PlotInfo outdoor = Home.Outdoor;
        PlotInfo? plotInfo = null;
        if (!session.TrySavePurchase(db => (plotInfo = db.ExtendPlot(outdoor, TimeSpan.FromDays(extension.Days))) != null,
                () => RefundCost(session, extension.ItemId, costAmount))) {
            plotInfo = null;
        }
        if (plotInfo == null) {
            logger.Warning("Failed to extend plot: {PlotId}, {OwnerId}", Home.Outdoor.Id, Home.Outdoor.OwnerId);
            session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            return;
        }

        session.ConditionUpdate(ConditionType.extend_house);
        // The extension is stored and paid, from whatever map the owner asked for it.
        UpdatePlotOnChannel(plotInfo);
        if (session.Field?.MapId == plotInfo.MapId) {
            session.Field.Broadcast(CubePacket.ExtendPlot());
        } else {
            session.Send(CubePacket.ExtendPlot());
        }
        SetPlot(plotInfo);
        UpdatePlotOnOtherChannels(plotInfo);
    }

    // Puts a stored change of the owner's outdoor plot (owner, name, expiry) on this channel's field of the plot's map.
    // The owner can be on any map: the field to change is the plot's.
    private void UpdatePlotOnChannel(PlotInfo plotInfo) {
        if (session.Field?.MapId == plotInfo.MapId) {
            UpdatePlotOnField(session.Field, plotInfo);
        } else if (session.FindField(plotInfo.MapId, out FieldManager? plotField)) {
            // The plots are the field thread's.
            plotField.RunOnField(() => UpdatePlotOnField(plotField, plotInfo));
        }
    }

    // The same change on the other channels, through the World server.
    private void UpdatePlotOnOtherChannels(PlotInfo plotInfo) {
        session.World.TellPlotChange(new FieldPlotRequest {
            IgnoreChannel = GameServer.GetChannel(),
            MapId = plotInfo.MapId,
            PlotNumber = plotInfo.Number,
            UpdatePlot = new FieldPlotRequest.Types.UpdatePlot(),
        });
    }

    private void UpdatePlotOnField(FieldManager field, PlotInfo plotInfo) {
        if (!field.UpdatePlotInfo(plotInfo)) {
            logger.Warning("Failed to update map plot in field: {PlotId}", plotInfo.Id);
        }
    }

    private static bool TryRemoveCost(GameSession session, int itemId, int cost) {
        switch (itemId) {
            case >= 90000001 and <= 90000003:
                // Checked and taken in one step, as the merets below.
                return session.Currency.TryTakeMeso(cost);
            case 90000004 or 90000011 or 90000015 or 90000016:
                return session.Currency.TryTakeMeret(cost);
        }
        return false;
    }

    // Gives back a cost TryRemoveCost took. Chosen here: the meret refund is a plain Meret update with a positive
    // change, so the use_merat count the charge reported stays (the refund does not take it back).
    private static void RefundCost(GameSession session, int itemId, int cost) {
        switch (itemId) {
            case >= 90000001 and <= 90000003:
                session.Currency.ChangeMeso(cost);
                return;
            case 90000004 or 90000011 or 90000015 or 90000016:
                session.Currency.ChangeMeret(cost);
                return;
        }
    }

    public void Save(GameStorage.Request db) {
        db.SaveHome(Home);
        db.SavePlotInfo(Home.Indoor);
    }

    // The concept of a plot purchase (RequestCube 2): the model house dialog (uiugcmodelhousedialog.gfx, opened by
    // UIRealEstateDialog::SendRequestCubeMode2 for a player with no plot, uirealestatedialog.cpp:404-425) sends 0, 1 or
    // 2 for its three model houses (m_concept0..2) and -1 for its empty house (m_empty), through
    // UIUGCModelHouseDialog's OnHomeConcept (uiugcmodelhousedialog.cpp:76-91). Model house c is the exported UGC map
    // c + 1 (exportedugcmap/1.xml to 3.xml), as for the same dialog's RequestHome 3 (HomeHandler.HandleWarp).
    // Chosen here: any other value is taken as -1, the empty house.
    public static string? ConceptTemplate(int concept) {
        return concept is >= 0 and <= 2 ? (concept + 1).ToString() : null;
    }

    // A bought plot's concept builds the buyer's indoor home when it has no name yet (never made), the same as the
    // dialog's RequestHome 3 path; a home that already has a name is left as it is. Nothing is placed on the outdoor
    // plot. The template's cubes are free, as for a new home made by RequestHome 3.
    // Chosen here: an unnamed indoor home that already holds cubes (built through the plot's door) is left as it is
    // too, as building the model house would delete them (SaveCubes) without returning them to storage.
    public bool InitHomeForConcept(int concept) {
        if (!string.IsNullOrEmpty(Home.Indoor.Name)) {
            return false;
        }
        using (GameStorage.Request db = session.GameStorage.Context()) {
            if (db.HasCubes(Home.Indoor.Id)) {
                return false;
            }
        }

        ExportedUgcMapMetadata? template = null;
        string? name = ConceptTemplate(concept);
        if (name != null) {
            session.MapMetadata.TryGetExportedUgc(name, out template);
        }
        return InitNewHome(session.Player.Value.Character.Name, template);
    }

    // The home, its name, the template's cubes, the storage stacks they pass through and the return of the cubes the
    // home held are stored in one transaction. False when nothing was stored: the home is as it was and still has no
    // name, so the client's model house dialog opens again, and the player is told.
    public bool InitNewHome(string characterName, ExportedUgcMapMetadata? template) {
        var mailed = new List<(long CharacterId, long MailId)>();
        bool stored = template is null ? StoreNewHome(characterName, null, mailed, out bool unknown) : BuildModelHouse(characterName, template, mailed, out unknown);
        if (!stored) {
            if (!unknown) { // told before the session's end (CommitNewHome)
                session.Send(CubePacket.Error(UgcMapError.s_ugcmap_db));
            }
            return false;
        }
        FieldManager.NotifyMailed(session, mailed);
        // A new home is at decoration level 1: the first report of interior_level (see InteriorCheckIn). The trophy
        // keeps the highest level, so a home that is created again reports nothing new.
        session.ConditionUpdate(ConditionType.interior_level, counter: TrophyReportRules.InteriorLevelCount(Home.DecorationLevel));
        // The client knows its decoration level only from 0x27 (CSceneStateGame::OnResponseCube, scenestategame.cpp:10560),
        // sent at login. A home made in this session is at level 1 here; without the packet the client keeps the login's
        // level (0 for a home never made) until the next login: its home info shows level 0 and, while feature
        // HousingLevelhurdle is on, its cube lock (MyPC::FUN_1415302e0, mypc.cpp:4445) refuses the items above that level.
        session.Send(CubePacket.DesignRankReward(Home));
        return true;
    }

    private bool BuildModelHouse(string characterName, ExportedUgcMapMetadata template, List<(long CharacterId, long MailId)> mailed, out bool unknown) {
        // The cubes go into furnishing storage one by one, each with its storage update: the bulk build bracket keeps
        // the client from printing a line per cube (see CubePacket.BulkBuild). The end goes out on every exit.
        session.Send(CubePacket.BulkBuild(true));
        try {
            return StoreNewHome(characterName, template, mailed, out unknown);
        } finally {
            session.Send(CubePacket.BulkBuild(false));
        }
    }

    private bool StoreNewHome(string characterName, ExportedUgcMapMetadata? template, List<(long CharacterId, long MailId)> mailed, out bool unknown) {
        unknown = false;
        lock (session.Item) {
            var undo = new Stack<Action>();
            undo.Push(Home.NewHomeUndo());
            bool stored = false;
            try {
                using GameStorage.Request db = session.GameStorage.Context();
                // Read committed, as SaveCubes needs it.
                db.BeginTransaction(IsolationLevel.ReadCommitted);
                Home.NewHomeDefaults(characterName);
                Home.SetArea(template?.IndoorSize[0] ?? 10);
                Home.SetHeight(template?.IndoorSize[2] ?? 4);

                CubeReturn? back = null;
                List<long> returned = [];
                stored = (template is null || StoreModelHouse(db, template, undo, mailed, out back, out returned)) &&
                         db.SaveHome(Home) && db.SavePlotInfo(Home.Indoor) && CommitNewHome(db, out unknown);
                if (stored && back != null) {
                    session.Item.Furnishing.ApplyReturn(back, returned);
                }
                return stored;
            } catch (Exception ex) {
                logger.Error(ex, "Storing the new home {PlotId} failed", Home.Indoor.Id);
                return false;
            } finally {
                if (!stored) {
                    logger.Error("New home {PlotId} with model house {Template} not stored", Home.Indoor.Id, template?.Id);
                    while (undo.TryPop(out Action? step)) {
                        step();
                    }
                }
            }
        }
    }

    // The template's cubes placed from storage in db's transaction, and the cubes the home held (an unnamed home built
    // through the plot's door) deleted from it: they go back to furnishing storage, the ones storage does not take by
    // mail (FurnishingManager.PlanReturn; back and returned for ApplyReturn once the store is kept). The client's model
    // house dialog does not say they are lost (UIUGCModelHouseDialog), and a home taken away returns its furnishings
    // (system mail 50000001). undo gets the steps that take the memory changes back.
    private bool StoreModelHouse(GameStorage.Request db, ExportedUgcMapMetadata template, Stack<Action> undo,
                                 List<(long CharacterId, long MailId)> mailed, out CubeReturn? back, out List<long> returned) {
        back = null;
        returned = [];
        FurnishingManager furnishing = session.Item.Furnishing;
        var cells = new HashSet<Vector3B>();
        List<PlotCube> planned = [];
        foreach (ExportedUgcMapMetadata.Cube cube in template.Cubes) {
            Vector3B position = template.BaseCubePosition + cube.OffsetPosition;
            if (cells.Contains(position)) {
                logger.Warning("Model house {Template}: second cube {ItemId} at position {Position} left out.", template.Id, cube.ItemId, position);
                continue;
            }
            if (!session.ItemMetadata.TryGet(cube.ItemId, out ItemMetadata? itemMetadata) || itemMetadata.Install is null || itemMetadata.Housing is null) {
                logger.Error("Failed to get item metadata for cube {cubeId}.", cube.ItemId);
                continue;
            }
            session.FunctionCubeMetadata.TryGet(itemMetadata.Install.ObjectCubeId, out FunctionCubeMetadata? functionCubeMetadata);
            if (!TryCreateInteract(db, position, functionCubeMetadata, cube.ItemId, out InteractCube? interact)) {
                return false;
            }
            cells.Add(position);
            planned.Add(new PlotCube(itemMetadata, 0) {
                Type = PlotCube.CubeType.Construction,
                Position = position,
                Rotation = cube.Rotation,
                Interact = interact,
            });
        }

        List<PlotCube> placed = [];
        if (planned.Count > 0) {
            if (db.CreateCubes(Home.Indoor, planned) is not { } created) {
                return false;
            }
            List<long> refused = [];
            var stacks = new HashSet<long>();
            foreach (PlotCube cube in created) {
                long uid = furnishing.AddCube(cube.ItemId, db, out bool newStack);
                if (uid == 0) {
                    logger.Error("Failed to add cube {cubeId} to storage.", cube.ItemId);
                    refused.Add(cube.Id);
                    continue;
                }
                undo.Push(() => furnishing.UndoBuy(uid, newStack));
                if (!furnishing.TryAddCube(uid, cube)) {
                    return false;
                }
                undo.Push(() => furnishing.UndoPlace(uid, cube.Id, created: false));
                stacks.Add(uid);
                placed.Add(cube);
            }
            // Before the return below, which writes the amounts with the returned pieces.
            if (refused.Count > 0 && !db.DeleteCubes(refused) || stacks.Count > 0 && !furnishing.SaveStacks(db, stacks)) {
                return false;
            }
        }

        CubeReturn? plan = null;
        List<long> deleted = [];
        if (db.SaveCubes(Home.Indoor, placed, session.CharacterId, mailed, cubes => {
            deleted = cubes.Select(cube => cube.Id).ToList();
            return plan = furnishing.PlanReturn(cubes, session.CharacterId);
        }) is not { } saved || saved.Count != placed.Count) {
            return false;
        }
        (back, returned) = (plan, deleted);
        return true;
    }

    // Commits a new home. When the commit throws, the name of the home's row tells whether it was kept.
    private bool CommitNewHome(GameStorage.Request db, out bool unknown) {
        bool? kept = CommitOrSettle(db, $"new home {Home.Indoor.Id}", read => read.PlotNamed(Home.Indoor.Id, GameSession.MarkLockWaitSeconds));
        unknown = kept == null;
        if (unknown) {
            session.EndUnknownStore("NewHome", CubePacket.Error(UgcMapError.s_ugcmap_db));
        }
        return kept == true;
    }

    // An interior package (item function UGCMapPackage, UIInteriorBuildDialog::OnUseItem) builds its exported map in
    // the owner's home: the cubes there go back to storage, a home smaller than the package grows to its size, and
    // each cube of the package is put into storage and placed from there at the home's base cell plus its offset
    // (UgcMapPackageRules.Origin). A cube that cannot be placed stays in storage. A package without a size keeps the
    // home's size.
    // The used package, the old cubes' return, the size, the storage stacks and the new cubes are one store: a crash or
    // a refused store leaves the package and the home as they were. Only a maid's cube and a mannequin, which take their
    // maid or items along, go back to storage before it, each in a store of its own as a pickup is.
    // Refused (package kept) when furnishing storage cannot take the home's cubes and the package's
    // (s_err_ugcmap_package_cant_use), or when the package cannot be taken or the store fails
    // (s_err_ugcmap_package_failed_to_consume_package_item); otherwise null with the number placed. Not to be called
    // under the plot's edit lock: the store takes it inside the account lock.
    public StringCode? InstallPackage(Plot plot, ExportedUgcMapMetadata package, long packageUid, out int placed) {
        placed = 0;
        if (session.Field is not { } field) {
            return StringCode.s_err_ugcmap_package_cant_use;
        }
        lock (plot.EditLock) {
            if (!StorageTakesPackage(plot, package)) {
                return StringCode.s_err_ugcmap_package_cant_use;
            }
            if (session.Item.Inventory.Get(packageUid) is not { } item || item.IsExpired()) {
                return StringCode.s_err_ugcmap_package_failed_to_consume_package_item;
            }
        }

        // Each cube that goes to storage or comes in sends its storage update: the bulk build bracket keeps the client
        // from printing a line per cube (see CubePacket.BulkBuild).
        session.Send(CubePacket.BulkBuild(true));
        try {
            lock (plot.EditLock) {
                foreach (PlotCube cube in plot.Cubes.Values.Where(ReturnsAlone).ToList()) {
                    if (!RemoveCube(plot, cube.Position, out _, null)) {
                        return StringCode.s_err_ugcmap_package_cant_use;
                    }
                    field.Broadcast(CubePacket.RemoveCube(session.Player.ObjectId, cube.Position));
                }
            }
            if (StorePackage(field, plot, package, packageUid, out placed) is { } refusal) {
                return refusal;
            }
        } finally {
            session.Send(CubePacket.BulkBuild(false));
        }

        Vector3 safe = Home.CalculateSafePosition(plot.Cubes.Values.ToList());
        foreach (FieldPlayer fieldPlayer in field.Players.Values) {
            fieldPlayer.Session.Send(PortalPacket.MoveByPortal(fieldPlayer, safe, default));
        }
        session.Item.Furnishing.SendStorageCount();
        session.Send(NoticePacket.Message(StringCode.s_ugcmap_package_automatic_creation_completed, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
        return null;
    }

    // A maid's cube and a mannequin: their maid or items go back with them (ReturnToStorage), one cube at a time.
    private static bool ReturnsAlone(PlotCube cube) => cube.Metadata.Housing?.MaidId > 0 || cube.Interact?.Metadata.FittingDoll != null;

    // Whether furnishing storage takes the plot's cubes and the package's, all of them.
    private bool StorageTakesPackage(Plot plot, ExportedUgcMapMetadata package) {
        List<UgcMapPackageRules.Stack> incoming = plot.Cubes.Values.Select(FurnishingManager.RetrievedStack).ToList();
        foreach (ExportedUgcMapMetadata.Cube cube in package.Cubes) {
            if (session.ItemMetadata.TryGet(cube.ItemId, out ItemMetadata? metadata) && metadata.Install != null && metadata.Housing != null) {
                incoming.Add(new UgcMapPackageRules.Stack(cube.ItemId, null, metadata.Housing.MaidId > 0, 1, metadata.Property.SlotMax));
            }
        }
        return session.Item.Furnishing.StorageTakes(incoming);
    }

    // InstallPackage's store; null when it is kept. The plot's edit lock and the bag lock are taken inside the store's
    // account lock and held until the plot follows the commit, or until everything is put back: an edit of a build
    // helper waits, and no other save writes the stacks in between.
    private StringCode? StorePackage(FieldManager field, Plot plot, ExportedUgcMapMetadata package, long packageUid, out int placed) {
        (long Uid, int Amount)[] take = [(packageUid, 1)];
        StringCode? refusal = null;
        List<PlotCube> old = [];
        List<PlotCube> created = [];
        List<long> sources = []; // the storage stack of each created cube
        List<int> held = [];
        bool grown = false, plotLocked = false, bagLocked = false;
        var undo = new Stack<Action>();

        void Release() {
            if (bagLocked) {
                bagLocked = false;
                Monitor.Exit(session.Item);
            }
            if (plotLocked) {
                plotLocked = false;
                Monitor.Exit(plot.EditLock);
            }
        }

        bool stored;
        try {
            stored = session.TrySavePurchase(db => {
                Monitor.Enter(plot.EditLock, ref plotLocked);
                Monitor.Enter(session.Item, ref bagLocked);
                old = plot.Cubes.Values.ToList();
                // Asked again: a build helper may have edited the plot since.
                if (old.Any(ReturnsAlone) || !StorageTakesPackage(plot, package)) {
                    refusal = StringCode.s_err_ugcmap_package_cant_use;
                    return false;
                }
                if (!session.Item.Inventory.SaveTaken(db, take)) {
                    refusal = StringCode.s_err_ugcmap_package_failed_to_consume_package_item;
                    return false;
                }
                long[] leaving = old.Select(cube => cube.Id).ToArray();
                if (db.TakenCells(plot, leaving) is not { } taken || leaving.Length > 0 && !db.DeleteCubes(leaving)) {
                    return false;
                }

                FurnishingManager furnishing = session.Item.Furnishing;
                var stacks = new HashSet<long>();
                foreach (PlotCube cube in old) {
                    long uid = furnishing.RetrieveCube(cube.Id, db, out bool newStack);
                    if (uid == 0) {
                        return false;
                    }
                    undo.Push(() => furnishing.UndoRetrieve(uid, cube, newStack));
                    stacks.Add(uid);
                }

                if (UgcMapPackageRules.Size(package) is var (area, height) && (Home.Area < area || Home.Height < height)) {
                    (byte oldArea, byte oldHeight, long oldModified) = (Home.Area, Home.Height, Home.LastModified);
                    undo.Push(() => {
                        lock (Home) {
                            Home.SetArea(oldArea);
                            Home.SetHeight(oldHeight);
                            Home.LastModified = oldModified;
                        }
                    });
                    lock (Home) {
                        Home.SetArea(Math.Max(oldArea, area));
                        Home.SetHeight(Math.Max(oldHeight, height));
                        if (!db.SaveHome(Home)) {
                            return false;
                        }
                    }
                    grown = true;
                }

                LayoutPlan plan = PlanPackage(plot, package, taken, db, stacks, undo);
                if (plan.Entries.Count > 0) {
                    var cubes = new List<PlotCube>(plan.Entries.Count);
                    foreach (LayoutPlan.Entry entry in plan.Entries) {
                        if (!TryCreateInteract(db, entry.Cube.Position, entry.Function, entry.Cube.ItemId, out InteractCube? interact)) {
                            return false;
                        }
                        cubes.Add(new PlotCube(entry.Metadata, 0, entry.Cube.Template) {
                            Type = PlotCube.CubeType.Construction,
                            Position = entry.Cube.Position,
                            Rotation = entry.Cube.Rotation,
                            ExpiryTime = entry.Check.ExpiryTime,
                            Interact = interact,
                        });
                    }
                    if (db.CreateCubes(plot, cubes) is not { } rows) {
                        return false;
                    }
                    created = rows;
                }
                for (int i = 0; i < created.Count; i++) {
                    PlotCube cube = created[i];
                    long uid = plan.Entries[i].Cube.Id;
                    if (cube.Interact?.Metadata.Nurturing is { } nurturing) {
                        cube.Interact.Nurturing = db.GetNurturing(plot.OwnerId, cube.Interact.Metadata.Id, nurturing);
                    }
                    if (!furnishing.TryAddCube(uid, cube)) {
                        return false;
                    }
                    undo.Push(() => furnishing.UndoPlace(uid, cube.Id, created: false));
                    sources.Add(uid);
                }
                if (!furnishing.SaveStacks(db, stacks)) {
                    return false;
                }
                db.AfterCommit(() => {
                    try {
                        // The bag lock was held since SaveTaken, so the package is still there.
                        session.Item.Inventory.TakeStored(take, held);
                        ShowPackage(field, plot, old, created, grown);
                    } finally {
                        Release();
                    }
                });
                return true;
            }, refused: () => refusal != null, undo: () => {
                try {
                    while (undo.TryPop(out Action? step)) {
                        step();
                    }
                } finally {
                    Release();
                }
            }, out _);
        } finally {
            Release();
        }

        placed = stored ? created.Count : 0;
        if (!stored) {
            return refusal ?? StringCode.s_err_ugcmap_package_failed_to_consume_package_item;
        }
        ShowPackageDollsAndMaids(field, plot, created, sources);
        session.Item.Inventory.UpdateHeld(held);
        return null;
    }

    // Puts the package's cubes into storage in db's transaction and plans the place of each from there. The home is
    // checked as an empty one: its cubes leave in the same transaction. A cube the place rules refuse, or one whose
    // cell another instance of the home has a row on (taken), stays in storage.
    private LayoutPlan PlanPackage(Plot plot, ExportedUgcMapMetadata package, IReadOnlySet<Vector3B> taken, GameStorage.Request db,
                                   HashSet<long> stacks, Stack<Action> undo) {
        FurnishingManager furnishing = session.Item.Furnishing;
        var plan = new LayoutPlan();
        var empty = new Plot(plot.Metadata) {
            Id = plot.Id,
            OwnerId = plot.OwnerId,
            MapId = plot.MapId,
            Number = plot.Number,
            PlotMode = plot.PlotMode,
        };
        Vector3B origin = UgcMapPackageRules.Origin(Home.Area);
        foreach (ExportedUgcMapMetadata.Cube cube in package.Cubes) {
            if (!session.ItemMetadata.TryGet(cube.ItemId, out ItemMetadata? metadata) || metadata.Install is null || metadata.Housing is null) {
                logger.Error("Package {PackageId}: no install data for cube {CubeId}.", package.Id, cube.ItemId);
                continue;
            }
            long uid = furnishing.AddCube(cube.ItemId, db, out bool newStack);
            if (uid == 0) {
                logger.Error("Package {PackageId}: cube {CubeId} not added to storage.", package.Id, cube.ItemId);
                continue;
            }
            undo.Push(() => furnishing.UndoBuy(uid, newStack));
            stacks.Add(uid);

            Vector3B position = origin + cube.OffsetPosition;
            var piece = new PlotCube(metadata, uid) { Type = PlotCube.CubeType.Default, Position = position, Rotation = cube.Rotation };
            if (!CheckPlace(piece, empty, metadata, position, cube.Rotation, false, null, false, plan, out PlaceCheck check) || !check.FromStorage) {
                continue;
            }
            if (taken.Contains(position)) {
                session.Send(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_create_on_non_empty_area, session.Player.ObjectId));
                continue;
            }
            session.FunctionCubeMetadata.TryGet(metadata.Install.ObjectCubeId, out FunctionCubeMetadata? function);
            plan.Add(new LayoutPlan.Entry(piece, metadata, check, function));
        }
        return plan;
    }

    // The plot and the field after a package's store was kept, under the plot's edit lock.
    private void ShowPackage(FieldManager field, Plot plot, List<PlotCube> old, List<PlotCube> created, bool grown) {
        foreach (PlotCube cube in old) {
            TakeOffPlot(plot, cube);
        }
        foreach (PlotCube cube in created) {
            // A mannequin's function reads its items from the database: after the store (ShowPackageDollsAndMaids).
            if (cube.Interact is { Metadata.FittingDoll: null }) {
                field.AddFieldFunctionInteract(cube, plot, announce: false);
            }
            plot.Cubes.Add(cube.Position, cube);
        }
        plot.MarkCubesChanged();

        foreach (PlotCube cube in old) {
            field.Broadcast(CubePacket.RemoveCube(session.Player.ObjectId, cube.Position));
        }
        if (grown) {
            field.Broadcast(CubePacket.UpdateHomeAreaAndHeight(Home.Area, Home.Height));
        }
        foreach (PlotCube cube in created) {
            // A mannequin's cube waits for its doll, which goes before it (FieldManager.ShowPlacedCube).
            if (cube.Interact is not { Metadata.FittingDoll: not null }) {
                field.ShowPlacedCube(cube, PlacePacket(plot, cube));
            }
        }
    }

    // The floor is always there, so a cube on it replaces one.
    private ByteWriter PlacePacket(Plot plot, PlotCube cube) => cube.Position.Z == 0
        ? CubePacket.ReplaceCube(session.Player.ObjectId, cube)
        : CubePacket.PlaceCube(session.Player.ObjectId, plot, cube);

    // The mannequins and maids of a stored package: both read or write rows in a request of their own, so they come
    // once the store is done. A cube a build helper took off in between is left out.
    private void ShowPackageDollsAndMaids(FieldManager field, Plot plot, List<PlotCube> created, List<long> sources) {
        lock (plot.EditLock) {
            for (int i = 0; i < created.Count; i++) {
                PlotCube cube = created[i];
                if (!plot.Cubes.TryGetValue(cube.Position, out PlotCube? there) || there != cube) {
                    continue;
                }
                if (cube.Interact is { Metadata.FittingDoll: not null }) {
                    field.AddFieldFunctionInteract(cube, plot, announce: false);
                    field.ShowPlacedCube(cube, PlacePacket(plot, cube));
                }
                field.AddMaid(cube, plot, announce: MoveMaidToCube(sources[i], cube, plot));
            }
        }
    }

    // The decoration score of a plot as it stands: the points of the decoration goals its cubes meet.
    public static int DecorationScore(Plot plot) {
        return InteriorPointRules.Score(plot.Cubes.Values
            .Where(plotCube => plotCube.Metadata.Housing != null)
            .GroupBy(plotCube => plotCube.Metadata.Housing!.HousingCategory)
            .ToDictionary(grouping => grouping.Key, grouping => grouping.Count()));
    }

    public void InteriorCheckIn(Plot plot) {
        if (session.Field is null) return;

        if (Home.DecorationRewardTimestamp != 0) {
            session.Send(CubePacket.InteriorCheckInError(InteriorRewardRules.CheckInError(true, false)));
            return;
        }

        int decorationScore = DecorationScore(plot);

        // The row the client shows and offers (InteriorRewardRules.RewardPoint); a score with no row gets 85, as a box
        // that cannot be made.
        UgcHousingPointRewardTable.Entry? reward = null;
        int? housingPoint = InteriorRewardRules.RewardPoint(tableMetadata.UgcHousingPointRewardTable.Entries.Keys, decorationScore);
        if (housingPoint is null || !tableMetadata.UgcHousingPointRewardTable.Entries.TryGetValue(housingPoint.Value, out reward) || reward.IndividualDropBoxId <= 0) {
            session.Send(CubePacket.InteriorCheckInError(InteriorRewardRules.CheckInError(false, false)));
            return;
        }

        ICollection<Item> items = session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, reward.IndividualDropBoxId);

        // The check-in (its time and the exp it adds) and the box's items are one store. A refused one gives nothing and
        // leaves the check-in open.
        long levelBefore = Home.DecorationLevel;
        long expBefore = Home.DecorationExp;
        Home.GainExp(decorationScore, tableMetadata.MasteryUgcHousingTable.Entries);
        Home.DecorationRewardTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        StoredGift? gift = StoredGift.Store(session, items.ToArray(), alsoSave: db => db.SaveHome(Home), undo: () => {
            Home.DecorationLevel = levelBefore;
            Home.DecorationExp = expBefore;
            Home.DecorationRewardTimestamp = 0;
        }, writeBack: db => db.SaveHome(Home));
        if (gift == null) {
            logger.Warning("Interior check-in not stored, nothing given AccountId={AccountId}", session.AccountId);
            session.Send(CubePacket.InteriorCheckInError(UgcMapError.s_ugcmap_take_interior_gift_fail_from_db));
            return;
        }
        gift.Hand();
        session.Send(CubePacket.DesignRankReward(Home));

        // interior_exp_offset (trophy 23500023) adds the decoration exp of the check-in; interior_level (trophies
        // 23500020-23500022) takes the home's decoration level and keeps the highest, so a home that is ahead of its
        // trophy catches up here. KMS2 sends them in this order after the check-in answer.
        bool gained = Home.DecorationLevel != levelBefore || Home.DecorationExp != expBefore;
        long expCounted = TrophyReportRules.InteriorExpCounted(decorationScore, gained);
        if (expCounted > 0) {
            session.ConditionUpdate(ConditionType.interior_exp_offset, counter: expCounted);
        }
        session.ConditionUpdate(ConditionType.interior_level, counter: TrophyReportRules.InteriorLevelCount(Home.DecorationLevel));
    }

    public void InteriorReward(byte rewardId) {
        tableMetadata.MasteryUgcHousingTable.Entries.TryGetValue(rewardId, out MasteryUgcHousingTable.Entry? reward);
        UgcMapError? error = InteriorRewardRules.GradeError(Home.InteriorRewardsClaimed, Home.DecorationLevel, rewardId, reward != null);
        if (error is null) {
            return;
        }
        Item? rewardItem = error == UgcMapError.s_ugcmap_ok ? session.Field?.ItemDrop.CreateItem(reward!.RewardJobItemId) : null;
        if (rewardItem == null) {
            session.Send(CubePacket.InteriorGradeRewardError(error == UgcMapError.s_ugcmap_ok ? UgcMapError.s_ugcmap_take_interior_gift_fail_from_db : error.Value));
            return;
        }

        // The claimed grade and its item are one store, as the check-in (InteriorCheckIn).
        Home.InteriorRewardsClaimed.Add(rewardId);
        StoredGift? gift = StoredGift.Store(session, [rewardItem], alsoSave: db => db.SaveHome(Home),
            undo: () => Home.InteriorRewardsClaimed.Remove(rewardId), writeBack: db => db.SaveHome(Home));
        if (gift == null) {
            logger.Warning("Interior grade {Grade} claim not stored, nothing given AccountId={AccountId}", rewardId, session.AccountId);
            session.Send(CubePacket.InteriorGradeRewardError(UgcMapError.s_ugcmap_take_interior_gift_fail_from_db));
            return;
        }
        gift.Hand();
        session.Send(CubePacket.DesignRankReward(Home));
    }

    // The row is made with the expiry of the storage item the cube is placed from (TryAddCube sets the same value), so
    // a placed cube keeps its end time even if the plot is never saved after it.
    // inTransaction: the request the row is written in (a player's place writes it with the storage row); null for
    // a row written at once.
    // source: the cube held, or a layout's cube, whose portal or notice settings are written with the row.
    private PlotCube? CreateCube(PlotInfo plot, ItemMetadata itemMetadata, FunctionCubeMetadata? functionCubeMetadata, HeldCube source, Vector3 position, float rotation, long expiryTime,
                                 GameStorage.Request? inTransaction = null) {
        var result = new PlotCube(itemMetadata, 0, source.Template) {
            Type = PlotCube.CubeType.Construction,
            Position = position,
            Rotation = rotation,
            ExpiryTime = expiryTime,
        };

        using GameStorage.Request? own = inTransaction == null ? session.GameStorage.Context() : null;
        GameStorage.Request db = inTransaction ?? own!;

        if (!TryCreateInteract(db, position, functionCubeMetadata, result.ItemId, out InteractCube? interact)) {
            return null;
        }
        if (interact is not null) {
            CopySettings(source, interact);
        }
        result.Interact = interact;

        result = db.CreateCube(plot, result);
        if (result is null) {
            logger.Error("Failed to create cube for plot {PlotNumber} at position {Position}.", plot.Number, position);
            return null;
        }

        return result;
    }

    // The interact part of a new cube (null for a cube without one), with the account's nurturing row made when it has
    // none yet; false when that row could not be made.
    private bool TryCreateInteract(GameStorage.Request db, Vector3 position, FunctionCubeMetadata? metadata, int itemId, out InteractCube? interact) {
        interact = metadata is null ? null : new InteractCube(position, metadata);
        if (interact?.Nurturing is null || interact.Metadata.Nurturing is null) {
            return true;
        }
        if (db.GetNurturing(session.AccountId, interact.Metadata.Id, interact.Metadata.Nurturing) is null &&
            db.CreateNurturing(session.AccountId, interact.Metadata.Nurturing, interact.Metadata.Id) is null) {
            logger.Error("Failed to create Nurturing for {AccountId}, ItemId {ItemId}", session.AccountId, itemId);
            return false;
        }
        return true;
    }

    // Called under the plot's edit lock. A row that cannot be deleted is kept as a stray row of the plot: the
    // instance stays current (HomeFieldManager.Outdated) and its next save deletes the row.
    private void DeleteCube(Plot plot, PlotCube cube) {
        using GameStorage.Request db = session.GameStorage.Context();
        if (db.DeleteCube(cube)) return;
        logger.Error("Failed to delete cube {CubeId} at position {Position}.", cube.Id, cube.Position);
        if (cube.Id < Constant.FurnishingBaseId) {
            plot.StrayRows.Add(cube.Id);
        }
    }

    // Turns the cube at the position and writes its rotation to its row at once, as a place or a remove writes its
    // row: a field judged outdated saves nothing at the leave, and another instance's rotation is seen by Outdated.
    // When the row cannot be written the cube is turned back and the rotation refused, so the held cube keeps its
    // row's rotation (the field stays current).
    public bool TryRotateCube(Plot plot, in Vector3B position, bool clockwise, [NotNullWhen(true)] out PlotCube? cube) {
        lock (plot.EditLock) {
            if (!plot.Cubes.TryGetValue(position, out cube)) {
                return false;
            }
            float before = cube.Rotation;
            cube.Rotate(clockwise);
            if (plot.IsPlanner || plot.Id == 0 || cube.Id >= Constant.FurnishingBaseId) {
                return true;
            }
            using GameStorage.Request db = session.GameStorage.Context();
            if (!db.SetCubeRotation(cube.Id, cube.Rotation)) {
                logger.Error("Failed to save the rotation of cube {CubeId} at position {Position}.", cube.Id, cube.Position);
                cube.Rotation = before;
                return false;
            }
            return true;
        }
    }

    // Writes the portal or notice settings of a cube to its row at once, as a rotation is; called under the plot's edit
    // lock. When the row cannot be written the cube keeps the settings and the next save of the plot writes them. True when
    // the row has them now.
    public bool StoreCubeSettings(Plot plot, PlotCube cube) {
        if (plot.IsPlanner || plot.Id == 0 || cube.Id >= Constant.FurnishingBaseId) {
            return false;
        }
        using GameStorage.Request db = session.GameStorage.Context();
        if (db.SetCubeSettings(cube)) {
            plot.UnstoredSettings.Remove(cube.Id);
            return true;
        }
        plot.UnstoredSettings.Add(cube.Id);
        logger.Error("Failed to save the settings of cube {CubeId} at position {Position}, left to the next save.", cube.Id, cube.Position);
        return false;
    }

    // Tells the map's other channels that a cube of an outdoor plot has other settings in its row: a replace of the cube
    // by itself (ChannelService.UpdateFieldPlot). Not under the plot's edit lock, as it waits for the World.
    public void TellCubeSettings(Plot plot, PlotCube cube) {
        if (plot.MapId is Constant.DefaultHomeMapId) {
            return;
        }
        session.World.TellPlotChange(new FieldPlotRequest {
            IgnoreChannel = GameServer.GetChannel(),
            MapId = plot.MapId,
            PlotNumber = plot.Number,
            UpdateBlock = new FieldPlotRequest.Types.UpdateBlock {
                BlockUid = cube.Id,
                Replace = new FieldPlotRequest.Types.UpdateBlock.Types.Replace(),
            },
        });
    }

    // Not to be called under the plot's edit lock: a cube bought here is stored under the account lock, and the store
    // takes the plot's lock inside it.
    public bool TryPlaceCube(HeldCube cube, Plot plot, ItemMetadata itemMetadata, in Vector3B position, float rotation,
                             [NotNullWhen(true)] out PlotCube? result, bool isReplace = false, GameSession? helper = null, bool byPlayer = false) {
        PlaceCheck check;
        FunctionCubeMetadata? function;
        lock (plot.EditLock) {
            if (!PlaceCube(cube, plot, itemMetadata, position, rotation, out result, isReplace, helper, byPlayer, out check, out function, out bool buy)) {
                return false;
            }
            if (!buy) {
                return result is not null;
            }
        }
        return BuyCube(cube, plot, itemMetadata, function, position, rotation, check, isReplace ? CubePacket.Edit.Replace : CubePacket.Edit.Place, out result);
    }

    // The cube's shop row with the price the running SaleHousing events leave, the price the build palette shows:
    // the first event row with the item's housing filter and the row's money type (EventSaleRules.HousingPrice),
    // the events taken by id as the client keeps them (gamerule.cpp:1988).
    private FurnishingShopTable.Entry? SalePrice(FurnishingShopTable.Entry? shopEntry, ItemMetadata? itemMetadata) {
        if (shopEntry == null || itemMetadata?.Housing == null || shopEntry.Price <= 0) {
            return shopEntry;
        }
        SaleHousingCube[] cubes = session.FindEvent(GameEventType.SaleHousing).OrderBy(gameEvent => gameEvent.Id)
            .SelectMany(gameEvent => gameEvent.Metadata.Data is SaleHousing sale ? sale.Cubes : []).ToArray();
        if (cubes.Length == 0) {
            return shopEntry;
        }
        int price = EventSaleRules.HousingPrice(new SaleHousing(cubes), itemMetadata.Housing.Filter, shopEntry.FurnishingTokenType, shopEntry.Price);
        return price == shopEntry.Price ? shopEntry : shopEntry with { Price = price };
    }

    // What CheckPlace found of a cube that may be placed: its shop row (sale price), the expiry it will take, and
    // whether it comes from its storage stack (else it is bought, or on a planner plot only shown).
    private readonly record struct PlaceCheck(FurnishingShopTable.Entry? ShopEntry, long ExpiryTime, bool FromStorage, bool Outdoor);

    // Every refusal of a place, asked before anything is charged or taken off the plot; the refusal is sent. plan: the
    // cubes a layout apply will place before this one.
    private bool CheckPlace(HeldCube cube, Plot plot, ItemMetadata itemMetadata, in Vector3B position, float rotation,
                            bool isReplace, GameSession? helper, bool byPlayer, LayoutPlan? plan, out PlaceCheck check) {
        check = default;
        // A build helper edits through the owner's manager; what the edit refuses goes to the helper.
        GameSession notify = helper ?? session;
        if (session.Field is null || itemMetadata.Install is null) return false;
        CubePacket.Edit edit = isReplace ? CubePacket.Edit.Replace : CubePacket.Edit.Place;
        void Refuse(UgcMapError error) => notify.Send(CubePacket.EditError(edit, error, notify.Player.ObjectId));

        // The client sends a whole angle in degrees, a multiple of 90 unless the cube is attached
        // (Unk_PCCubeCraft::ConfirmPlacement, cubecraft_2.cpp:991-995); a NaN or infinite angle was stored with the
        // cube and sent to everyone who enters the home. Chosen here: refused as a cube with no item info.
        if (!float.IsFinite(rotation)) {
            if (byPlayer) {
                Refuse(UgcMapError.s_ugcmap_null_cube_item_info);
            } else {
                logger.Warning("Cube {ItemId} at {Position} of plot {PlotId} not placed: its rotation {Rotation} is not finite",
                    cube.ItemId, position, plot.Number, rotation);
            }
            return false;
        }

        // The client checks these when a player confirms a placement (cubecraft_2.cpp:954-968); package installs and
        // layouts place their cubes without them. The trophies and the housing level are this manager's session's: the
        // builder's own, or for a helper the home owner's.
        tableMetadata.FurnishingShopTable.Entries.TryGetValue(cube.ItemId, out FurnishingShopTable.Entry? shopEntry);
        UgcMapError cubeLock = UgcMapError.s_ugcmap_ok;
        if (byPlayer) {
            bool hurdle = session.ServerTableMetadata.FeatureTable.IsOn(CubeEditRules.LevelHurdleFeature);
            int? categoryLevel = hurdle && helper == null && itemMetadata.Housing != null
                && tableMetadata.UgcCubeCategoryTable.RequireLevels.TryGetValue(itemMetadata.Housing.CategoryIndex, out int level) ? level : null;
            cubeLock = CubeEditRules.CubeLock(itemMetadata.Housing, shopEntry?.FurnishingTokenType, (id, grade) => session.Achievement.HasAchievement(id, grade),
                hurdle ? Home.DecorationLevel : null, categoryLevel);
        }
        if (cubeLock != UgcMapError.s_ugcmap_ok) {
            Refuse(cubeLock);
            return false;
        }
        UgcMapError emptyTemplate = byPlayer ? CubeEditRules.EmptyTemplate(itemMetadata.Mesh, cube.Template?.Id) : UgcMapError.s_ugcmap_ok;
        if (emptyTemplate != UgcMapError.s_ugcmap_ok) {
            Refuse(emptyTemplate);
            return false;
        }

        shopEntry = SalePrice(shopEntry, itemMetadata);

        switch (plot.PlotMode) {
            case PlotMode.BlueprintPlanner when itemMetadata.Housing!.IsNotAllowedInBlueprint:
                Refuse(UgcMapError.s_err_cannot_install_blueprint);
                return false;
            case PlotMode.BlueprintPlanner when itemMetadata.Housing!.HousingCategory is HousingCategory.Farming or HousingCategory.Ranching:
                Refuse(UgcMapError.s_err_cannot_install_nurturing_in_design_home);
                return false;
            case PlotMode.BlueprintPlanner when cube.ItemId is Constant.InteriorPortalCubeId:
                Refuse(UgcMapError.s_err_cannot_install_magic_portal);
                return false;
            case PlotMode.BlueprintPlanner when shopEntry is null:
                Refuse(UgcMapError.s_err_cannot_buy_limited_item_more);
                return false;
        }

        float groundHeight = 0;
        bool outdoor = plot.MapId is not Constant.DefaultHomeMapId;
        if (outdoor) {
            FieldSellableTile? groundTile = session.Field.AccelerationStructure?.FirstSellableTile(position, (x) => x.SellableGroup == plot.Number);
            if (groundTile is null) {
                Refuse(UgcMapError.s_ugcmap_cant_create_on_place);
                return false;
            }

            groundHeight = groundTile.Position.Z / Constant.BlockSize;
        }

        UgcMapError indoorCube = outdoor ? UgcMapError.s_ugcmap_ok : CubeEditRules.IndoorCube(itemMetadata.Install, position.Z);
        if (indoorCube != UgcMapError.s_ugcmap_ok) {
            Refuse(indoorCube);
            return false;
        }

        // can only place one indoor portal per plot
        if (outdoor && plot.Cubes.Values.Any(x => x.Metadata.Install is { IndoorPortal: true }) && itemMetadata.Install.IndoorPortal) {
            Refuse(UgcMapError.s_ugcmap_cant_create_on_place);
            return false;
        }

        // If the cube is not a solid cube and it's replacing ground, it's not allowed.
        if (Math.Abs(position.Z - groundHeight) < 0.1 && !CubeEditRules.StandsOnGround(itemMetadata.Install)) {
            Refuse(UgcMapError.s_ugcmap_cant_create_on_place);
            return false;
        }

        // A place on a taken cell and a replace by the cube that is there are refused as KMS2 refuses them.
        UgcMapError taken = CubeEditRules.Taken(isReplace,
            plot.Cubes.TryGetValue(position, out PlotCube? there) ? there.ItemId : plan?.ItemAt(position), cube.ItemId);
        if (taken != UgcMapError.s_ugcmap_ok) {
            Refuse(taken);
            return false;
        }
        // A put-down liftable is no cube of the plot. Two cubes on one cell: the liftable's end took both off the clients'
        // map. A layout's or package's cube goes down all the same, or it would be missing for good.
        if (byPlayer && session.Field.HasPutDownLift(position)) {
            Refuse(UgcMapError.s_ugcmap_create_on_non_empty_area);
            return false;
        }

        UgcMapError bounds = outdoor ? CubeEditRules.PlotHeight(position.Z - groundHeight, plot.Metadata.Limit.Height) : HomeBounds(position);
        if (bounds != UgcMapError.s_ugcmap_ok) {
            Refuse(bounds);
            return false;
        }

        // The group's count limits hold for a player's place only: the client counts them for its display alone
        // (CubeMapInformationService FUN_1410d27c0) and a layout or package apply checks none, so such an apply places
        // its cubes past them as the layout or package has them.
        Vector3B cell = position;
        session.FunctionCubeMetadata.TryGet(itemMetadata.Install.ObjectCubeId, out FunctionCubeMetadata? placedFunction);
        UgcMapError groupLimit = !byPlayer ? UgcMapError.s_ugcmap_ok : CubeEditRules.GroupLimit(plot.Metadata.Limit, itemMetadata, placedFunction,
            plot.Cubes.Values
                .Where(other => !(isReplace && other.Position == cell))
                .Select(other => (other.Metadata,
                    other.Metadata.Install is { } install && session.FunctionCubeMetadata.TryGet(install.ObjectCubeId, out FunctionCubeMetadata? f) ? f : null)));
        if (groupLimit != UgcMapError.s_ugcmap_ok) {
            Refuse(groupLimit);
            return false;
        }

        // The cube's storage stack, and the expiry the cube will take: the stack's, or for a cube bought here that of
        // the new item, which the purchase then keeps (AddCube joins only a stack of that expiry).
        Item? storedItem = null;
        bool fromStorage = false;
        long expiryTime = 0;
        if (!plot.IsPlanner) {
            // The client names both the storage uid and the item id: a stack of another item is not this cube's, so
            // the cube is bought as any cube not in storage (a cheap stack's uid must not place a dear item).
            storedItem = helper == null ? session.Item.Furnishing.GetCube(cube.Id) : null;
            if (storedItem != null && storedItem.Id != cube.ItemId) {
                storedItem = null;
            }
            // The design (template) of a UGC cube is the storage stack's, never the client's: a cube from storage must
            // name its stack's design and takes the stack's template, and a design is never bought. Before, the
            // client's template was placed and went back to storage on pick-up, so any design (another player's, or
            // one never paid for) could be made from a plain stack or a shop buy.
            fromStorage = storedItem != null && storedItem.Amount - (plan?.Taken.GetValueOrDefault(storedItem.Uid) ?? 0) > 0;
            if (!CubeEditRules.SameDesign(fromStorage ? storedItem : null, cube.Template)) {
                Refuse(UgcMapError.s_ugcmap_not_owned_item);
                return false;
            }
            // No field of the client's template is kept: the stack's (or none on a buy).
            cube.Template = fromStorage ? storedItem!.Template?.Clone() : null;
            if (fromStorage) {
                expiryTime = storedItem!.ExpiryTime;
            } else {
                expiryTime = session.Field.ItemDrop.CreateItem(cube.ItemId)?.ExpiryTime ?? 0;
                cube.ExpiryTime = expiryTime;
            }

            // Storage must take back the old cube of a replace (RemoveCube refuses it otherwise) and a cube bought here
            // (it goes to storage once paid). Asked before anything is charged or taken off the plot.
            bool buying = helper == null && !fromStorage && shopEntry is { Buyable: true };
            PlotCube? replaced = isReplace ? there : null;
            var incoming = new List<UgcMapPackageRules.Stack>();
            if (replaced != null) {
                incoming.Add(FurnishingManager.RetrievedStack(replaced));
            }
            if (buying) {
                if (plan != null) {
                    incoming.AddRange(plan.Bought);
                }
                incoming.Add(new UgcMapPackageRules.Stack(cube.ItemId, cube.Template?.Url, itemMetadata.Housing?.MaidId > 0, 1,
                    itemMetadata.Property.SlotMax, FurnishingManager.KeptExpiry(itemMetadata, cube.ExpiryTime)));
            }
            if (incoming.Count > 0 && !session.Item.Furnishing.StorageTakes(incoming, plan?.Taken)) {
                if (replaced != null && !session.Item.Furnishing.CanRetrieve(replaced)) {
                    Refuse(UgcMapError.s_ugcmap_cant_be_removed);
                } else {
                    // What is full is the furnishing storage, which is none of the client's 15 inventory tabs: a cube's
                    // own tab (FUN_14053e530) is the life tab, so the inventory notice named that tab. No
                    // furnishing-storage-full code was found in the client's ugcmap errors. Chosen here: the storage
                    // notice s_item_err_store_full, which takes no argument.
                    notify.Send(NoticePacket.Message(StringCode.s_item_err_store_full, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
                }
                return false;
            }

            // An owner's cube not in storage is bought below, after the old cube of a replace is taken off. Whether it
            // can be bought and paid for is asked here: a refusal after the old cube is off would leave the cell empty
            // here while the client, sent only the error, still shows the old cube.
            if (helper == null && !fromStorage) {
                if (shopEntry is null) {
                    Refuse(UgcMapError.s_err_cannot_buy_limited_item_more);
                    return false;
                }
                if (!shopEntry.Buyable) {
                    Refuse(UgcMapError.s_ugcmap_not_for_sale);
                    return false;
                }
                UgcMapError payError = session.Item.Furnishing.CanPay(shopEntry);
                if (payError != UgcMapError.s_ugcmap_ok) {
                    Refuse(payError);
                    return false;
                }
            }
        }

        // A helper's cube is paid from the budget. Asked before the old cube of a replace is taken off: a
        // refusal after that would leave the cell empty here while the clients still show the old cube.
        if (helper != null && !plot.IsPlanner) {
            if (shopEntry is not { Buyable: true }) {
                Refuse(UgcMapError.s_ugcmap_not_for_sale);
                return false;
            }
            UgcMapError budgetError;
            lock (Home) {
                budgetError = HomeBuildRules.CanCharge(Home, shopEntry.FurnishingTokenType == FurnishingCurrencyType.Meret, shopEntry.Price);
            }
            if (budgetError != UgcMapError.s_ugcmap_ok) {
                Refuse(budgetError);
                return false;
            }
        }

        check = new PlaceCheck(shopEntry, expiryTime, fromStorage, outdoor);
        return true;
    }

    // buy: nothing is placed yet (result is null), the cube is to be bought from the owner's wallet (BuyCube).
    private bool PlaceCube(HeldCube cube, Plot plot, ItemMetadata itemMetadata, in Vector3B position, float rotation,
                           out PlotCube? result, bool isReplace, GameSession? helper, bool byPlayer,
                           out PlaceCheck check, out FunctionCubeMetadata? functionCubeMetadata, out bool buy) {
        result = null;
        functionCubeMetadata = null;
        buy = false;
        GameSession notify = helper ?? session;
        // A planner takes nothing from storage, so CheckPlace does not compare the design there: it is the one of the
        // builder's own piece, as in the hand (FurnishingManager.Held). A layout's cubes bring their own.
        if (byPlayer && plot.IsPlanner) {
            cube.Template = notify.Item.Furnishing.OwnDesign(cube.Id, cube.ItemId);
        }
        if (!CheckPlace(cube, plot, itemMetadata, position, rotation, isReplace, helper, byPlayer, null, out check)) {
            return false;
        }
        (FurnishingShopTable.Entry? shopEntry, long expiryTime, bool fromStorage, _) = check;
        CubePacket.Edit edit = isReplace ? CubePacket.Edit.Replace : CubePacket.Edit.Place;
        void Refuse(UgcMapError error) => notify.Send(CubePacket.EditError(edit, error, notify.Player.ObjectId));

        // Asked before the old cube of a replace is taken off: a refusal after that would leave the cell empty here while
        // the clients still show the old cube.
        if (plot.IsPlanner) {
            if (shopEntry is null && cube.Id == 0) {
                Refuse(UgcMapError.s_ugcmap_cant_additionalbuy);
                return false;
            }
            Item? existingItem = session.Item.Furnishing.GetItem(cube.ItemId);
            int existingCubeCount = plot.Cubes.Values.Count(x => x.ItemId == cube.ItemId);
            if (shopEntry is null && (existingItem is null || existingCubeCount >= existingItem.Amount)) {
                Refuse(UgcMapError.s_err_cannot_buy_limited_item_more);
                return false;
            }
        }

        if (isReplace && plot.Cubes.ContainsKey(position) && !RemoveCube(plot, position, out _, helper)) {
            return false;
        }

        session.FunctionCubeMetadata.TryGet(itemMetadata.Install!.ObjectCubeId, out functionCubeMetadata);

        if (plot.IsPlanner) {
            result = new PlotCube(itemMetadata, FurnishingManager.NextCubeId(), cube.Template) {
                Position = position,
                Rotation = rotation,
                Type = PlotCube.CubeType.Construction,
            };

            if (functionCubeMetadata is not null) {
                result.Interact = new InteractCube(position, functionCubeMetadata);
                CopySettings(cube, result.Interact);
            }

            plot.Cubes.Add(position, result);
            plot.MarkCubesChanged();
            return true;
        }

        if (helper == null && !fromStorage) {
            buy = true;
            return true;
        }

        // The cube's source is the owner's storage stack or a helper's buy from the budget. The cube's row and the
        // stack's row (for a helper the home's row with the budget it charged) are written in one transaction, and the
        // bag follows.
        long storedUid = 0; // the storage item the cube was placed from, when it was in storage already
        lock (session.Item) {
            using GameStorage.Request db = session.GameStorage.Context();
            db.BeginTransaction();
            Action? undo = null;
            bool Fail(UgcMapError error) {
                undo?.Invoke();
                Refuse(error);
                return false;
            }

            // Another instance of the plot may have built here since this one loaded it.
            bool? free = db.CellsFree(plot, [position]);
            if (free != true) {
                return Fail(free == null ? UgcMapError.s_ugcmap_db : UgcMapError.s_ugcmap_create_on_non_empty_area);
            }
            result = CreateCube(plot, itemMetadata, functionCubeMetadata, cube, position, rotation, expiryTime, db);
            if (result is null) {
                return Fail(UgcMapError.s_ugcmap_db);
            }
            PlotCube placed = result;

            if (helper != null) {
                if (!BuyFromBudget(helper, cube, shopEntry, placed, edit, db, out undo)) {
                    undo?.Invoke();
                    return false;
                }
            } else {
                long stackUid = cube.Id;
                if (!session.Item.Furnishing.TryAddCube(stackUid, placed)) {
                    return Fail(UgcMapError.s_ugcmap_not_owned_item);
                }
                undo = () => session.Item.Furnishing.UndoPlace(stackUid, placed.Id, created: false);
                if (!session.Item.Furnishing.SaveStack(db, stackUid)) {
                    return Fail(UgcMapError.s_ugcmap_db);
                }
                storedUid = stackUid;
            }

            if (!CommitCubes(db, plot, placed.Id, true, out _)) {
                logger.Error("Cube {ItemId} of plot {PlotId} not stored; nothing placed", cube.ItemId, plot.Number);
                return Fail(UgcMapError.s_ugcmap_db);
            }
        }

        if (helper != null) {
            helper.Send(CubePacket.PurchaseCube(helper.Player.ObjectId));
            if (shopEntry!.Price > 0) {
                SendBuildBudget();
            }
        }

        plot.Cubes.Add(position, result);
        plot.MarkCubesChanged();
        return FinishPlace(plot, result, functionCubeMetadata, check.Outdoor, storedUid, Refuse);
    }

    // A cube bought here: the price, the cube's row and its new storage stack are one store, and the plot, the stack
    // and the wallet follow it together. A refused store gives the price back and places nothing.
    private bool BuyCube(HeldCube cube, Plot plot, ItemMetadata itemMetadata, FunctionCubeMetadata? function, Vector3B position, float rotation,
                         PlaceCheck check, CubePacket.Edit edit, [NotNullWhen(true)] out PlotCube? result) {
        result = null;
        void Refuse(UgcMapError error) => session.Send(CubePacket.EditError(edit, error, session.Player.ObjectId));

        // Only a cube that is for sale and paid for goes to storage. The price is taken before the store: a meso take
        // updates quests, which may store.
        FurnishingManager furnishing = session.Item.Furnishing;
        if (check.ShopEntry is not { } shopEntry) {
            Refuse(UgcMapError.s_err_cannot_buy_limited_item_more);
            return false;
        }
        if (!furnishing.PurchaseCube(shopEntry, out UgcMapError purchaseError)) {
            if (purchaseError != UgcMapError.s_ugcmap_ok) {
                Refuse(purchaseError);
            }
            return false;
        }

        UgcMapError refusal = UgcMapError.s_ugcmap_ok;
        PlotCube? placed = null;
        var undo = new Stack<Action>();
        undo.Push(() => furnishing.RefundCube(shopEntry));
        bool stored = StoreBought(plot, db => {
            // Asked again: a build helper, or another instance of the plot, may have built here since.
            bool? free = plot.Cubes.ContainsKey(position) ? false : db.CellsFree(plot, [position], current: true);
            if (free != true) {
                refusal = free == null ? UgcMapError.s_ugcmap_db : UgcMapError.s_ugcmap_create_on_non_empty_area;
                return false;
            }
            placed = CreateCube(plot, itemMetadata, function, cube, position, rotation, check.ExpiryTime, db);
            if (placed is null) {
                return false;
            }
            long itemUid = furnishing.AddCube(cube, db, out bool created);
            if (itemUid == 0) {
                logger.Error("Paid cube {ItemId} could not be added to storage, refunded", cube.ItemId);
                return false;
            }
            undo.Push(() => furnishing.UndoBuy(itemUid, created));
            if (!furnishing.TryAddCube(itemUid, placed)) {
                refusal = UgcMapError.s_ugcmap_not_owned_item;
                return false;
            }
            undo.Push(() => furnishing.UndoPlace(itemUid, placed.Id, created: false));
            return furnishing.SaveStack(db, itemUid);
        }, () => refusal == UgcMapError.s_ugcmap_create_on_non_empty_area, () => {
            plot.Cubes.Add(position, placed!);
            plot.MarkCubesChanged();
        }, undo);
        if (!stored) {
            Refuse(refusal == UgcMapError.s_ugcmap_ok ? UgcMapError.s_ugcmap_db : refusal);
            return false;
        }

        // KMS2 sends the bought notice between the storage add and the place. Only for a cube that is stored.
        session.Send(CubePacket.PurchaseCube(session.Player.ObjectId));
        furnishing.ReportPurchase(shopEntry);
        lock (plot.EditLock) {
            if (!plot.Cubes.TryGetValue(position, out PlotCube? standing) || standing != placed) {
                // Taken off again by a build helper since: nothing left to show.
                return false;
            }
            if (!FinishPlace(plot, standing, function, check.Outdoor, 0, Refuse)) {
                return false;
            }
            result = standing;
            return true;
        }
    }

    // What follows a placed cube's store, under the plot's edit lock: its function, its portal and its maid. False when
    // the cube went back to storage because its portal could not be made.
    private bool FinishPlace(Plot plot, PlotCube result, FunctionCubeMetadata? functionCubeMetadata, bool outdoor, long storedUid, Action<UgcMapError> refuse) {
        // The cube's records follow the caller's place or replace (FieldManager.ShowPlacedCube): sent now, before it, the
        // client dropped them (it has no cube of that id yet).
        if (functionCubeMetadata is not null) {
            session.Field!.AddFieldFunctionInteract(result, plot, announce: false);
        }

        if (outdoor && result.Metadata.Install is { IndoorPortal: true }) {
            FieldPortal? fieldPortal = session.Field!.SpawnFieldToHomePortal(result, plot.OwnerId);
            if (fieldPortal is null) {
                // The place is stored already: the cube goes back to storage as a pickup does (its row deleted and the
                // stack given back in one transaction). Before, its row was deleted and the stack's take kept, so the
                // cube was in neither. When that store fails too, the cube stays placed, without its portal.
                if (ReturnToStorage(plot, result)) {
                    if (result.Interact is not null) {
                        session.Field.RemoveFieldFunctionInteract(result.Interact.Id);
                    }
                    plot.Cubes.Remove(result.Position);
                    plot.MarkCubesChanged();
                    refuse(UgcMapError.s_ugcmap_not_owned_item);
                    return false;
                }
                session.Field.AddMaid(result, plot, announce: MoveMaidToCube(storedUid, result, plot));
                return true;
            }
            session.Field.Broadcast(PortalPacket.Add(fieldPortal));
        }

        session.Field!.AddMaid(result, plot, announce: MoveMaidToCube(storedUid, result, plot));
        return true;
    }

    #region Many cubes at once
    // A layout apply and a clear run on the field's thread. Before, every cube had a transaction of its own, so a full
    // home's field stood still for as long as a thousand or more commits take one after the other. The cubes are now
    // stored together in one; when that store fails, nothing of it is kept and they go one by one as before, so a
    // single bad row does not hold back the rest.

    // The cubes of a layout apply that are planned but not placed yet, as CheckPlace has to count them.
    private sealed class LayoutPlan {
        public sealed record Entry(PlotCube Cube, ItemMetadata Metadata, PlaceCheck Check, FunctionCubeMetadata? Function);

        public readonly List<Entry> Entries = [];
        public readonly Dictionary<long, int> Taken = new(); // pieces by stack uid
        public readonly HashSet<UgcMapPackageRules.Stack> Bought = []; // a slot each, however often the item is bought
        private readonly Dictionary<Vector3B, int> cells = new();

        public int? ItemAt(in Vector3B position) => cells.TryGetValue(position, out int itemId) ? itemId : null;

        public void Add(Entry entry) {
            Entries.Add(entry);
            cells[entry.Cube.Position] = entry.Cube.ItemId;
            if (entry.Check.FromStorage) {
                Taken[entry.Cube.Id] = Taken.GetValueOrDefault(entry.Cube.Id) + 1;
            } else {
                // Placed at once: its stack is left with no piece.
                Bought.Add(new UgcMapPackageRules.Stack(entry.Cube.ItemId, entry.Cube.Template?.Url, false, 0, entry.Metadata.Property.SlotMax,
                    FurnishingManager.KeptExpiry(entry.Metadata, entry.Check.ExpiryTime)));
            }
        }
    }

    // A maid moves with its cube, a home portal may still fail after the store, and a nurturing cube makes a row of its
    // own: these are placed one by one.
    private static bool PlacesTogether(ItemMetadata metadata, FunctionCubeMetadata? function) =>
        metadata.Housing?.MaidId is not > 0 && metadata.Install is { IndoorPortal: false } && function?.Nurturing is null;

    // The stack a layout's cube comes from (cube.Id, 0 when it is to be bought) and its item; null when there is none.
    private ItemMetadata? LayoutItem(PlotCube cube, HomeLayout layout, LayoutPlan? plan) {
        Item? item = session.Item.Furnishing.GetItem(cube.ItemId, cube.Template?.Url, plan?.Taken);
        cube.Id = item?.Uid ?? 0;
        if (item != null) {
            return item.Metadata;
        }
        if (session.ItemMetadata.TryGet(cube.ItemId, out ItemMetadata? metadata)) {
            return metadata;
        }
        logger.Error("Failed to get item metadata for cube {CubeId} when applying layout {LayoutId}.", cube.ItemId, layout.Id);
        return null;
    }

    // Places a layout's cubes and returns those placed, each with the layout's cube it was made from. rest: the cubes
    // still to be placed one by one.
    private List<(PlotCube Source, PlotCube Placed)> PlaceTogether(Plot plot, HomeLayout layout, out List<PlotCube> rest) {
        rest = [];
        var plan = new LayoutPlan();
        List<PlotCube>? placed = null;
        bool unknown = false, bought;
        int version;
        lock (plot.EditLock) {
            foreach (PlotCube cube in layout.Cubes) {
                if (LayoutItem(cube, layout, plan) is not { } metadata) {
                    continue;
                }
                FunctionCubeMetadata? function = null;
                if (metadata.Install != null) {
                    session.FunctionCubeMetadata.TryGet(metadata.Install.ObjectCubeId, out function);
                }
                if (!PlacesTogether(metadata, function)) {
                    rest.Add(cube);
                    continue;
                }
                if (!CheckPlace(cube, plot, metadata, cube.Position, cube.Rotation, false, null, false, plan, out PlaceCheck check)) {
                    continue;
                }
                plan.Add(new LayoutPlan.Entry(cube, metadata, check, function));
            }
            if (plan.Entries.Count == 0) {
                return [];
            }

            version = plot.CubeVersion;
            bought = plan.Entries.Any(entry => !entry.Check.FromStorage);
            if (!bought) {
                placed = StorePlaced(plot, plan, out unknown);
            }
        }
        if (bought) {
            // Paid with neither a transaction nor the plot's lock open: a meso take updates quests, which may store.
            plan.Entries.RemoveAll(entry => {
                if (entry.Check.FromStorage || session.Item.Furnishing.PurchaseCube(entry.Check.ShopEntry!, out UgcMapError error)) {
                    return false;
                }
                if (error != UgcMapError.s_ugcmap_ok) {
                    session.Send(CubePacket.EditError(CubePacket.Edit.Place, error, session.Player.ObjectId));
                }
                return true;
            });
            if (plan.Entries.Count == 0) {
                return [];
            }
            placed = BuyPlaced(plot, plan, version);
            unknown = session.StoreUnknown;
        }
        if (placed == null) {
            // Not stored together, and what was paid is given back: one by one. A store that ended unknown has answered
            // and ended the session: nothing more is placed.
            if (!unknown) {
                rest.InsertRange(0, plan.Entries.Select(entry => entry.Cube));
            } else {
                rest = [];
            }
            return [];
        }

        for (int i = 0; i < placed.Count; i++) {
            if (!plan.Entries[i].Check.FromStorage) {
                session.Send(CubePacket.PurchaseCube(session.Player.ObjectId));
                session.Item.Furnishing.ReportPurchase(plan.Entries[i].Check.ShopEntry!);
            }
        }
        lock (plot.EditLock) {
            var result = new List<(PlotCube, PlotCube)>(placed.Count);
            for (int i = 0; i < placed.Count; i++) {
                LayoutPlan.Entry entry = plan.Entries[i];
                if (!plot.Cubes.TryGetValue(placed[i].Position, out PlotCube? standing) || standing != placed[i]) {
                    continue; // taken off again by a build helper since
                }
                if (entry.Function is not null) {
                    session.Field!.AddFieldFunctionInteract(placed[i], plot, announce: false);
                }
                result.Add((entry.Cube, placed[i]));
            }
            return result;
        }
    }

    // Stores the planned cubes, all from storage, and the stacks they leave in one transaction, and puts them on the
    // plot; null when nothing was stored (bag and plot are then as before). unknown: the database did not say.
    private List<PlotCube>? StorePlaced(Plot plot, LayoutPlan plan, out bool unknown) {
        unknown = false;
        lock (session.Item) {
            var undo = new Stack<Action>();
            List<PlotCube>? placed = null;
            bool stored = false;
            try {
                using GameStorage.Request db = session.GameStorage.Context();
                db.BeginTransaction();
                placed = WritePlaced(db, plot, plan, undo, current: false);
                stored = placed != null && CommitCubes(db, plot, placed[0].Id, true, out unknown);
            } catch (Exception ex) {
                logger.Error(ex, "Storing {Count} cubes of plot {PlotId} failed", plan.Entries.Count, plot.Number);
            } finally {
                if (!stored) {
                    logger.Error("{Count} cubes of plot {PlotId} not stored together", plan.Entries.Count, plot.Number);
                    while (undo.TryPop(out Action? step)) {
                        step();
                    }
                }
            }
            if (!stored) {
                return null;
            }
            ShowPlaced(plot, placed!);
            return placed;
        }
    }

    // StorePlaced for a plan with bought cubes: their prices are in the same store. version: the plot as it was planned
    // on (Plot.CubeVersion); when it was edited since, nothing is stored. The prices are given back with a refused store.
    private List<PlotCube>? BuyPlaced(Plot plot, LayoutPlan plan, int version) {
        List<PlotCube>? placed = null;
        var undo = new Stack<Action>();
        undo.Push(() => {
            foreach (LayoutPlan.Entry entry in plan.Entries.Where(entry => !entry.Check.FromStorage)) {
                session.Item.Furnishing.RefundCube(entry.Check.ShopEntry!);
            }
        });
        bool edited = false;
        if (StoreBought(plot, db => {
            edited = plot.CubeVersion != version;
            return !edited && (placed = WritePlaced(db, plot, plan, undo, current: true)) != null;
        }, () => edited, () => ShowPlaced(plot, placed!), undo)) {
            return placed;
        }
        logger.Error("{Count} cubes of plot {PlotId} not stored together with their prices", plan.Entries.Count, plot.Number);
        return null;
    }

    private static void ShowPlaced(Plot plot, List<PlotCube> placed) {
        foreach (PlotCube cube in placed) {
            plot.Cubes.Add(cube.Position, cube);
        }
        plot.MarkCubesChanged();
    }

    // The planned cubes' rows and those of the storage stacks they leave, in db's transaction, with the pieces taken in
    // memory; null when a row was refused. undo: puts the pieces back. current: as in CellsFree.
    private List<PlotCube>? WritePlaced(GameStorage.Request db, Plot plot, LayoutPlan plan, Stack<Action> undo, bool current) {
        // With a cell taken by another instance of the plot the cubes go one by one, and only that one is refused.
        if (db.CellsFree(plot, plan.Entries.Select(entry => entry.Cube.Position).ToList(), current) != true) {
            return null;
        }
        List<PlotCube>? placed = db.CreateCubes(plot, plan.Entries.Select(entry => new PlotCube(entry.Metadata, 0, entry.Cube.Template) {
            Type = PlotCube.CubeType.Construction,
            Position = entry.Cube.Position,
            Rotation = entry.Cube.Rotation,
            ExpiryTime = entry.Check.ExpiryTime,
            Interact = LayoutInteract(entry.Cube, entry.Function),
        }).ToList());
        if (placed is null) {
            return null;
        }

        FurnishingManager furnishing = session.Item.Furnishing;
        var stacks = new HashSet<long>();
        for (int i = 0; i < placed.Count; i++) {
            PlotCube cube = placed[i];
            long uid = plan.Entries[i].Cube.Id;
            if (!plan.Entries[i].Check.FromStorage) {
                uid = furnishing.AddCube(plan.Entries[i].Cube, db, out bool created);
                if (uid == 0) {
                    return null;
                }
                undo.Push(() => furnishing.UndoBuy(uid, created));
            }
            if (!furnishing.TryAddCube(uid, cube)) {
                return null;
            }
            undo.Push(() => furnishing.UndoPlace(uid, cube.Id, created: false));
            stacks.Add(uid);
        }
        return furnishing.SaveStacks(db, stacks) ? placed : null;
    }

    // Stores cubes with their price, holding the plot's edit lock and the bag lock (StoreHolding): an edit of a build
    // helper waits until the plot follows the commit (placed), and no other save writes the stacks in between.
    private bool StoreBought(Plot plot, Func<GameStorage.Request, bool> write, Func<bool> refused, Action placed, Stack<Action> undo) {
        // Unknown: the cubes may be stored, so an outdoor plot, which its map keeps, is read again before it is saved.
        return StoreHolding(plot.EditLock, session.Item, write, refused, placed, undo,
            unknown: () => plot.Unsettled = plot.MapId is not Constant.DefaultHomeMapId);
    }

    // A purchase save (TrySavePurchase) whose write changes what two locks guard. They are taken inside the store's
    // account lock, outer first, and held until memory follows the commit (committed) or everything is put back (undo,
    // the last step first), so nobody else reads or stores a change that is not kept. write, committed and undo may
    // store nothing of their own. The caller holds neither lock.
    private bool StoreHolding(object outer, object inner, Func<GameStorage.Request, bool> write, Func<bool> refused, Action committed,
                              Stack<Action> undo, Action? unknown = null) {
        bool outerLocked = false, innerLocked = false;
        void Release() {
            if (innerLocked) {
                innerLocked = false;
                Monitor.Exit(inner);
            }
            if (outerLocked) {
                outerLocked = false;
                Monitor.Exit(outer);
            }
        }

        bool undone = false;
        void Undo() {
            undone = true;
            try {
                if (outerLocked && session.StoreUnknown) {
                    unknown?.Invoke();
                }
                while (undo.TryPop(out Action? step)) {
                    step();
                }
            } finally {
                Release();
            }
        }

        try {
            bool stored = session.TrySavePurchase(db => {
                Monitor.Enter(outer, ref outerLocked);
                Monitor.Enter(inner, ref innerLocked);
                if (!write(db)) {
                    return false;
                }
                db.AfterCommit(() => {
                    try {
                        committed();
                    } finally {
                        Release();
                    }
                });
                return true;
            }, refused, Undo, out _);
            if (!stored && !undone) {
                Undo();
            }
            return stored;
        } finally {
            Release();
        }
    }

    // Commits a store of cubes. When the commit throws, one of its cube rows tells whether the store was kept: there
    // after a place, gone after a return. unknown: the row could not be read. The caller then puts memory back as after
    // a store that failed, which may not be what the database holds: written later, the storage stacks would have their
    // pieces twice (a place that was kept) or lose them (a return that was kept). So the session stores nothing more and
    // is ended, and an outdoor plot, which its map keeps, is read again before it is saved (a home's field finds its
    // rows changed: HomeFieldManager.Outdated).
    private bool CommitCubes(GameStorage.Request db, Plot plot, long cubeId, bool placed, out bool unknown) {
        bool? kept = CommitOrSettle(db, $"cubes of plot {plot.Number}", read => read.CubeStored(cubeId, GameSession.MarkLockWaitSeconds) == placed);
        unknown = kept == null;
        if (unknown) {
            plot.Unsettled = plot.MapId is not Constant.DefaultHomeMapId;
            session.EndUnknownStore(placed ? "PlaceCubes" : "ReturnCubes",
                CubePacket.EditError(placed ? CubePacket.Edit.Place : CubePacket.Edit.Remove, UgcMapError.s_ugcmap_db, session.Player.ObjectId));
        }
        return kept == true;
    }

    // Whether db's transaction was kept: its commit, or, when that throws, what stored reads. Null when it could not
    // be read.
    private bool? CommitOrSettle(GameStorage.Request db, string what, Func<GameStorage.Request, bool> stored) {
        try {
            return db.Commit();
        } catch (Exception ex) {
            bool? kept = db.SettleCommit(() => {
                try {
                    session.MarkReadFault?.Invoke();
                    using GameStorage.Request read = session.GameStorage.Context();
                    return stored(read);
                } catch (Exception readEx) {
                    logger.Error(readEx, "Not read after a commit that threw: {What}", what);
                    return null;
                }
            });
            logger.Error(ex, "The commit of {What} threw, kept: {Kept}", what, kept);
            return kept;
        }
    }

    // Takes the cubes which picks off the plot and back into storage, as TryRemoveCube does with one; the cubes that
    // left. They are picked under the plot's lock: a build helper edits the plot on another thread.
    public IReadOnlyList<PlotCube> RemoveCubes(Plot plot, Func<PlotCube, bool> which) {
        lock (plot.EditLock) {
            List<PlotCube> cubes = plot.Cubes.Values.Where(which).ToList();
            if (plot.IsPlanner) {
                // A planner's cubes are in memory only.
                foreach (PlotCube cube in cubes) {
                    TakeOffPlot(plot, cube);
                }
                plot.MarkCubesChanged();
                return cubes;
            }

            List<PlotCube> removed = [];
            IEnumerable<PlotCube> rest = cubes;
            // A maid and a mannequin's items go back with their cube, one by one.
            List<PlotCube> together = cubes.Where(cube => cube.Metadata.Housing?.MaidId is not > 0 && cube.Interact?.Metadata.FittingDoll == null).ToList();
            if (together.Count > 1) {
                if (ReturnTogether(plot, together, out List<PlotCube> refused, out bool unknown) is { } returned) {
                    foreach (PlotCube cube in returned) {
                        TakeOffPlot(plot, cube);
                    }
                    // Once for all of them: each call copies every cube left on the plot.
                    plot.MarkCubesChanged();
                    removed.AddRange(returned);
                    foreach (PlotCube _ in refused) {
                        session.Send(CubePacket.EditError(CubePacket.Edit.Remove, UgcMapError.s_ugcmap_cant_be_removed, session.Player.ObjectId));
                    }
                    rest = cubes.Except(together);
                } else if (unknown) {
                    // The session is answered and ended (CommitCubes): nothing more is taken off.
                    rest = [];
                }
            }
            foreach (PlotCube cube in rest) {
                if (RemoveCube(plot, cube.Position, out PlotCube? off, null)) {
                    removed.Add(off);
                }
            }
            return removed;
        }
    }

    // Stores the return of these cubes to storage in one transaction: the stacks they join and the cube rows' delete.
    // refused: the cubes storage does not take. Null when nothing was stored (bag and rows as before).
    private List<PlotCube>? ReturnTogether(Plot plot, List<PlotCube> cubes, out List<PlotCube> refused, out bool unknown) {
        refused = [];
        unknown = false;
        lock (session.Item) {
            FurnishingManager furnishing = session.Item.Furnishing;
            var undo = new Stack<Action>();
            var returned = new List<PlotCube>(cubes.Count);
            bool stored = false;
            try {
                using GameStorage.Request db = session.GameStorage.Context();
                db.BeginTransaction();
                var stacks = new HashSet<long>();
                foreach (PlotCube cube in cubes) {
                    if (!furnishing.CanRetrieve(cube)) {
                        refused.Add(cube);
                        continue;
                    }
                    long uid = furnishing.RetrieveCube(cube.Id, db, out bool created);
                    if (uid == 0) {
                        return null;
                    }
                    undo.Push(() => furnishing.UndoRetrieve(uid, cube, created));
                    stacks.Add(uid);
                    returned.Add(cube);
                }
                stored = returned.Count == 0 || furnishing.SaveStacks(db, stacks) && db.DeleteCubes(returned.Select(cube => cube.Id).ToList())
                    && CommitCubes(db, plot, returned[0].Id, false, out unknown);
                return stored ? returned : null;
            } catch (Exception ex) {
                logger.Error(ex, "Return of {Count} cubes of plot {PlotId} to storage failed", cubes.Count, plot.Number);
                return null;
            } finally {
                if (!stored) {
                    logger.Error("Return of {Count} cubes of plot {PlotId} to storage not stored together", cubes.Count, plot.Number);
                    while (undo.TryPop(out Action? step)) {
                        step();
                    }
                }
            }
        }
    }
    #endregion

    // A maid item placed from storage brings its maid: the maid row moves from the item uid to the cube uid, the uid
    // the client knows the placed furnishing by. True when a maid moved (the owner's list drops the item uid here
    // and gets the cube uid when the maid is placed).
    private bool MoveMaidToCube(long storedUid, PlotCube cube, Plot plot) {
        if (storedUid == 0 || MaidRules.MaidId(cube.Metadata, plot.IsPlanner) == 0) {
            return false;
        }
        using GameStorage.Request db = session.GameStorage.Context();
        Maid? moved = db.MoveMaid(storedUid, cube.Id);
        if (moved == null) {
            return false;
        }
        session.Send(UserMaidPacket.Remove(storedUid));
        if (MaidRules.IsCrafting(moved)) {
            session.Send(MaidCraftItemPacket.Remove(storedUid)); // the craft comes back under the cube uid
        }
        return true;
    }

    // A maid cube picked up keeps its maid: the row moves from the cube uid to the storage item the cube went back
    // to, which the maid item tooltip and the owner's list look it up by.
    public bool TryRemoveCube(Plot plot, in Vector3B position, [NotNullWhen(true)] out PlotCube? cube, GameSession? helper = null) {
        lock (plot.EditLock) {
            return RemoveCube(plot, position, out cube, helper);
        }
    }

    // A cube whose return is stored leaves the plot and the field: its portal, its function and its maid. The caller
    // marks the plot's cubes changed.
    private void TakeOffPlot(Plot plot, PlotCube cube) {
        plot.Cubes.Remove(cube.Position);
        session.Field?.RemoveMaid(cube.Id);
        RemoveFromField(plot, cube);
    }

    private bool RemoveCube(Plot plot, in Vector3B position, [NotNullWhen(true)] out PlotCube? cube, GameSession? helper) {
        GameSession notify = helper ?? session;
        if (!plot.Cubes.TryGetValue(position, out cube)) {
            notify.Send(CubePacket.EditError(CubePacket.Edit.Remove, UgcMapError.s_ugcmap_no_cube_to_remove, notify.Player.ObjectId));
            return false;
        }
        // Storage must take the cube back before it leaves the plot (a cube of its own expiry may need a new slot).
        if (!plot.IsPlanner && !session.Item.Furnishing.CanRetrieve(cube)) {
            notify.Send(CubePacket.EditError(CubePacket.Edit.Remove, UgcMapError.s_ugcmap_cant_be_removed, notify.Player.ObjectId));
            cube = null;
            return false;
        }
        plot.Cubes.Remove(position);
        plot.MarkCubesChanged();

        // A mannequin and a maid leave the field first: their items and row go to the storage item below. What else
        // the cube has on the field goes after the store, so a cube that stays keeps its portal and its function.
        bool mannequin = cube.Interact?.Metadata.FittingDoll != null;
        if (mannequin) {
            session.Field?.RemoveFieldFunctionInteract(cube.Interact!.Id);
        }
        session.Field?.RemoveMaid(cube.Id);

        if (plot.IsPlanner) {
            RemoveFromField(plot, cube);
            return true;
        }

        // The doll has left the field above, so no put on can add an item once ReturnToStorage reads its rows.
        if (!ReturnToStorage(plot, cube)) {
            // The cube stays where it is: on the plot and in its row (and in storage nothing changed), a mannequin
            // with its items, which are read from their rows again.
            plot.Cubes[position] = cube;
            plot.MarkCubesChanged();
            if (mannequin) {
                // Its doll left the clients above, and they give a doll only to a cube they make: the cube is shown anew.
                session.Field?.AddFieldFunctionInteract(cube, plot, announce: false);
                session.Field?.Broadcast(CubePacket.RemoveCube(session.Player.ObjectId, cube.Position));
                session.Field?.ShowPlacedCube(cube, PlacePacket(plot, cube));
            }
            session.Field?.AddMaid(cube, plot, announce: true);
            notify.Send(CubePacket.EditError(CubePacket.Edit.Remove, UgcMapError.s_ugcmap_db, notify.Player.ObjectId));
            cube = null;
            return false;
        }
        RemoveFromField(plot, cube);
        return true;
    }

    // The portals and the function of a cube that left its plot.
    private void RemoveFromField(Plot plot, PlotCube cube) {
        session.Field?.RemoveCubePortals(cube, plot.OwnerId);
        if (cube.Interact is not null) {
            session.Field?.RemoveFieldFunctionInteract(cube.Interact.Id);
        }
    }

    // After the owner entered the map of their outdoor plot: cubes left unsettled there are read again.
    public void SettleOutdoorPlot() {
        if (GetOwnFieldPlot() is not { } plot) {
            return;
        }
        lock (plot.EditLock) {
            session.Field?.SettlePlot(plot);
        }
    }

    // After the owner entered the field of their plot: the cubes its load left off (a second row on one cell,
    // GameStorage.ToPlot) go back to storage. One that storage does not take now stays for the next entry.
    public void ReturnLeftOut() {
        if (GetOwnFieldPlot() is not { IsPlanner: false } plot) {
            return;
        }
        lock (plot.EditLock) {
            if (plot.LeftOut.Count == 0) {
                return;
            }
            foreach (PlotCube cube in plot.LeftOut.ToList()) {
                bool exists;
                using (GameStorage.Request db = session.GameStorage.Context()) {
                    exists = db.CubeExists(cube.Id);
                }
                if (!exists) {
                    plot.LeftOut.Remove(cube); // another instance of the plot gave it back, or a model house did
                    continue;
                }
                if (!session.Item.Furnishing.CanRetrieve(cube)) {
                    logger.Warning("Plot {PlotId}: storage does not take the left off cube {CubeId} (item {ItemId}) now", plot.Id, cube.Id, cube.ItemId);
                    continue;
                }
                if (ReturnToStorage(plot, cube)) {
                    plot.LeftOut.Remove(cube);
                    logger.Information("Plot {PlotId}: left off cube {CubeId} (item {ItemId}) is back in storage", plot.Id, cube.Id, cube.ItemId);
                }
            }
        }
    }

    // A placed cube goes back to the owner's storage: the storage stack it joins (or its new row), the maid it takes
    // along, the items a mannequin wears and the cube row's delete are stored in one transaction, and the bag follows.
    // Before, the cube row went at once and the stack waited for the session's next save, so a stop before it lost
    // the cube; and a mannequin's items were given back one by one before it, so a cube that stayed had lost them,
    // and one whose move failed was left on a cube that no longer exists. False when nothing was stored (the cube is
    // in the furnishing inventory and its row as before).
    private bool ReturnToStorage(Plot plot, PlotCube cube) {
        long itemUid;
        Maid? moved = null;
        // A mannequin's items go back to the plot owner. Removal always runs on the owner's housing manager (a build
        // helper's removal goes through owner.Housing), so the owner check only guards that.
        bool dressed = cube.Interact?.Metadata.FittingDoll != null && plot.OwnerId == session.AccountId;
        IReadOnlyList<Item>? worn = [];
        lock (session.Item) {
            using (GameStorage.Request db = session.GameStorage.Context()) {
                // Read committed: the mannequin's items are read after its cube's row is locked (TakeFittingDollItems).
                db.BeginTransaction(IsolationLevel.ReadCommitted);
                itemUid = session.Item.Furnishing.RetrieveCube(cube.Id, db, out bool created);
                if (itemUid == 0) {
                    // RetrieveCube kept the cube in the furnishing inventory.
                    logger.Error("Failed to deposit cube {CubeId} back into storage.", cube.Id);
                    return false;
                }
                // Before the cube row goes, which would take a maid still keyed by it.
                bool stored = session.Item.Furnishing.SaveStack(db, itemUid);
                if (stored && cube.Metadata.Housing?.MaidId is > 0) {
                    // A maid that cannot move goes with the cube row, as before.
                    moved = db.MoveMaid(cube.Id, itemUid);
                }
                if (stored && dressed) {
                    worn = db.TakeFittingDollItems(cube.Id, plot.Id, item => FittingDollHandler.OwnerOf(session, item));
                }
                stored = stored && worn != null && db.DeleteCube(cube) && CommitCubes(db, plot, cube.Id, false, out _);
                if (!stored) {
                    logger.Error("Return of cube {CubeId} to storage not stored; the cube stays placed", cube.Id);
                    session.Item.Furnishing.UndoRetrieve(itemUid, cube, created);
                    return false;
                }
            }
            FittingDollHandler.Give(session, worn!);
        }
        if (moved != null) {
            session.Send(UserMaidPacket.Add(moved));
            if (MaidRules.IsCrafting(moved)) {
                session.Send(MaidCraftItemPacket.Add(moved));
            }
        }
        return true;
    }

    #region Build budget and helpers
    // The owner whose home this session was told it may build in (ResponseCube 0x35); 0 when none.
    public long BuildOwnerId { get; private set; }

    public bool IsBuilder(long accountId) {
        lock (Home.Builders) {
            return Home.Builders.Contains(accountId);
        }
    }

    // The plot a session may place, remove, rotate and replace cubes on: its own, or the plot of the home it
    // is in when that home's owner is in the field and lists the session's account as a build helper.
    // owner is the session whose home, storage and budget the edit uses.
    public Plot? GetBuildFieldPlot(out GameSession owner) {
        owner = session;
        Plot? plot = GetOwnFieldPlot();
        if (plot != null) {
            return plot;
        }

        GameSession? host = FindHost();
        plot = host?.Housing.GetOwnFieldPlot();
        if (host == null || plot == null || plot.IsPlanner) {
            return null;
        }
        lock (host.Housing.Home.Builders) {
            if (!HomeEditRules.MayBuild(plot.OwnerId, session.AccountId, host.Housing.Home.Builders)) {
                return null;
            }
        }

        owner = host;
        return plot;
    }

    // The owner of the home this session is in, when another account's and in the field.
    private GameSession? FindHost() {
        if (session.Field is not HomeFieldManager homeField || homeField.OwnerId == session.AccountId) {
            return null;
        }
        return homeField.Players.Values.Select(player => player.Session).FirstOrDefault(other => other.AccountId == homeField.OwnerId);
    }

    private IEnumerable<GameSession> HelpersInField() {
        if (session.Field is not HomeFieldManager homeField || homeField.OwnerId != session.AccountId) {
            return [];
        }
        return homeField.Players.Values.Select(player => player.Session).Where(other => other != session && IsBuilder(other.AccountId)).ToList();
    }

    private void GrantBuild(GameSession owner) {
        Home ownerHome = owner.Housing.Home;
        BuildOwnerId = owner.AccountId;
        session.Send(CubePacket.GrantBuildPermissions(session.AccountId, owner.AccountId, ownerHome.BuildMeso, ownerHome.BuildMerat));
        // KMS2 follows 0x35 with 0x37. Without it the helper's client holds interior level 0 for the owner.
        session.Send(CubePacket.BuildOwnerLocks((short) Math.Clamp(ownerHome.DecorationLevel, 0, short.MaxValue),
            HomeBuildRules.MissingTrophies(session.ItemMetadata.HousingTrophies(), owner.Achievement.HasAchievement)));
    }

    // The client keeps the owner 0x35 named until its next login, so the server takes it back.
    private void RevokeBuild() {
        if (BuildOwnerId == 0) {
            return;
        }
        BuildOwnerId = 0;
        session.Send(CubePacket.GrantBuildPermissions(session.AccountId));
    }

    // After the session entered a field. In its own home the owner gets the helper list (0x3b) and the budget
    // (0x38: 0x35 would put the owner's client in helper mode); helpers already there are told. In a home it
    // may build in, a helper gets 0x35.
    public void EnterBuildField() {
        bool ownHome = session.Field is HomeFieldManager homeField && homeField.OwnerId == session.AccountId;
        if (!(ownHome && inOwnHome)) {
            ReturnBudget();
        }
        inOwnHome = ownHome;
        if (ownHome) {
            RevokeBuild();
            lock (Home.Builders) {
                session.Send(CubePacket.LoadBuildPermission(Home.Builders));
            }
            session.Send(CubePacket.UpdateBuildBudget(0, Home.BuildMeso, Home.BuildMerat));
            TellHelpers();
            return;
        }

        GameSession? host = FindHost();
        if (host != null && HomeBuildRules.MayGrant(host.Housing.Home.IsPlanner, host.Housing.IsBuilder(session.AccountId))) {
            GrantBuild(host);
            return;
        }
        RevokeBuild();
    }

    // Whether the field the session entered last is its own home, or a planner of it.
    private bool inOwnHome;

    // "The budget will be reset to 0 if the owner leaves the home" (s_err_ugcmap_meso_merat_balance_description, the text
    // of the client's budget window): the owner's next field entry gives what is left of it back to the wallet, also
    // the first one after a login or a channel change. What a full wallet does not take stays in the budget. Nothing is
    // sent about the budget: in another field the client shows none, and at home its owner gets it with the entry.
    private void ReturnBudget() {
        if (Home is { BuildMeso: <= 0, BuildMerat: <= 0 }) {
            return;
        }
        long meso = session.Currency.CanAddMeso(Math.Max(0, Home.BuildMeso));
        long merat = session.Currency.CanAddMeret(Math.Max(0, Home.BuildMerat));
        if (meso > 0 || merat > 0) {
            SetBuildBudget(Home.BuildMeso - meso, Home.BuildMerat - merat, tell: false);
        }
    }

    // The helpers in the owner's home get the owner and the budget (0x35), or lose them while the home is in
    // a planner mode, where a helper may not build.
    private void TellHelpers() {
        foreach (GameSession helper in HelpersInField()) {
            if (HomeBuildRules.MayGrant(Home.IsPlanner, true)) {
                helper.Housing.GrantBuild(session);
            } else {
                helper.Housing.RevokeBuild();
            }
        }
    }

    // Before the session leaves a field: the helpers in the owner's home cannot build without the owner.
    public void LeaveBuildField() {
        foreach (GameSession helper in HelpersInField()) {
            helper.Housing.RevokeBuild();
        }
    }

    private void SendBuildBudget() {
        session.Send(CubePacket.UpdateBuildBudget(0, Home.BuildMeso, Home.BuildMerat));
        TellHelpers();
    }

    // RequestCube 56.
    public void SetBuildBudget(long meso, long merat) => SetBuildBudget(meso, merat, tell: true);

    // tell: whether the client hears of the budget, or of the refusal; the wallet's packets go out either way.
    private void SetBuildBudget(long meso, long merat, bool tell) {
        if (!Home.IsHomeSetup) {
            session.Send(CubePacket.UpdateBuildBudget((byte) UgcMapError.s_ugcmap_no_home));
            return;
        }

        // A raise is held from the wallet first. The budget changes, and the wallet gets a fall, inside the purchase
        // save which stores the wallet and the home's row together: a helper cannot spend a raise before it is stored,
        // and no other save of the home writes a budget whose store failed.
        long mesoCost, meratCost, sends;
        lock (session.Item) {
            lock (Home) {
                mesoCost = meso - Home.BuildMeso;
                meratCost = merat - Home.BuildMerat;
                UgcMapError error = HomeBuildRules.CheckBudget(meso, merat, Home.BuildMeso, Home.BuildMerat,
                    session.Currency.Meso, session.Currency.Meret, Constant.MaxMeso, Constant.MaxMeret);
                if (error == UgcMapError.s_ugcmap_ok &&
                    (session.Currency.CanAddMeso(-mesoCost) != -mesoCost || session.Currency.CanAddMeret(-meratCost) != -meratCost)) {
                    error = HomeBuildRules.Refused;
                }
                // A raise of the merets is taken first, without a packet: it is the take another thread can come
                // before (a wedding hall paid by the partner); its packet goes after the meso one, as before.
                if (error == UgcMapError.s_ugcmap_ok && meratCost > 0 && !session.Currency.TryTakeMeret(meratCost, notify: false)) {
                    error = HomeBuildRules.Refused;
                }
                // The mesos can be taken on another thread too (a field's take) after the check: a raise takes them
                // in one step, and when they are gone the merets taken above go back.
                sends = session.Currency.MesoSends;
                if (error == UgcMapError.s_ugcmap_ok && mesoCost > 0 && !session.Currency.TryTakeMeso(mesoCost, notify: false)) {
                    if (meratCost > 0) {
                        session.Currency.ReturnMeret(meratCost);
                    }
                    error = HomeBuildRules.Refused;
                }
                if (error != UgcMapError.s_ugcmap_ok) {
                    if (tell) {
                        session.Send(CubePacket.UpdateBuildBudget((byte) error));
                    }
                    return;
                }

            }
        }

        (long Meso, long Meret, long GameMeret) added = default;
        bool spent = false;
        var undo = new Stack<Action>();
        undo.Push(() => {
            if (mesoCost > 0) {
                session.Currency.ReturnHeldMeso(mesoCost, sends);
            }
            if (meratCost > 0) {
                session.Currency.ReturnMeret(meratCost);
            }
        });
        // By the difference: a helper's buy may have charged the budget since the check above. A fall that is no longer
        // in it is refused.
        bool stored = StoreHolding(session.Item, Home, db => {
            spent = Home.BuildMeso + mesoCost < 0 || Home.BuildMerat + meratCost < 0;
            if (spent) {
                return false;
            }
            Home.BuildMeso += mesoCost;
            Home.BuildMerat += meratCost;
            undo.Push(() => {
                Home.BuildMeso -= mesoCost;
                Home.BuildMerat -= meratCost;
            });
            added = session.Currency.AddUnsent(Math.Max(0, -mesoCost), Math.Max(0, -meratCost), 0);
            undo.Push(() => session.Currency.TakeBackAdded(added));
            return db.SaveHome(Home) && (added == default || db.SaveCurrency(session.Player));
        }, () => spent, () => { }, undo);
        if (!stored) {
            if (!spent) {
                logger.Error("Failed to save the build budget of home {AccountId}.", session.AccountId);
            }
            if (tell) {
                session.Send(CubePacket.UpdateBuildBudget((byte) HomeBuildRules.Refused));
            }
            return;
        }

        if (mesoCost > 0) {
            session.Currency.NotifyMeso();
        }
        session.Currency.NotifyAdded(added);
        if (meratCost > 0) {
            session.Currency.NotifyMeretTaken(meratCost);
        }
        if (tell) {
            SendBuildBudget();
        }
    }

    private long FindAccountId(string name) {
        if (string.IsNullOrWhiteSpace(name)) {
            return 0;
        }
        using GameStorage.Request db = session.GameStorage.Context();
        long characterId = db.GetCharacterId(name);
        if (characterId == 0 || !session.PlayerInfo.GetOrFetch(characterId, out PlayerInfo? info)) {
            return 0;
        }
        return info.AccountId;
    }

    private GameSession? FindInField(long accountId) {
        return session.Field?.Players.Values.Select(player => player.Session).FirstOrDefault(other => other != session && other.AccountId == accountId);
    }

    // RequestCube 57: a character name; the list holds the character's account.
    public void AddBuilder(string name) {
        long targetId = Home.IsHomeSetup ? FindAccountId(name) : 0;
        lock (Home.Builders) {
            UgcMapError error = HomeBuildRules.CheckAdd(session.AccountId, targetId, Home.Builders);
            if (error != UgcMapError.s_ugcmap_ok) {
                session.Send(CubePacket.AddBuildPermission((byte) error));
                return;
            }
            Home.Builders.Add(targetId);
        }

        if (!SaveHome(() => {
            lock (Home.Builders) {
                Home.Builders.Remove(targetId);
            }
        })) {
            logger.Error("Failed to save the build helpers of home {AccountId}.", session.AccountId);
            session.Send(CubePacket.AddBuildPermission((byte) UgcMapError.s_ugcmap_db));
            return;
        }
        session.Send(CubePacket.AddBuildPermission(0, targetId));
        if (session.Field is HomeFieldManager homeField && homeField.OwnerId == session.AccountId && HomeBuildRules.MayGrant(Home.IsPlanner, true)) {
            FindInField(targetId)?.Housing.GrantBuild(session);
        }
    }

    // RequestCube 58.
    public void RemoveBuilder(string name) {
        long targetId = FindAccountId(name);
        int index;
        lock (Home.Builders) {
            UgcMapError error = HomeBuildRules.CheckRemove(targetId, Home.Builders);
            if (error != UgcMapError.s_ugcmap_ok) {
                session.Send(CubePacket.RemoveBuildPermission((byte) error));
                return;
            }
            index = Home.Builders.IndexOf(targetId);
            Home.Builders.RemoveAt(index);
        }

        if (!SaveHome(() => {
            lock (Home.Builders) {
                Home.Builders.Insert(Math.Min(index, Home.Builders.Count), targetId);
            }
        })) {
            logger.Error("Failed to save the build helpers of home {AccountId}.", session.AccountId);
            session.Send(CubePacket.RemoveBuildPermission((byte) UgcMapError.s_ugcmap_db));
            return;
        }
        session.Send(CubePacket.RemoveBuildPermission(0, targetId));
        GameSession? target = FindInField(targetId);
        if (target != null && target.Housing.BuildOwnerId == session.AccountId) {
            target.Housing.RevokeBuild();
        }
    }

    // A helper cannot use the owner's stored cubes or its own (the client's palette lists none for it), so
    // each cube it places is bought, from the home's budget, into the owner's storage and placed from there.
    // It is bought in db's transaction: the budget (the home's row), the storage stack and the cube's row are stored
    // together (before, the storage item was written at once and the charge stored just before it, apart from the
    // cube's row and the stack's take). undo takes back the memory side when the transaction is not committed.
    private bool BuyFromBudget(GameSession helper, HeldCube cube, FurnishingShopTable.Entry? shopEntry, PlotCube result, CubePacket.Edit edit,
                               GameStorage.Request db, out Action? undo) {
        undo = null;
        if (shopEntry is not { Buyable: true }) {
            helper.Send(CubePacket.EditError(edit, UgcMapError.s_ugcmap_not_for_sale, helper.Player.ObjectId));
            return false;
        }

        bool merat = shopEntry.FurnishingTokenType == FurnishingCurrencyType.Meret;
        lock (Home) {
            UgcMapError error = HomeBuildRules.Charge(Home, merat, shopEntry.Price);
            if (error != UgcMapError.s_ugcmap_ok) {
                helper.Send(CubePacket.EditError(edit, error, helper.Player.ObjectId));
                return false;
            }
        }
        void RefundBudget() {
            lock (Home) {
                HomeBuildRules.Refund(Home, merat, shopEntry.Price);
            }
        }
        undo = RefundBudget;

        long itemUid = session.Item.Furnishing.AddCube(cube, db, out bool created);
        if (itemUid == 0) {
            helper.Send(CubePacket.EditError(edit, UgcMapError.s_ugcmap_not_for_sale, helper.Player.ObjectId));
            return false;
        }
        undo = () => {
            session.Item.Furnishing.UndoBuy(itemUid, created);
            RefundBudget();
        };

        // The item is bought into the owner's storage for the place: a place that fails gives all of it back.
        if (!session.Item.Furnishing.TryAddCube(itemUid, result)) {
            helper.Send(CubePacket.EditError(edit, UgcMapError.s_ugcmap_not_owned_item, helper.Player.ObjectId));
            return false;
        }
        undo = () => {
            session.Item.Furnishing.UndoPlace(itemUid, result.Id, created: false);
            session.Item.Furnishing.UndoBuy(itemUid, created);
            RefundBudget();
        };

        bool homeStored;
        lock (Home) {
            homeStored = shopEntry.Price <= 0 || db.SaveHome(Home);
        }
        if (!session.Item.Furnishing.SaveStack(db, itemUid) || !homeStored) {
            helper.Send(CubePacket.EditError(edit, UgcMapError.s_ugcmap_db, helper.Player.ObjectId));
            return false;
        }
        return true;
    }
    #endregion

    public bool IsCoordOutsideArea(Vector3B position) => HomeBounds(position) != UgcMapError.s_ugcmap_ok;

    private UgcMapError HomeBounds(Vector3B position) {
        return Home.IsPlanner
            ? CubeEditRules.HomeBounds(position.X, position.Y, position.Z, Home.PlannerArea, Home.PlannerHeight)
            : CubeEditRules.HomeBounds(position.X, position.Y, position.Z, Home.Area, Home.Height);
    }

    // What a layout's cubes would cost now, chosen as the apply chooses them (LayoutItem, CheckPlace): each cube comes
    // from the stack of its own design while that has pieces the cubes before it left, else it is bought, if it has no
    // design and its shop row sells it. A cube that can be neither is not placed, so it is not on the bill, nor is one
    // the apply refuses for its cell: outside the layout's own area and height (the apply sets them first), on the cell
    // of a cube before it, or a cube that cannot stand there (CubeEditRules.IndoorCube).
    public bool RequestLayout(HomeLayout layout, out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) result) {
        int cubeCount = 0;
        Dictionary<FurnishingCurrencyType, long> cubeCosts = new() {
            { FurnishingCurrencyType.Meso, 0 },
            { FurnishingCurrencyType.Meret, 0 },
        };
        var taken = new Dictionary<long, int>(); // pieces by stack uid
        var cells = new HashSet<Vector3B>();
        int area = Math.Clamp((int) layout.Area, Constant.MinHomeArea, Constant.MaxHomeArea);
        int height = Math.Clamp((int) layout.Height, Constant.MinHomeHeight, Constant.MaxHomeHeight);
        // On the own outdoor plot the ground tiles decide, which only the apply reads.
        bool indoor = GetOwnFieldPlot() is not { MapId: not Constant.DefaultHomeMapId };
        var rows = new Dictionary<int, (ItemMetadata? Metadata, bool Together, FurnishingShopTable.Entry? ShopEntry)>();

        (ItemMetadata? Metadata, bool Together, FurnishingShopTable.Entry? ShopEntry) Row(int itemId) {
            if (rows.TryGetValue(itemId, out (ItemMetadata?, bool, FurnishingShopTable.Entry?) known)) {
                return known;
            }
            if (!session.ItemMetadata.TryGet(itemId, out ItemMetadata? metadata) || metadata.Install == null) {
                return rows[itemId] = (null, false, null);
            }
            session.FunctionCubeMetadata.TryGet(metadata.Install.ObjectCubeId, out FunctionCubeMetadata? function);
            tableMetadata.FurnishingShopTable.Entries.TryGetValue(itemId, out FurnishingShopTable.Entry? shopEntry);
            return rows[itemId] = (metadata, PlacesTogether(metadata, function), SalePrice(shopEntry, metadata));
        }

        // The apply places the cubes that go together first (PlaceTogether): of two on one cell, that one stands.
        foreach (PlotCube cube in layout.Cubes.OrderBy(cube => Row(cube.ItemId).Together ? 0 : 1)) {
            (ItemMetadata? metadata, _, FurnishingShopTable.Entry? shopEntry) = Row(cube.ItemId);
            if (metadata == null || !float.IsFinite(cube.Rotation) || cells.Contains(cube.Position)) {
                continue;
            }
            Vector3B cell = cube.Position;
            if (indoor && (CubeEditRules.IndoorCube(metadata.Install!, cell.Z) != UgcMapError.s_ugcmap_ok
                    || CubeEditRules.HomeBounds(cell.X, cell.Y, cell.Z, area, height) != UgcMapError.s_ugcmap_ok)) {
                continue;
            }
            Item? item = session.Item.Furnishing.GetItem(cube.ItemId, cube.Template?.Url, taken);
            if (item != null && item.Amount - taken.GetValueOrDefault(item.Uid) > 0) {
                taken[item.Uid] = taken.GetValueOrDefault(item.Uid) + 1;
                cells.Add(cell);
                continue;
            }
            if (!CubeEditRules.SameDesign(null, cube.Template) || shopEntry is not { Buyable: true }) {
                continue;
            }
            cells.Add(cell);
            cubeCosts[shopEntry.FurnishingTokenType] += Math.Max(shopEntry.Price, 0);
            cubeCount++;
        }

        // Only the money types with a cost: the client's bill opens only for a bill with entries, and a bill of none
        // is applied at once (FUN_140ee8190 sends RequestCube 0x30, FUN_140ee83f0 0x46 when it is not a preview;
        // uiugccubebilldialog.cpp:248, :297). A layout whose cubes are all in storage showed a bill of 0 meso.
        result = (cubeCosts.Where(entry => entry.Value > 0).ToDictionary(entry => entry.Key, entry => entry.Value), cubeCount);
        return true;
    }

    // The bill of a layout, sent to the player to confirm: the apply that follows takes no more than this.
    public bool ShowBill(HomeLayout layout, out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) result) {
        if (!RequestLayout(layout, out result)) {
            return false;
        }
        shownBill = (layout.Uid, result.cubeCosts);
        return true;
    }

    // Whether applying the layout now costs no more than the bill shown for it. Storage and prices can change while the
    // bill is open. With no bill shown for this layout only an apply that costs nothing passes. A bill is good for one apply.
    // A cost the wallet does not hold is refused as a whole (s_err_ugcmap_not_enough_*): before, the cubes it could pay
    // were placed and each other one was answered with its own error.
    public UgcMapError ConfirmBill(HomeLayout layout) {
        Dictionary<FurnishingCurrencyType, long>? shown = shownBill is { } bill && bill.LayoutUid == layout.Uid ? bill.Costs : null;
        shownBill = null;
        if (!RequestLayout(layout, out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) now)
            || now.cubeCosts.Any(cost => cost.Value > (shown?.GetValueOrDefault(cost.Key) ?? 0))) {
            return UgcMapError.s_ugcmap_not_for_sale; // "You cannot purchase at this time."
        }
        foreach ((FurnishingCurrencyType type, long cost) in now.cubeCosts) {
            UgcMapError payError = session.Item.Furnishing.CanPay(type, cost);
            if (payError != UgcMapError.s_ugcmap_ok) {
                return payError;
            }
        }
        return UgcMapError.s_ugcmap_ok;
    }

    // The function of a layout's cube on the plot, with a copy of the layout's portal and notice settings.
    private static InteractCube? LayoutInteract(PlotCube source, FunctionCubeMetadata? function) {
        if (function is null) {
            return null;
        }
        var interact = new InteractCube(source.Position, function);
        CopySettings(source, interact);
        return interact;
    }

    // Copies: with the layout's own, a portal or a notice changed in the home later changed the saved layout too.
    // A cube the player holds has no settings: its place keeps the new cube's own.
    private static void CopySettings(HeldCube source, InteractCube interact) {
        InteractCube? from = (source as PlotCube)?.Interact;
        if (from?.PortalSettings is { } portal) {
            interact.PortalSettings = portal.Copy();
        }
        if (from?.NoticeSettings is { } notice) {
            interact.NoticeSettings = notice.Copy();
        }
    }

    private void AnnounceLayoutCube(Plot plot, PlotCube placed) {
        session.Field!.ShowPlacedCube(placed, PlacePacket(plot, placed));
        // The client reads no notice in the replace (scenestategame.cpp:10105), so it gets it as after an edit.
        if (placed.Position.Z == 0 && placed.Interact?.NoticeSettings is { Notice.Length: > 0 }) {
            session.Field.Broadcast(HomeActionPacket.SendCubeNoticeSettings(placed));
        }
    }

    public void ApplyLayout(Plot plot, HomeLayout layout, bool isBlueprint = false) {
        if (session.Field is null) return;
        if (plot.IsPlanner) {
            Home.SetPlannerArea(layout.Area);
            Home.SetPlannerHeight(layout.Height);
        } else {
            Home.SetArea(layout.Area);
            Home.SetHeight(layout.Height);
        }

        if (plot.IsPlanner) {
            session.Field.Broadcast(CubePacket.UpdateHomeAreaAndHeight(Home.PlannerArea, Home.PlannerHeight));
        } else {
            session.Field.Broadcast(CubePacket.UpdateHomeAreaAndHeight(Home.Area, Home.Height));
        }
        if (isBlueprint && plot.IsPlanner) {
            // If it's planner, only send packets don't save properties
            session.Field.Broadcast(CubePacket.SetBackground(layout.Background));
            session.Field.Broadcast(CubePacket.SetLighting(layout.Lighting));
            session.Field.Broadcast(CubePacket.SetCamera(layout.Camera));
        } else if (isBlueprint) {
            if (session.Player.Value.Home.SetBackground(layout.Background)) {
                session.Field.Broadcast(CubePacket.SetBackground(layout.Background));
            }

            if (session.Player.Value.Home.SetLighting(layout.Lighting)) {
                session.Field.Broadcast(CubePacket.SetLighting(layout.Lighting));
            }

            if (session.Player.Value.Home.SetCamera(layout.Camera)) {
                session.Field.Broadcast(CubePacket.SetCamera(layout.Camera));
            }
        }

        // A cube not in storage is bought into it one by one, each with a storage update the client answers with a "take
        // item" line: the bulk build bracket keeps the client from printing a line per cube (see CubePacket.BulkBuild).
        // A planner plot takes no cube from storage and sends no update, so it sends no bracket. The end goes out on every exit.
        bool bracket = !plot.IsPlanner;
        if (bracket) {
            session.Send(CubePacket.BulkBuild(true));
        }
        try {
            List<PlotCube> rest = layout.Cubes.ToList();
            if (!plot.IsPlanner) {
                foreach ((_, PlotCube placed) in PlaceTogether(plot, layout, out rest)) {
                    AnnounceLayoutCube(plot, placed);
                }
            }
            foreach (PlotCube cube in rest) {
                if (LayoutItem(cube, layout, null) is { } metadata
                    && TryPlaceCube(cube, plot, metadata, cube.Position, cube.Rotation, out PlotCube? plotCube)) {
                    AnnounceLayoutCube(plot, plotCube);
                }
            }
        } finally {
            if (bracket) {
                session.Send(CubePacket.BulkBuild(false));
            }
        }

        session.Field.RespawnCubePortals(plot);

        Vector3 position = Home.CalculateSafePosition(plot.Cubes.Values.ToList());
        foreach (FieldPlayer fieldPlayer in session.Field.Players.Values) {
            fieldPlayer.Session.Send(PortalPacket.MoveByPortal(fieldPlayer, position, default));
        }

        session.Item.Furnishing.SendStorageCount();
        session.Housing.SaveHome();
        session.Field.Broadcast(NoticePacket.Message(StringCode.s_ugcmap_package_automatic_creation_completed, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
    }
}

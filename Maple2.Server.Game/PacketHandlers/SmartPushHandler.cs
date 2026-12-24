using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

// On the field thread: a push takes items, mesos and merets and gathers or adds a buff, which the field thread's
// handlers change too.
public class SmartPushHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.SmartPush;

    public override void Handle(GameSession session, IByteReader packet) {
        // The same four fields on every push; the last one only marks an extension of a running effect.
        (int smartPushId, int arg, int recipeId, bool _) = SmartPushRules.Read(packet);
        if (!session.TableMetadata.SmartPushTable.Entries.TryGetValue(smartPushId, out SmartPushMetadata? metadata)) {
            return;
        }

        switch (metadata.Type) {
            case SmartPushType.autoInteraction:
                HandleAutoInteraction(session, arg, recipeId, metadata);
                break;
            case SmartPushType.additionalEffect:
                HandleAdditionalEffect(session, arg, metadata);
                break;
            default:
                Logger.Error("Unhandled smart push type: {SmartPushType}", metadata.Type);
                break;
        }

    }

    private void HandleAutoInteraction(GameSession session, int amount, int recipeId, SmartPushMetadata metadata) {
        if (!SmartPushRules.AutoCountAllowed(amount)) {
            return;
        }

        if (!session.TableMetadata.MasteryRecipeTable.Entries.TryGetValue(recipeId, out MasteryRecipeTable.Entry? recipeMetadata)) {
            return;
        }

        // The whole request is refused before anything is taken. The client offers the push only for a recipe of the push's
        // life skill whose object or cube is near and whose level and quest the character has (smartpush.cpp:1230-1330,
        // CMasteryManager, masterymanager.cpp:139).
        if ((int) recipeMetadata.Type != metadata.Value || !GatherInReach(session, recipeMetadata)) {
            return;
        }
        MasteryError error = session.Mastery.GatherError(recipeMetadata);
        if (error != 0) {
            session.Send(MasteryPacket.Error(error));
            return;
        }

        // The recipe's count today is tested before an item is taken: a gather past the recipe's max count (a count the
        // client did not ask for, smartpush.cpp: min(items held, gathers left)) costs nothing. With items for fewer
        // gathers, that many are made.
        int gathers = session.Mastery.GathersLeft(recipeMetadata, amount);
        IReadOnlyList<(long Uid, int Amount)>? plan = null;
        while (gathers > 0 && (plan = PlanRequiredItem(session, metadata, gathers)) == null) {
            gathers--;
        }
        if (plan == null) {
            return;
        }

        // The items of all gathers are stored as taken in one save before the first one: what is gathered is stored as
        // it is picked up. Not stored, nothing is gathered.
        if (plan.Count > 0 && !session.Item.Inventory.ConsumeNow(plan)) {
            SendNotStored(session, plan);
            return;
        }
        for (int i = 0; i < gathers; i++) {
            session.Mastery.BeforeGather(recipeMetadata);
            session.Mastery.Gather(recipeMetadata, session.Player.Position, session.Player.Rotation);
        }
        session.Send(SmartPushPacket.ActivateGather(metadata.Id, gathers));
    }

    private static void SendNotStored(GameSession session, IReadOnlyList<(long Uid, int Amount)> plan) {
        if (plan.Count > 0 && session.Item.Inventory.Get(plan[0].Uid) is { } item) {
            StoredGift.SendNotStored(session, item);
        } else {
            session.Send(NoticePacket.Message(StringCode.s_common_error_unknown));
        }
    }

    // An object or a farming or breeding cube of the recipe is in reach, with the slack for position lag every reach test
    // has. The client takes an object within its row's interactionDistance (KR 155 for each gathered object) and a cube
    // within FunctionCubeDistance (125); the reach of a gather by hand (MasteryObjectInteractionDistance, 150) covers
    // the cube. The state is not tested: another player can take the object or cube during the cast.
    // The client offers a cube only in a home of the character's own account (CSmartPushAutoFunctionCubeObject::vfunc_6,
    // smartpush.cpp; the owner test, cubemapinformationservice_3.cpp:1186), so a cube of another's home does not count.
    private static bool GatherInReach(GameSession session, MasteryRecipeTable.Entry recipe) {
        if (session.Field is not { } field) {
            return false;
        }
        Vector3 position = session.Player.Position;
        float reach = session.ServerTableMetadata.ConstantsTable.MasteryObjectInteractionDistance;
        return field.EnumerateInteract().Any(interact => interact.Value.Type == InteractType.Gathering && interact.Value.Item.RecipeId == recipe.Id
                   && InteractRules.InReach(position, interact.Position, Math.Max(reach, interact.Value.InteractionDistance)))
               || field is HomeFieldManager home && home.OwnerId == session.AccountId && field.EnumerateFunctionInteract().Any(cube => cube.Value.ControlType is InteractCubeControlType.Farming or InteractCubeControlType.Breeding
                   && cube.Value.RecipeId == recipe.Id && InteractRules.InReach(position, cube.Position, reach));
    }

    private void HandleAdditionalEffect(GameSession session, int packageId, SmartPushMetadata metadata) {
        if (session.Field is null) return;

        // The price is settled before the required item is taken: a package that does not exist or
        // cannot be paid no longer costs the item.
        bool isPackage = metadata.Content is "AutoFishing" or "AutoPlayInstrument";
        AutoActionMetaData? package = null;
        if (isPackage) {
            package = FindPackage(session, metadata, packageId);
            // A package is bought only without its buff: the client re-buys when the buff has ended
            // (CSmartPushAutoFishing::vfunc_2 checks the buff is gone) and its extend box only arms that re-buy
            // (UISystemShopDialog::FUN_140fa62d0 sends nothing). A buy while held would have set the end to the new
            // package's minutes from now, shortening a longer one; a package without minutes gives nothing.
            if (package == null || package.Duration <= 0 || HoldsEventBuff(session, (int) metadata.Value)) {
                return;
            }
            if (!SmartPushRules.Affords(session.Currency.Meret, package.MeretCost)
                                || (package.MeretCost <= 0 && !SmartPushRules.Affords(session.Currency.Meso, package.MesoCost))) {
                return;
            }
        } else if (!SmartPushRules.Affords(session.Currency.Meret, metadata.MeretCost)) {
            return;
        }

        IReadOnlyList<(long Uid, int Amount)>? plan = PlanRequiredItem(session, metadata, 1);
        if (plan == null) {
            return;
        }

        // The merets are taken without a packet (another thread can take them too: a wedding hall paid by the partner),
        // and shown once the price is stored.
        long meretCost = package == null ? metadata.MeretCost : Math.Max(0, package.MeretCost);
        if (meretCost > 0 && !session.Currency.TryTakeMeret(meretCost, notify: false)) {
            return;
        }
        // A package's mesos the same way.
        long mesoCost = package != null && package.MeretCost <= 0 ? Math.Max(0, package.MesoCost) : 0;
        if (mesoCost > 0 && !session.Currency.TryTakeMeso(mesoCost, notify: false)) {
            session.Currency.ReturnMeret(meretCost);
            return;
        }

        // A package lasts its own minutes (autoactionpricepackage duration, shown by
        // CSmartPushTable::GetPackageDurationText); the effect's durationTick (3 h for 100000011) only when bought
        // without one. The client sends the package index and sets no time itself.
        int effectId = package != null ? SmartPushRules.PackageEffectId(package.Content, package.Duration, (int) metadata.Value) : (int) metadata.Value;
        int durationMs = package != null ? package.Duration * 60 * 1000 : -1;
        // Only a package is refused while its buff is held: another push starts a held buff again.
        bool heldBefore = session.Buffs.EnumerateBuffs(effectId).Count > 0;
        // A buff that is not given (no effect data, an immunity, nothing changed) costs nothing and has no notice:
        // the price comes back and no item is taken.
        if (!session.Buffs.AddBuff(session.Player, session.Player, effectId, 1, session.Field.FieldTick, durationMs: durationMs)) {
            session.Currency.ReturnMeret(meretCost);
            session.Currency.ReturnMeso(mesoCost, notify: false);
            return;
        }

        // The price and the item are stored together, as the buff begins: what it gives (an automatic catch) is stored at
        // once too. Not stored, the buff ends and the price comes back. A buff held before stays.
        if (!StorePrice(session, plan, meretCost, mesoCost)) {
            if (!heldBefore) {
                session.Buffs.Remove(effectId, session.Player.ObjectId);
            }
            SendNotStored(session, plan);
            return;
        }

        if (package != null) {
            PayPackage(session, package);
        } else if (meretCost > 0) {
            session.Currency.NotifyMeretTaken(meretCost);
        } else {
            session.Currency.ChangeMeret(-metadata.MeretCost);
        }
        session.Send(SmartPushPacket.ActivateEffect(metadata.Id, package?.Id ?? 0));
    }

    // The wallet (the price is taken from it already) and the plan's items in one purchase save; the price comes back when
    // it is refused.
    private static bool StorePrice(GameSession session, IReadOnlyList<(long Uid, int Amount)> plan, long merets, long mesos) {
        if (plan.Count == 0 && merets <= 0 && mesos <= 0) {
            return true;
        }
        bool taken = plan.Count == 0;
        var held = new List<int>();
        bool stored = session.TrySavePurchase(db => {
            if (plan.Count == 0) {
                return true;
            }
            if (!session.Item.Inventory.SaveTaken(db, plan)) {
                return false;
            }
            db.AfterCommit(() => taken = session.Item.Inventory.TakeStored(plan, held));
            return true;
        }, undo: () => {
            session.Currency.ReturnMeret(merets);
            session.Currency.ReturnMeso(mesos, notify: false);
        });
        session.Item.Inventory.UpdateHeld(held);
        if (stored && !taken) {
            // The item left the bag during the save: the stored price goes back in a save of its own.
            session.Currency.ReturnMeret(merets);
            session.Currency.ReturnMeso(mesos, notify: false);
            session.SaveRefund();
        }
        return stored && taken;
    }

    // The stacks that pay for count uses, null when the bag does not hold them. By the tag when the push names one, else by
    // the item id; a push with neither needs no item (an empty plan).
    private static IReadOnlyList<(long Uid, int Amount)>? PlanRequiredItem(GameSession session, SmartPushMetadata metadata, int count) {
        if (metadata.RequiredItem.Tag != ItemTag.None) {
            return session.Item.Inventory.PlanConsume([new IngredientInfo(metadata.RequiredItem.Tag, metadata.RequiredItem.Amount * count)]);
        }
        if (metadata.RequiredItemId != 0 && metadata.RequiredItem.Amount > 0) {
            return session.Item.Inventory.PlanItemComponents([
                new ItemComponent(metadata.RequiredItemId, -1, metadata.RequiredItem.Amount, ItemTag.None),
            ], count);
        }
        return [];
    }

    // The client's own rule: a package is bought only without a buff of the push effect's event type (auto fishing
    // type 1, auto play type 4), whichever effect of the family gave it, so an old 100000011 held also blocks.
    private static bool HoldsEventBuff(GameSession session, int pushEffectId) {
        if (!session.Field!.SkillMetadata.TryGetEffect(pushEffectId, 1, out AdditionalEffectMetadata? effect)) {
            return session.Buffs.EnumerateBuffs(pushEffectId).Count > 0;
        }
        return effect.Property.EventType != BuffEventType.None
            ? session.Buffs.HasBuff(effect.Property.EventType)
            : session.Buffs.EnumerateBuffs(pushEffectId).Count > 0;
    }

    private AutoActionMetaData? FindPackage(GameSession session, SmartPushMetadata smartPushMetadata, int packageId) {
        string content = smartPushMetadata.Content;
        switch (content) {
            case "AutoFishing":
                if (session.FindEvent(GameEventType.SaleAutoFishing).FirstOrDefault()?.Metadata.Data is SaleAutoFishing saleAutoFishing) {
                    content = saleAutoFishing.ContentType;
                }
                break;
            case "AutoPlayInstrument":
                if (session.FindEvent(GameEventType.SaleAutoPlayInstrument).FirstOrDefault()?.Metadata.Data is SaleAutoPlayInstrument saleAutoPlayInstrument) {
                    content = saleAutoPlayInstrument.ContentType;
                }
                break;
            default:
                Logger.Error("Unhandled auto action content: {Content}", content);
                return null;
        }


        if (!session.TableMetadata.AutoActionTable.Entries.TryGetValue(content, out IReadOnlyDictionary<int, AutoActionMetaData>? packages) ||
            !packages.TryGetValue(packageId, out AutoActionMetaData? found)) {
            return null;
        }
        return found;
    }

    // The caller has tested the price and taken the merets or the mesos (TryTakeMeret/TryTakeMeso without a packet).
    private static void PayPackage(GameSession session, AutoActionMetaData packageMetadata) {
        SmartPushCurrencyType currencyType;
        if (packageMetadata.MeretCost > 0) {
            currencyType = SmartPushCurrencyType.Meret;
        } else if (packageMetadata.MesoCost > 0) {
            currencyType = SmartPushCurrencyType.Meso;
        } else {
            currencyType = SmartPushCurrencyType.None;
        }

        // Check if player has enough currency
        switch (currencyType) {
            case SmartPushCurrencyType.Meret:
                session.Currency.NotifyMeretTaken(packageMetadata.MeretCost);
                break;
            case SmartPushCurrencyType.Meso:
                session.Currency.NotifyMeso();
                break;
            case SmartPushCurrencyType.None:
                break;
        }
    }
}

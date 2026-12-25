using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// What a donor gets for a donation the World counted. The World marks the row of the donated mesos
// (PendingItemKind.GuildDonation) in the transaction that raises the fund, and the store of the reward removes it: the
// reward is given once, also when the World's answer is lost or the server stops in between (GuildPrice.GiveBack then
// finds the mark). Before, a donation that counted without an answer gave the donor nothing.
public static class GuildDonation {
    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(GuildDonation));

    // The World answered that it counted the donation.
    public static void Counted(GameSession session, long mesos, int count) =>
        session.PendingItem.Set(PendingItemKind.GuildDonation, PendingItemResult.OfMesos(PendingItemKind.GuildDonation, mesos) with { ItemId = count });

    // The reward of the counted donation: exp (s_guild_ui_donate_popup: "mesos are added to your guild funds and you are
    // rewarded with experience"), the guild level's donationUserExpFactor times the guild user exp row, per donation, as
    // the check-in's checkInUserExpFactor; donateGuildCoin guild coins per donation; and each donation of the count
    // counts for guild_donate. A donor who left the guild gets it too, by the lowest guild level.
    // today: the donor's donations of today and the time of the last as the World answered them; read when it did not.
    // False when it is not stored: nothing is given, and it is tried again soon and at the next field entry.
    public static bool Reward(GameSession session, (int Count, long Time)? today = null, int tries = GuildPrice.Tries) {
        const PendingItemKind kind = PendingItemKind.GuildDonation;
        if (session.PendingItem.Get(kind) is not { Donations: > 0 and var count, ItemUid: var mesos }) {
            return true;
        }
        GuildMember? self = session.Guild.GetMember(session.CharacterId);
        if (self != null && (today ?? Stored(session)) is var (daily, time)) {
            self.DailyDonationCount = daily;
            self.DonationTime = time;
        }

        var pay = new StoredPay(session);
        Action tellExp = pay.Exp(ExpType.guildUserExp, session.Guild.Properties.DonatePlayerExpRate * count);
        Item? coin = Coin(session, (long) session.Guild.Properties.DonateCoin * count, "donation");
        Action? giveCoin = coin == null ? null : pay.Item(coin);
        bool given = false;
        bool stored = pay.Store(db => {
            given = !db.TakePendingItemResult(session.CharacterId, kind, mesos, counted: true);
            if (given) {
                return false;
            }
            db.AfterCommit(() => session.PendingItem.Set(kind, null));
            return true;
        }, undo: () => { });
        if (given) {
            // Another try gave it.
            session.PendingItem.Set(kind, null);
            return true;
        }
        if (!stored) {
            Logger.Error("Reward of {Count} guild donations of {CharacterId} not given yet", count, session.CharacterId);
            GuildPrice.GiveBackSoon(session, kind, tries - 1);
            return false;
        }

        if (self != null) {
            session.Send(GuildPacket.Donated(self));
        }
        session.ConditionUpdate(ConditionType.guild_donate, counter: count);
        tellExp();
        giveCoin?.Invoke();
        return true;
    }

    private static (int Count, long Time)? Stored(GameSession session) {
        try {
            using var db = session.GameStorage.Context();
            return db.GetGuildDonations(session.Guild.Id, session.CharacterId);
        } catch (Exception ex) {
            Logger.Error(ex, "Donations of {CharacterId} not read", session.CharacterId);
            return null;
        }
    }

    // The guild coin of a check-in or a donation, raised by the player's guild coin rate (SpecialAttribute.GuildCoin).
    public static Item? Coin(GameSession session, long amount, string source) {
        int coin = KillRate.Apply((int) Math.Min(amount, int.MaxValue), session.Player.Stats.Values[SpecialAttribute.GuildCoin].Multiplier());
        if (coin <= 0) {
            return null;
        }
        Item? guildCoin = session.Field?.ItemDrop.CreateItem(Constant.GuildCoinId, Constant.GuildCoinRarity, coin);
        if (guildCoin == null) {
            Logger.Error("Guild {Source} coin of {CharacterId} not made", source, session.CharacterId);
        }
        return guildCoin;
    }
}

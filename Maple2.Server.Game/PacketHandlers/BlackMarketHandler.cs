using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.PacketHandlers;

public class BlackMarketHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.BlackMarket;

    private enum Command : byte {
        MyListings = 1,
        Add = 2,
        Remove = 3,
        Search = 4,
        Purchase = 5,
        Preview = 8,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required WorldClient World { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        // A listing, its removal (the item back to the bag) and a purchase move an item: refused in a design lab room.
        // The page that sent one stays locked until an answer of that request's mode (OnReplyReceived), so the refusal
        // is the market's own "can't be used right now" error of that mode.
        if (command is Command.Add or Command.Remove or Command.Purchase && DesignLabRules.InLab(session)) {
            session.Send(BlackMarketPacket.Error(BlackMarketError.s_blackmarket_error_not_useable, (byte) command));
            return;
        }
        switch (command) {
            case Command.MyListings:
                HandleMyListings(session);
                break;
            case Command.Add:
                HandleAdd(session, packet);
                break;
            case Command.Remove:
                HandleRemove(session, packet);
                break;
            case Command.Search:
                HandleSearch(session, packet);
                break;
            case Command.Purchase:
                HandlePurchase(session, packet);
                break;
            case Command.Preview:
                HandlePreview(session, packet);
                break;
        }
    }

    private void HandleMyListings(GameSession session) {
        session.BlackMarket.LoadMyListings();
    }

    private void HandleAdd(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        long price = packet.ReadLong();
        int quantity = packet.ReadInt();

        session.BlackMarket.Add(itemUid, price, quantity);
    }

    private void HandleRemove(GameSession session, IByteReader packet) {
        long listingId = packet.ReadLong();

        session.BlackMarket.Remove(listingId);
    }

    private void HandleSearch(GameSession session, IByteReader packet) {
        if (CharacterLimits.RefuseMarketSearch(session, Environment.TickCount64)) {
            session.Send(BlackMarketPacket.Error(BlackMarketError.s_blackmarket_error_not_useable, 4));
            return;
        }

        int minCategoryId = packet.ReadInt();
        int maxCategoryId = packet.ReadInt();
        int minLevel = packet.ReadInt();
        int maxLevel = packet.ReadInt();
        int job = packet.ReadInt();
        int rarity = packet.ReadInt();
        int minEnchantLevel = packet.ReadInt();
        int maxEnchantLevel = packet.ReadInt();
        byte minSockets = packet.ReadByte();
        byte maxSockets = packet.ReadByte();
        string name = packet.ReadUnicodeString();
        int startPage = packet.ReadInt();
        byte sort = packet.ReadByte();
        packet.ReadByte();
        packet.ReadInt();
        packet.ReadInt();
        packet.ReadByte();
        packet.ReadByte(); // always 1? possibly the stat_option table id

        var statOptions = new List<StatOption>();
        for (int statIndex = 0; statIndex < 3; statIndex++) {
            int statId = packet.ReadInt();
            int value = packet.ReadInt();
            if (value == 0) {
                continue;
            }
            int? key = ServerStatKey(statId);
            if (key == null) {
                continue; // no key the client builds
            }
            statOptions.Add(new StatOption {
                StatId = key.Value,
                Value = value,
            });
        }

        var categories = new List<string>();
        foreach (KeyValuePair<int, string[]> entry in TableMetadata.BlackMarketTable.Entries) {
            if (entry.Key >= minCategoryId && entry.Key <= maxCategoryId) {
                categories.AddRange(entry.Value);
            }
        }

        BlackMarketResponse response;
        try {
            response = World.BlackMarket(new BlackMarketRequest {
                Search = new BlackMarketRequest.Types.Search {
                    Categories = {
                        categories,
                    },
                    JobFlag = job,
                    MinEnchantLevel = minEnchantLevel,
                    MaxEnchantLevel = maxEnchantLevel,
                    MinLevel = minLevel,
                    MaxLevel = maxLevel,
                    MinSocketCount = minSockets,
                    MaxSocketCount = maxSockets,
                    Name = name,
                    Rarity = rarity,
                    StartPage = startPage,
                    SortBy = sort,
                    StatOptions = {
                        statOptions,
                    },
                },
            });
        } catch (RpcException ex) {
            Logger.Warning("Black market search of {CharacterId}: the World server did not answer: {Status}", session.CharacterId, ex.StatusCode);
            session.Send(BlackMarketPacket.Error(BlackMarketError.s_blackmarket_error_not_useable, 4));
            return;
        }

        var error = (BlackMarketError) response.Error;
        if (error != BlackMarketError.none) {
            session.Send(BlackMarketPacket.Error(error, 4));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        List<BlackMarketListing> listings = db.GetBlackMarketListings(response.Search.ListingIds.ToArray()).ToList();
        session.Send(BlackMarketPacket.Search(listings));
    }

    private void HandlePurchase(GameSession session, IByteReader packet) {
        long listingId = packet.ReadLong();
        int amount = packet.ReadInt();

        session.BlackMarket.Purchase(listingId, amount);
    }

    private void HandlePreview(GameSession session, IByteReader packet) {
        int itemId = packet.ReadInt();
        int rarity = packet.ReadInt();

        session.BlackMarket.Preview(itemId, rarity);
    }

    // The client's search key (BlackMarketStatKey) with a basic stat's client id (blackmarkettable.xml names it:
    // <stat name="bap">) mapped to the server's; a special stat's id is the server's already. Null for a key the
    // client does not build.
    public static int? ServerStatKey(int key) {
        BlackMarketStatKey? stat = BlackMarketStatKey.Decode(key);
        if (stat == null) {
            return null;
        }
        if (stat.Value.Special) {
            return key;
        }
        if (!BasicAttributeIds.TryServerStat(stat.Value.Stat, out BasicAttribute type)) {
            return null; // no stat of the client's table
        }
        return (stat.Value with { Stat = (int) type }).Key;
    }
}

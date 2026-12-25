using System;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Microsoft.Extensions.Caching.Memory;
using NUnit.Framework;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// A move to a game server hands the target its summoned pet and the pet attack flag (MigrateOut's token, read back by
// the target's MigrateIn): the target summons the pet again and its login tells the client the player's own flag.
public class MigrationPetCarryTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Guid Machine = Guid.NewGuid();

    private sealed class FakeChannel : ChannelClient {
        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) => new();

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                System.Threading.Tasks.Task.FromResult(new PlayerUpdateResponse()),
                System.Threading.Tasks.Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }
    }

    private static void Set(object target, string name, object value) {
        for (Type? type = target.GetType(); type != null; type = type.BaseType) {
            FieldInfo? field = type.GetField(name, Any | BindingFlags.DeclaredOnly);
            if (field != null) {
                field.SetValue(target, value);
                return;
            }
        }
        throw new MissingFieldException(target.GetType().Name, name);
    }

    private static WorldService Service() {
        var channels = new ChannelClientLookup();
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object channel = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), 2, false, new IPEndPoint(IPAddress.Loopback, 0), new FakeChannel(), null, (ushort) 0, 0], null)!;
        ((System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!)[2] = channel;

        var lookup = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        // The character's record, offline: no database behind the lookup.
        var players = new ConcurrentDictionary<long, PlayerInfo>();
        players[11] = new PlayerInfo(new CharacterInfo(1, 11, "player", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []);
        Set(lookup, "cache", players);
        Set(lookup, "channels", channels);
        Set(lookup, "logger", new LoggerConfiguration().CreateLogger());

        var service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        Set(service, "channelClients", channels);
        Set(service, "fieldWarLookup", new FieldWarLookup(channels, null!));
        Set(service, "playerLookup", lookup);
        var worldServer = (Maple2.Server.World.WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(Maple2.Server.World.WorldServer));
        GC.SuppressFinalize(worldServer);
        Set(worldServer, "<Migrations>k__BackingField",
            new Maple2.Server.Core.Helpers.MigrationTracker(Maple2.Server.World.WorldServer.MigrationLifetime));
        Set(service, "worldServer", worldServer);
        Set(service, "tokenCache", new MemoryCache(new MemoryCacheOptions()));
        Set(service, "logger", new LoggerConfiguration().CreateLogger());
        return service;
    }

    // The entry is noted until its login is written: a login of the account in between finds no session on any channel.
    [Test]
    public void GameMove_IsNotedAsArriving_UntilTheLoginIsWritten() {
        WorldService service = Service();
        var migrations = ((Maple2.Server.World.WorldServer) typeof(WorldService).GetField("worldServer", Any)!.GetValue(service)!).Migrations;
        ulong token = service.MigrateOut(new MigrateOutRequest {
            AccountId = 1,
            CharacterId = 11,
            MachineId = Machine.ToString(),
            Server = Maple2.Server.World.Service.Server.Game,
            Channel = 2,
        }, null!).Result.Token;
        Assert.That(migrations.IsArriving(11, DateTime.UtcNow), Is.False);

        service.MigrateIn(new MigrateInRequest { AccountId = 1, Token = token, MachineId = Machine.ToString() }, null!);
        Assert.That(migrations.IsArriving(11, DateTime.UtcNow), Is.True);

        service.UpdatePlayer(new PlayerUpdateRequest { AccountId = 1, CharacterId = 11, Channel = 2 }, null!);
        Assert.That(migrations.IsArriving(11, DateTime.UtcNow), Is.False);
    }

    // The arrival is noted at the channel that asks, the instanced one (0) too: noted at the move's own channel, the
    // login written there did not end it.
    [Test]
    public void AnArrivalOnTheInstancedChannel_EndsWithItsLogin() {
        WorldService service = Service();
        var migrations = ((Maple2.Server.World.WorldServer) typeof(WorldService).GetField("worldServer", Any)!.GetValue(service)!).Migrations;
        ulong token = service.MigrateOut(new MigrateOutRequest {
            AccountId = 1,
            CharacterId = 11,
            MachineId = Machine.ToString(),
            Server = Maple2.Server.World.Service.Server.Game,
            Channel = 2,
        }, null!).Result.Token;

        service.MigrateIn(new MigrateInRequest { AccountId = 1, Token = token, MachineId = Machine.ToString(), Channel = 0 }, null!);
        Assert.That(migrations.IsArriving(11, DateTime.UtcNow), Is.True);

        service.UpdatePlayer(new PlayerUpdateRequest { AccountId = 1, CharacterId = 11, Channel = 0 }, null!);
        Assert.That(migrations.IsArriving(11, DateTime.UtcNow), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void GameMove_HandsTheTargetThePetAndItsAttackFlag(bool attackOff) {
        WorldService service = Service();
        ulong token = service.MigrateOut(new MigrateOutRequest {
            AccountId = 1,
            CharacterId = 11,
            MachineId = Machine.ToString(),
            Server = Maple2.Server.World.Service.Server.Game,
            Channel = 2,
            ExactChannel = true,
            PetUid = 77,
            PetAttackOff = attackOff,
        }, null!).Result.Token;

        MigrateInResponse entered = service.MigrateIn(new MigrateInRequest {
            AccountId = 1,
            Token = token,
            MachineId = Machine.ToString(),
        }, null!).Result;

        Assert.Multiple(() => {
            Assert.That(entered.Channel, Is.EqualTo(2));
            Assert.That(entered.PetUid, Is.EqualTo(77));
            Assert.That(entered.PetAttackOff, Is.EqualTo(attackOff));
        });
    }

    // A channel change whose client keeps its field: the target gets the word, the map, the spot and the facing. Every
    // other move carries no word.
    [TestCase(true)]
    [TestCase(false)]
    public void GameMove_HandsTheTargetTheKeptField(bool kept) {
        WorldService service = Service();
        var request = new MigrateOutRequest {
            AccountId = 1,
            CharacterId = 11,
            MachineId = Machine.ToString(),
            Server = Maple2.Server.World.Service.Server.Game,
            Channel = 2,
            ExactChannel = true,
        };
        if (kept) {
            (request.MapId, request.PositionX, request.PositionY, request.PositionZ) = (2000062, 150, -300, 75);
            (request.KeptField, request.KeptRotation) = (true, 90);
        }
        ulong token = service.MigrateOut(request, null!).Result.Token;

        MigrateInResponse entered = service.MigrateIn(new MigrateInRequest {
            AccountId = 1,
            Token = token,
            MachineId = Machine.ToString(),
        }, null!).Result;

        Assert.Multiple(() => {
            Assert.That(entered.KeptField, Is.EqualTo(kept));
            Assert.That(entered.KeptRotation, Is.EqualTo(kept ? 90 : 0));
            Assert.That(entered.MapId, Is.EqualTo(kept ? 2000062 : 0));
            Assert.That((entered.PositionX, entered.PositionY, entered.PositionZ), Is.EqualTo(kept ? (150f, -300f, 75f) : (0f, 0f, 0f)));
        });
    }

    // Only a client in the character select shows a notice (CSceneStateMulti::OnNotice): the game server is told
    // whether the entry is one, for the words of a refusal.
    [TestCase(true)]
    [TestCase(false)]
    public void TheTargetIsTold_WhetherTheEntryIsACharacterSelect(bool select) {
        WorldService service = Service();
        ulong token = service.MigrateOut(new MigrateOutRequest {
            AccountId = 1,
            CharacterId = 11,
            MachineId = Machine.ToString(),
            Server = Maple2.Server.World.Service.Server.Game,
            Channel = 2,
            EndsEarlier = select,
        }, null!).Result.Token;

        MigrateInResponse entered = service.MigrateIn(new MigrateInRequest { AccountId = 1, Token = token, MachineId = Machine.ToString() }, null!).Result;

        Assert.That(entered.CharacterSelect, Is.EqualTo(select));
    }
}

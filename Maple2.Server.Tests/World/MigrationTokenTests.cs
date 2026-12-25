using System;
using Grpc.Core;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Microsoft.Extensions.Caching.Memory;

namespace Maple2.Server.Tests.World;

// A character select ends the account's earlier tokens: only the move of its newest login is live. Before, every
// token stayed valid until it was used or expired: a token left unused (a character picked by another login of the
// account before the first one arrived, the client closed on the way) still let a second game session of the
// account in next to the first one. A move of a game session ends none: two moves of one session can overlap, and
// the client goes with either; the entry with one ends the other. A login of the account (EndTokens) ends them all.
public class MigrationTokenTests {
    private static readonly Guid Machine = Guid.NewGuid();

    private sealed class Clock : Microsoft.Extensions.Internal.ISystemClock {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static WorldService World(Clock? clock = null) {
        return new WorldService(new MemoryCache(new MemoryCacheOptions { Clock = clock }), null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, null!, new FieldWarLookup(new ChannelClientLookup(), null!), null!, null!, null!);
    }

    private static ulong Out(WorldService world, long accountId, long characterId, bool select = true) {
        return world.MigrateOut(new MigrateOutRequest {
            AccountId = accountId,
            CharacterId = characterId,
            MachineId = Machine.ToString(),
            Server = Maple2.Server.World.Service.Server.Login,
            EndsEarlier = select,
        }, null!).Result.Token;
    }

    private static MigrateInResponse In(WorldService world, long accountId, ulong token) {
        return world.MigrateIn(new MigrateInRequest {
            AccountId = accountId,
            Token = token,
            MachineId = Machine.ToString(),
        }, null!).Result;
    }

    [Test]
    public void ASelect_EndsTheAccountsEarlierTokens() {
        WorldService world = World();
        ulong first = Out(world, 1, 11);
        ulong moving = Out(world, 1, 11, select: false);
        ulong second = Out(world, 1, 12);

        Assert.Multiple(() => {
            Assert.That(Assert.Throws<RpcException>(() => In(world, 1, first))!.StatusCode, Is.EqualTo(StatusCode.Unauthenticated));
            Assert.That(Assert.Throws<RpcException>(() => In(world, 1, moving))!.StatusCode, Is.EqualTo(StatusCode.Unauthenticated));
            Assert.That(In(world, 1, second).CharacterId, Is.EqualTo(12));
        });
    }

    // A field's warp next to the client's own move: the token the client goes with is let in, whichever it is, and
    // the other ends (a second connect with it would be a second session of the character).
    [Test]
    public void TwoMovesOfAGameSession_EitherEnters_TheOtherEnds() {
        WorldService world = World();
        ulong first = Out(world, 1, 11, select: false);
        ulong second = Out(world, 1, 11, select: false);

        Assert.That(In(world, 1, first).CharacterId, Is.EqualTo(11));
        Assert.That(Assert.Throws<RpcException>(() => In(world, 1, second))!.StatusCode, Is.EqualTo(StatusCode.Unauthenticated));

        ulong third = Out(world, 1, 11, select: false);
        ulong fourth = Out(world, 1, 11, select: false);

        Assert.That(In(world, 1, fourth).CharacterId, Is.EqualTo(11));
        Assert.That(Assert.Throws<RpcException>(() => In(world, 1, third))!.StatusCode, Is.EqualTo(StatusCode.Unauthenticated));
    }

    // A game move after a select, then another select: the second select ends the game move too.
    [Test]
    public void ASelect_EndsAGameMoveIssuedAfterTheFirstSelect() {
        WorldService world = World();
        In(world, 1, Out(world, 1, 11));
        ulong moving = Out(world, 1, 11, select: false);
        ulong second = Out(world, 1, 12);

        Assert.That(Assert.Throws<RpcException>(() => In(world, 1, moving))!.StatusCode, Is.EqualTo(StatusCode.Unauthenticated));
        Assert.That(In(world, 1, second).CharacterId, Is.EqualTo(12));
    }

    [Test]
    public void AnotherAccountsToken_StaysLive() {
        WorldService world = World();
        ulong first = Out(world, 1, 11);
        Out(world, 2, 21);

        Assert.That(In(world, 1, first).CharacterId, Is.EqualTo(11));
    }

    [Test]
    public void AUsedToken_CannotBeUsedAgain_AndTheNextOneIsLive() {
        WorldService world = World();
        ulong first = Out(world, 1, 11);
        In(world, 1, first);

        Assert.Throws<RpcException>(() => In(world, 1, first));
        Assert.That(In(world, 1, Out(world, 1, 12)).CharacterId, Is.EqualTo(12));
    }

    // A login of the account ends the tokens a client it replaces holds; another account's stay.
    [Test]
    public void ALogin_EndsTheAccountsTokens() {
        WorldService world = World();
        ulong selected = Out(world, 1, 11);
        ulong moving = Out(world, 1, 11, select: false);
        ulong other = Out(world, 2, 21);

        world.EndTokens(new EndTokensRequest { AccountId = 1 }, null!);

        Assert.Multiple(() => {
            Assert.That(Assert.Throws<RpcException>(() => In(world, 1, selected))!.StatusCode, Is.EqualTo(StatusCode.Unauthenticated));
            Assert.That(Assert.Throws<RpcException>(() => In(world, 1, moving))!.StatusCode, Is.EqualTo(StatusCode.Unauthenticated));
            Assert.That(In(world, 2, other).CharacterId, Is.EqualTo(21));
            Assert.That(In(world, 1, Out(world, 1, 12)).CharacterId, Is.EqualTo(12));
        });
    }

    private static string Refusal(WorldService world, ulong token, long accountId = 1, Guid? machine = null, int? channel = null) {
        var request = new MigrateInRequest {
            AccountId = accountId,
            Token = token,
            MachineId = (machine ?? Machine).ToString(),
        };
        if (channel is int asked) {
            request.Channel = asked;
        }
        return Assert.Throws<RpcException>(() => world.MigrateIn(request, null!))!.Status.Detail;
    }

    // The log of the server that asks says which case it was; every one of them read "Invalid token".
    [Test]
    public void ARefusedToken_IsNamedByItsCase_WithoutTheToken() {
        var clock = new Clock();
        WorldService world = World(clock);
        ulong replaced = Out(world, 1, 11);
        ulong used = Out(world, 1, 11);
        ulong next = Out(world, 1, 11, select: false);
        In(world, 1, used);
        ulong loggedOut = Out(world, 1, 11);
        world.EndTokens(new EndTokensRequest { AccountId = 1 }, null!);
        ulong live = Out(world, 1, 11);

        Assert.Multiple(() => {
            Assert.That(Refusal(world, 12345), Does.StartWith("unknown token"));
            Assert.That(Refusal(world, 12345), Does.Not.Contain("12345"));
            Assert.That(Refusal(world, used), Does.StartWith("used token, given out for the login server"));
            Assert.That(Refusal(world, used), Does.Not.Contain(used.ToString()));
            Assert.That(Refusal(world, used, accountId: 2), Does.StartWith("used token of another account"));
            Assert.That(Refusal(world, replaced), Does.StartWith("ended token (the account picked a character again)"));
            Assert.That(Refusal(world, next), Does.StartWith("ended token (the account entered with another one)"));
            Assert.That(Refusal(world, loggedOut), Does.StartWith("ended token (the account logged in again)"));
            Assert.That(Refusal(world, live, accountId: 2), Does.StartWith("token of another account"));
            Assert.That(Refusal(world, live, machine: Guid.NewGuid()), Does.StartWith("token of another machine"));
            Assert.That(Refusal(world, live, accountId: 2, channel: 3), Does.EndWith("asked at channel 3"));
            // The instanced channel is one as the others; the login server names none.
            Assert.That(Refusal(world, live, accountId: 2, channel: 0), Does.EndWith("asked at channel 0"));
            Assert.That(Refusal(world, live, accountId: 2), Does.Not.Contain("asked at channel"));
        });

        // A refusal took nothing from the token's owner.
        clock.UtcNow += Maple2.Server.World.WorldServer.MigrationLifetime;
        Assert.That(Refusal(world, live), Does.StartWith("expired token"));
        clock.UtcNow += TimeSpan.FromHours(1);
        Assert.That(Refusal(world, live), Does.StartWith("unknown token"));
    }

    // The original client's tries of one move: five more after the first, 10 s apart, and after a move between game
    // servers a second round at the address it left. The last of them is at 110 s, and none is refused as expired.
    [TestCase(0)]
    [TestCase(50)]
    [TestCase(110)]
    public void TheClientsLastTry_FindsItsTokenLive(int seconds) {
        var clock = new Clock();
        WorldService world = World(clock);
        ulong token = Out(world, 1, 11);
        clock.UtcNow += TimeSpan.FromSeconds(seconds);

        Assert.That(In(world, 1, token).CharacterId, Is.EqualTo(11));
        Assert.That(Refusal(world, token), Does.StartWith("used token"));
    }
}

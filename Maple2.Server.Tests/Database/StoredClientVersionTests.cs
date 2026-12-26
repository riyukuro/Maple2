using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Model;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// A game database belongs to one client version: the World writes it, and a server of the other version does not start.
public class StoredClientVersionTests {
    private Ms2Context context = null!;

    [SetUp]
    public void SetUp() {
        context = new Ms2Context(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    }

    [TearDown]
    public void TearDown() => context.Dispose();

    [TestCase(ClientVersion.GMS2, ClientVersion.KMS2)]
    [TestCase(ClientVersion.KMS2, ClientVersion.GMS2)]
    public void TheFirstStart_DecidesIt(uint first, uint other) {
        Assert.That(StoredClientVersion.Problem(context, first, store: true), Is.Null);
        Assert.That(StoredClientVersion.Problem(context, first, store: true), Is.Null, "the next start");
        Assert.That(context.ServerInfo.Select(row => row.Key), Is.EqualTo(new[] { $"ClientVersion-{first}" }));

        Assert.That(StoredClientVersion.Problem(context, other, store: true), Does.Contain($"client version {first}").And.Contain($"CLIENT_VERSION is {other}"));
        Assert.That(StoredClientVersion.Problem(context, other), Is.Not.Null, "a server beside the World");
        Assert.That(context.ServerInfo.Count(), Is.EqualTo(1));
    }

    [Test]
    public void ADatabaseFromBefore_IsTheKoreanClients() {
        context.Account.Add(new Account { Username = "a", Password = "b", Currency = new AccountCurrency(), MarketLimits = new MarketLimits() });
        context.SaveChanges();
        Assert.That(StoredClientVersion.Problem(context, ClientVersion.GMS2, store: true), Does.Contain("client version 2525"));
        Assert.That(context.ServerInfo.Any(), Is.False);
        Assert.That(StoredClientVersion.Problem(context, ClientVersion.KMS2, store: true), Is.Null);
    }

    [Test]
    public void AServerBesideTheWorld_WritesNothing() {
        Assert.That(StoredClientVersion.Problem(context, ClientVersion.GMS2), Is.Null);
        Assert.That(context.ServerInfo.Any(), Is.False);
    }
}

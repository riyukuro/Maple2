using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Model.Metadata;
using Maple2.File.Ingest.Helpers;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The metadata database is filled for one client version: a server of the other one does not start on it, and an ingest does
// not write one client's data over the other's.
public class MetadataClientVersionTests {
    private MetadataContext context = null!;

    [SetUp]
    public void SetUp() {
        context = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    }

    [TearDown]
    public void TearDown() => context.Dispose();

    private void Fill() {
        context.Add(new TableChecksum { TableName = "item", Crc32C = 7 });
        context.SaveChanges();
    }

    [TestCase(ClientVersion.GMS2, ClientVersion.KMS2)]
    [TestCase(ClientVersion.KMS2, ClientVersion.GMS2)]
    public void TheIngestDecidesIt(uint first, uint other) {
        Assert.That(MetadataClientVersion.IngestProblem(context, first), Is.Null);
        MetadataClientVersion.Store(context, first);
        MetadataClientVersion.Store(context, first);
        Fill();

        Assert.That(context.Set<TableChecksum>().Count(), Is.EqualTo(2));
        Assert.That(MetadataClientVersion.ServerProblem(context, first), Is.Null);
        Assert.That(MetadataClientVersion.IngestProblem(context, first), Is.Null, "the next ingest");
        Assert.That(MetadataClientVersion.ServerProblem(context, other), Does.Contain($"client version {first}").And.Contain($"CLIENT_VERSION is {other}"));
        Assert.That(MetadataClientVersion.IngestProblem(context, other), Does.Contain($"client version {first}").And.Contain("--drop-data"));
    }

    [Test]
    public void ADatabaseFromBefore_IsAKoreanServers() {
        Fill();
        Assert.That(MetadataClientVersion.ServerProblem(context, ClientVersion.KMS2), Is.Null);
        Assert.That(MetadataClientVersion.IngestProblem(context, ClientVersion.KMS2), Is.Null);
        Assert.That(MetadataClientVersion.ServerProblem(context, ClientVersion.GMS2), Does.Contain("client version 2525"));
        Assert.That(MetadataClientVersion.IngestProblem(context, ClientVersion.GMS2), Does.Contain("client version 2525"));
    }

    [Test]
    public void AnEmptyDatabase_IsToldToTheGlobalServerOnly() {
        Assert.That(MetadataClientVersion.ServerProblem(context, ClientVersion.KMS2), Is.Null);
        Assert.That(MetadataClientVersion.ServerProblem(context, ClientVersion.GMS2), Does.Contain("is empty").And.Contain("CLIENT_VERSION=12"));
    }

    [TestCase("12", "NA", null)]
    [TestCase("12", "KR", "Set LOCALE=NA")]
    [TestCase("12", "CN", "LOCALE is CN")]
    [TestCase("13", "NA", "'13'")]
    [TestCase(null, "KR", null)]
    [TestCase("2525", "NA", null)] // the Korean client started with the region NA
    public void TheVersionGoesWithTheRegion(string? version, string locale, string? problem) =>
        Assert.That(ClientVersion.Problem(version, locale), problem == null ? Is.Null : Does.Contain(problem));

    [TestCase(new[] { "table/kr/a.xml", "table/na/b.xml", "item/1.xml" }, true)] // a Korean client that was restored has both
    [TestCase(new[] { "table/kr/a.xml" }, true)]
    [TestCase(new[] { "table/na/b.xml", "string/kr/a.xml" }, false)]
    public void AKoreanClientsXml_IsNotTheGlobalClients(string[] entries, bool korean) =>
        Assert.That(DataPack.KoreanClientProblem(entries, "x/Xml.m2d"), korean ? Does.Contain("x/Xml.m2d").And.Contain("MS2_PLAYED_CLIENT_XML") : Is.Null);
}

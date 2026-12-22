using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Web;

// The id of a resource is random, not the table's identity (WebStorage.CreateUgc).
public class UgcResourceIdTests {
    private static WebStorage Web() =>
        new(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, NullLogger<WebStorage>.Instance);

    [Test]
    public void CreateUgc_GivesRandomIds() {
        WebStorage web = Web();
        List<long> ids = [];
        using (WebStorage.Request request = web.Context()) {
            for (int i = 0; i < 32; i++) {
                ids.Add(request.CreateUgc(UgcType.Item, 20000000001, 11300902, DateTime.UtcNow.AddMinutes(5))!.Id);
            }
        }

        Assert.That(ids, Has.All.GreaterThan(0L));
        Assert.That(ids.Distinct().Count(), Is.EqualTo(ids.Count));
        // 32 draws of 63 bits: two within 2^32 of each other is a chance of about 2^-26.
        List<long> sorted = ids.Order().ToList();
        long nearest = sorted.Zip(sorted.Skip(1), (a, b) => b - a).Min();
        Assert.That(nearest, Is.GreaterThan(1L << 32));

        using WebStorage.Request read = web.Context();
        foreach (long id in ids) {
            UgcResource? resource = read.GetUgc(id);
            Assert.That(resource?.OwnerId, Is.EqualTo(20000000001));
        }
    }

    [Test]
    public void TheIdColumn_IsNotAnIdentity() {
        using var context = new WebContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        IProperty id = context.Model.FindEntityType(typeof(Maple2.Database.Model.UgcResource))!.FindProperty("Id")!;
        Assert.That(id.ValueGenerated, Is.EqualTo(ValueGenerated.Never));
    }

    [Test]
    public void NewUgcId_IsPositive() {
        for (int i = 0; i < 1000; i++) {
            Assert.That(WebStorage.Request.NewUgcId(), Is.GreaterThan(0L));
        }
    }
}

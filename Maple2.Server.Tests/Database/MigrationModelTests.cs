using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Server.World;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Maple2.Server.Tests.Database;

public class MigrationModelTests {
    // The migrations' snapshot is the model the code uses: a column or table added without its migration (or with one
    // that differs) is named here. No database is asked.
    [Test]
    public void TheSnapshot_IsTheModel() {
        using var context = new Ms2Context(new DbContextOptionsBuilder()
            .UseMySql("Server=localhost;oldguids=true", new MySqlServerVersion(new Version(8, 0, 36)), mysql => mysql.MigrationsAssembly(typeof(Ms2ContextFactory).Assembly.FullName))
            .Options);
        IModel snapshot = context.GetService<IMigrationsAssembly>().ModelSnapshot!.Model;
        if (snapshot is IMutableModel mutable) {
            snapshot = mutable.FinalizeModel();
        }
        snapshot = context.GetService<IModelRuntimeInitializer>().Initialize(snapshot);

        var differences = context.GetService<IMigrationsModelDiffer>()
            .GetDifferences(snapshot.GetRelationalModel(), context.GetService<IDesignTimeModel>().Model.GetRelationalModel());

        Assert.That(differences.Select(operation => operation.ToString() + " " + string.Join(", ", operation.GetType().GetProperties()
            .Where(property => property.Name is "Name" or "Table").Select(property => property.GetValue(operation)))), Is.Empty);
    }
}

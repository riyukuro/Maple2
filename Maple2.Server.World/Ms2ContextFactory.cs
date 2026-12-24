using Maple2.Database.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Maple2.Server.World;

public sealed class Ms2ContextFactory : IDesignTimeDbContextFactory<Ms2Context> {
    public Ms2Context CreateDbContext(string[] args) {
        // The accounts and characters: GAME_DB_NAME. The game data (DATA_DB_NAME) is another database, made by Maple2.File.Ingest
        // without migrations.
        string gameDbConnection = DatabaseSettings.Connection(DatabaseSettings.GameVariable);

        DbContextOptions options = new DbContextOptionsBuilder()
            .UseMySql(gameDbConnection, ServerVersion.AutoDetect(gameDbConnection), options => {
                options.MigrationsAssembly(typeof(Ms2ContextFactory).Assembly.FullName);
            })
            // The migrations' own NOW() and new column defaults take the server's zone, as the game's connections do.
            .AddInterceptors(LocalTimeZoneInterceptor.Instance)
            .Options;
        return new Ms2Context(options);
    }
}

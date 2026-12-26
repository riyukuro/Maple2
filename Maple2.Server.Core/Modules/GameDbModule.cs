using System.Data.Common;
using System.Reflection;
using Autofac;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using Module = Autofac.Module;

namespace Maple2.Server.Core.Modules;

public class GameDbModule : Module {
    public const string NAME = "GameDbOptions";

    private readonly DbContextOptions options;

    public GameDbModule() {
        string gameDbConnection = DatabaseSettings.Connection(DatabaseSettings.GameVariable);

        options = Options(gameDbConnection);
    }

    // The game database's options, for every server: each connection runs in the server's local time zone.
    public static DbContextOptions Options(string connection) {
        return new DbContextOptionsBuilder()
            .UseMySql(connection, ServerVersion.AutoDetect(connection))
            .AddInterceptors(LocalTimeZoneInterceptor.Instance)
            .Options;
    }

    // For a server beside the World, before it registers with it: the line to stop with when the game database is the
    // other client's. A database that does not answer or has no tables yet is not this check's to report.
    public static string? OtherClient() {
        try {
            using var context = new Ms2Context(Options(DatabaseSettings.Connection(DatabaseSettings.GameVariable)));
            return StoredClientVersion.Problem(context, ClientVersion.Number);
        } catch (Exception ex) when (IsDatabase(ex)) {
            return null;
        }
    }

    // Whether the database is what failed. EF puts an error it takes for a passing one (a timeout, a lost connection) into
    // an InvalidOperationException.
    public static bool IsDatabase(Exception? ex) {
        for (; ex != null; ex = ex.InnerException) {
            if (ex is DbException) return true;
        }
        return false;
    }

    protected override void Load(ContainerBuilder builder) {
        builder.RegisterInstance(options)
            .Named<DbContextOptions>(NAME);

        builder.RegisterType<GameStorage>()
            .WithParameter(Condition, Resolve)
            .SingleInstance();
    }

    private static bool Condition(ParameterInfo info, IComponentContext context) {
        return info.Name == "options";
    }

    private static DbContextOptions Resolve(ParameterInfo info, IComponentContext context) {
        return context.ResolveNamed<DbContextOptions>(NAME);
    }
}

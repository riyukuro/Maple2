using System.Reflection;
using Autofac;
using Maple2.Database.Context;
using Maple2.Database.Storage;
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

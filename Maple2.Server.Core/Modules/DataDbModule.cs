using Autofac;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using Module = Autofac.Module;

namespace Maple2.Server.Core.Modules;

public class DataDbModule : Module {
    private readonly DbContextOptions options;
    private MetadataContext? opened;

    public DataDbModule() {
        string dataDbConnection = DatabaseSettings.Connection(DatabaseSettings.DataVariable);

        options = new DbContextOptionsBuilder()
            .UseMySql(dataDbConnection, ServerVersion.AutoDetect(dataDbConnection))
            .Options;
    }

    // The line to stop with when the metadata database was filled for the other client. A database that does not answer or
    // has no tables yet is not this check's to report.
    public static string? OtherClient() {
        try {
            string connection = DatabaseSettings.Connection(DatabaseSettings.DataVariable);
            using var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options);
            return MetadataClientVersion.ServerProblem(context, ClientVersion.Number);
        } catch (Exception ex) when (GameDbModule.IsDatabase(ex)) {
            return null;
        }
    }

    // The one context of this module, checked at its first use. A server that looks at the data before it builds its
    // host (the Game server's MapFilesCheck) opens it itself and registers the same module.
    public MetadataContext Open() {
        if (opened != null) {
            return opened;
        }
        // NoTracking, Metadata is cached separately, and we use a single context for lifetime.
        var context = new MetadataContext(options);

        // check Ingest has been run
        if (!context.Database.CanConnect()) {
            throw new Exception("Metadata database not found, did you run Maple2.File.Ingest?");
        }

        // check Ingest has been run since the last change of a table this server reads
        List<string> stale = MetadataSchemaCheck.StaleTables(context);
        if (stale.Count > 0) {
            throw new Exception($"Metadata database is older than this server (tables: {string.Join(", ", stale)}), run Maple2.File.Ingest again.");
        }

        (int items, int ranked) = MetadataSchemaCheck.ItemClientRanks(context);
        if (MetadataSchemaCheck.ClientRankWarning(items, ranked) is { } warning) {
            Serilog.Log.Warning(warning);
        }
        (int lookItems, int limited, bool palettes) = MetadataSchemaCheck.ItemLooks(context);
        if (MetadataSchemaCheck.LookWarning(lookItems, limited, palettes) is { } unlimited) {
            Serilog.Log.Warning(unlimited);
        }

        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        return opened = context;
    }

    protected override void Load(ContainerBuilder builder) {
        builder.RegisterInstance(Open());

        builder.RegisterType<ItemMetadataStorage>().SingleInstance();
        builder.RegisterType<MapEntityStorage>().SingleInstance();
        builder.RegisterType<MapDataStorage>().SingleInstance();
        builder.RegisterType<MapMetadataStorage>().SingleInstance();
        builder.RegisterType<NpcMetadataStorage>().SingleInstance();
        builder.RegisterType<QuestMetadataStorage>().SingleInstance();
        builder.RegisterType<RideMetadataStorage>().SingleInstance();
        builder.RegisterType<AchievementMetadataStorage>().SingleInstance();
        builder.RegisterType<ScriptMetadataStorage>().SingleInstance();
        builder.RegisterType<SkillMetadataStorage>().SingleInstance();
        builder.RegisterType<TableMetadataStorage>().SingleInstance();
        builder.RegisterType<ServerTableMetadataStorage>().SingleInstance();
        builder.RegisterType<AiMetadataStorage>().SingleInstance();
        builder.RegisterType<FunctionCubeMetadataStorage>().SingleInstance();
        builder.RegisterType<TriggerScriptMetadata>().SingleInstance();
        builder.RegisterType<BanWordStorage>().SingleInstance();
        builder.RegisterType<MetadataFirstReads>();
    }
}

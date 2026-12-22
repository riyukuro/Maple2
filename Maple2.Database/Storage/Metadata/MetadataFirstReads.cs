using System.Linq.Expressions;
using Maple2.Database.Context;

namespace Maple2.Database.Storage;

/// <summary>
/// The first read of a metadata table costs far more than a later one: its query and the readers of its JSON columns
/// are compiled then. This reads a few rows of each table through its storage, so the server pays for that when it
/// starts and not the field whose player asks first. The rest of a table is still read when it is asked for.
/// </summary>
public class MetadataFirstReads(MetadataContext context, SkillMetadataStorage skills, NpcMetadataStorage npcs, ItemMetadataStorage items,
                                MapMetadataStorage maps, MapEntityStorage mapEntities, MapDataStorage mapData, AiMetadataStorage ais,
                                TriggerScriptMetadata triggers, ScriptMetadataStorage scripts, RideMetadataStorage rides) {
    private const int ROWS = 8;

    public void Run() {
        First(read => read.SkillMetadata, skill => skill.Id, id => skills.TryGet(id, 1, out _));
        First(read => read.AdditionalEffectMetadata, effect => new { effect.Id, effect.Level }, key => skills.TryGetEffect(key.Id, key.Level, out _));
        First(read => read.NpcMetadata, npc => npc.Id, id => npcs.TryGet(id, out _));
        First(read => read.AnimationMetadata, animation => animation.Model, model => npcs.GetAnimation(model));
        First(read => read.ItemMetadata, item => item.Id, id => items.TryGet(id, out _));
        First(read => read.MapMetadata, map => map.Id, id => maps.TryGet(id, out _));
        First(read => read.UgcMapMetadata, map => map.Id, id => maps.TryGetUgc(id, out _));
        First(read => read.MapEntity, entity => entity.XBlock, xblock => mapEntities.Get(xblock));
        First(read => read.MapDataMetadata, data => data.XBlock, xblock => mapData.TryGet(xblock, out _), 1);
        First(read => read.AiMetadata, ai => ai.Name, name => ais.TryGet(name, out _));
        First(read => read.TriggerMetadata, trigger => new { trigger.MapXBlock, trigger.Name }, key => triggers.TryGet(key.MapXBlock, key.Name, out _));
        First(read => read.ScriptMetadata, script => script.Id, id => scripts.TryGet(id, out _));
        First(read => read.RideMetadata, ride => ride.Id, id => rides.TryGet(id, out _));
    }

    private void First<T, TKey>(Func<MetadataContext, IQueryable<T>> table, Expression<Func<T, TKey>> key, Action<TKey> get, int rows = ROWS) {
        foreach (TKey id in context.Read(read => table(read).Select(key).Distinct().Take(rows).ToList())) {
            get(id);
        }
    }
}

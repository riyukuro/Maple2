using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using GameModel = Maple2.Model.Game;

namespace Maple2.Server.Tests.Database;

// Every game object the database stores through a pair of conversions (game object -> stored model -> game object),
// found by reflection: each public member is filled with a value of its own, and must be the same after the way there
// and back. A member that is not stored, or stored elsewhere, is named in NotKept with the reason, so a member added to
// a game object and forgotten in one of its conversions fails here.
public class StoredModelRoundTripTests {
    private const int ItemId = 20000001;

    // "Type.Member" of the game object (with all below it): why the conversions do not carry it.
    private static readonly Dictionary<string, string> NotKept = new() {
        ["BannerSlot.Active"] = "worked out from the time while the slot runs",
        ["BannerSlot.Expired"] = "worked out from the time while the slot runs",
        ["BannerSlot.OwnerId"] = "kept in memory only, 0 after a restart",
        ["BuddyEntry.LastModified"] = "written by the database",
        ["Character.AchievementInfo"] = "counted from the trophy rows",
        ["Character.ClubIds"] = "read from the club member rows",
        ["Character.CreationTime"] = "written by the database",
        ["Character.DeathCount"] = "stored with the character's config",
        ["Character.DeathState"] = "the state of a login is alive",
        ["Character.DeathTick"] = "stored with the character's config",
        ["Character.DungeonEnterLimits"] = "worked out from the dungeon records",
        ["Character.DungeonId"] = "the field the player is in",
        ["Character.GuildId"] = "read from the guild member row",
        ["Character.GuildName"] = "read from the guild row",
        ["Character.InstanceMapId"] = "the field the player is in",
        ["Character.LastOnlineTime"] = "the row's LastModified",
        ["Character.MarriageInfo"] = "read from the marriage row",
        ["Character.PartyId"] = "the party lives in the World server",
        ["Character.PremiumTime"] = "stored with the account",
        ["Character.RoomId"] = "the field the player is in",
        ["Club.BuffLevel"] = "read from the buff's table row",
        ["Club.CreationTime"] = "written by the database",
        ["Club.Leader"] = "set from the club member rows",
        ["Club.Members"] = "read from the club member rows",
        ["CubePortalSettings.PortalObjectId"] = "given when the portal is placed on a field",
        ["Home.Blueprints"] = "the layouts have rows of their own, the home holds their ids",
        ["Home.Indoor"] = "a plot row of its own",
        ["Home.IsHomeSetup"] = "from the plots",
        ["Home.IsPlanner"] = "from the plots",
        ["Home.LastModified"] = "written by the database",
        ["Home.Layouts"] = "the layouts have rows of their own, the home holds their ids",
        ["Home.Name"] = "from the plots",
        ["Home.Outdoor"] = "a plot row of its own",
        ["Home.PlotExpiryTime"] = "from the plots",
        ["Home.PlotMapId"] = "from the plots",
        ["Home.PlotNumber"] = "from the plots",
        ["Home.ApartmentNumber"] = "from the plots",
        ["Home.State"] = "from the plots",
        ["InteractCube.InteractingCharacterId"] = "who uses the cube now",
        ["InteractCube.Nurturing"] = "a row of its own",
        ["InteractCube.ObjectCode"] = "from the metadata",
        ["InteractCube.PortalSettings.PortalObjectId"] = "given when the portal is placed on a field",
        ["InteractCube.State"] = "a loaded cube starts in its metadata's state",
        ["Item.AnnounceOnOpen"] = "a mark of the box being opened",
        ["ItemPet.HasItems"] = "read from the rows of the pet's bag",
        ["Mail.Items"] = "the items have rows of their own, owned by the mail",
        ["MesoListing.CreationTime"] = "written by the database",
        ["UgcMarketItem.Category"] = "set for the market's home page",
    };

    public static IEnumerable<TestCaseData> Pairs() {
        foreach (Type stored in typeof(Ms2Context).Assembly.GetTypes().Where(type => type.Namespace == "Maple2.Database.Model").OrderBy(type => type.Name)) {
            MethodInfo[] operators = stored.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(method => method.Name == "op_Implicit").ToArray();
            foreach (MethodInfo store in operators.Where(method => method.ReturnType == stored && IsGame(method.GetParameters()[0].ParameterType))) {
                Type game = store.GetParameters()[0].ParameterType;
                MethodInfo? load = operators.FirstOrDefault(method => method.GetParameters()[0].ParameterType == stored && method.ReturnType == game)
                    ?? stored.GetMethods(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(method => method.Name == "Convert" && method.ReturnType == game);
                if (load != null) {
                    yield return new TestCaseData(game, store, load).SetName($"EveryMemberIsKept_{stored.Name}");
                }
            }
        }
    }

    private static bool IsGame(Type type) => type.Assembly == typeof(GameModel.Character).Assembly;

    [TestCaseSource(nameof(Pairs))]
    public void EveryMemberIsKept(Type game, MethodInfo store, MethodInfo load) {
        var filler = new Filler();
        object before = Prepare(filler.Make(game)!, filler);
        object stored = store.Invoke(null, [before])!;
        object after = load.IsStatic
            ? load.Invoke(null, [stored])!
            : load.Invoke(stored, load.GetParameters().Select(parameter => Argument(parameter.ParameterType, stored, before, filler)).ToArray())!;

        var lost = new SortedSet<string>();
        Compare(before, after, game.Name, lost);
        string[] allowed = NotKept.Keys.Where(member => member.StartsWith(game.Name + ".", StringComparison.Ordinal)).ToArray();
        Assert.Multiple(() => {
            Assert.That(string.Join(", ", lost.Where(member => !allowed.Any(entry => Covers(entry, member)))), Is.Empty,
                "not the same after a store and a load");
            Assert.That(string.Join(", ", allowed.Where(entry => !lost.Any(member => Covers(entry, member)))), Is.Empty,
                "kept now: take it off the list");
        });
    }

    private static bool Covers(string entry, string member) => member == entry || member.StartsWith(entry + ".", StringComparison.Ordinal);

    // What the filled object needs to be one the server could hold.
    private static object Prepare(object game, Filler filler) {
        switch (game) {
            case GameModel.Unlock unlock:
                // An entry per bag, as a new character has them.
                foreach (InventoryType bag in Enum.GetValues<InventoryType>()) {
                    unlock.Expand[bag] = (short) (bag + 10);
                }
                break;
            case GameModel.Club.Club club:
                club.LeaderId = club.Leader.CharacterId;
                break;
            case GameModel.Home home:
                home.SetArea(10);
                home.SetHeight(8);
                home.SetBackground(Enum.GetValues<HomeBackground>().Last());
                home.SetLighting(Enum.GetValues<HomeLighting>().Last());
                home.SetCamera(Enum.GetValues<HomeCamera>().Last());
                break;
            case GameModel.WeddingHall hall:
                // The names and accounts of a hall are those of its marriage.
                var marriage = (GameModel.Marriage) filler.Make(typeof(GameModel.Marriage))!;
                filler.Marriage = marriage;
                (hall.ReserverCharacterId, hall.ReserverAccountId) = (marriage.Partner2.CharacterId, marriage.Partner2.AccountId);
                (hall.ReserverName, hall.PartnerName) = (marriage.Partner2.Info!.Name, marriage.Partner1.Info!.Name);
                break;
            case GameModel.Item item:
                // One kind of extra data is stored (its item's); the others have pairs of their own.
                item.Pet = null;
                item.Music = null;
                item.Badge = null;
                break;
            case GameModel.Quest quest:
                quest.Conditions.Clear();
                for (int i = 0; i < quest.Metadata.Conditions.Length; i++) {
                    quest.Conditions[i] = new GameModel.Quest.Condition(quest.Metadata.Conditions[i]) { Counter = 40 + i };
                }
                break;
        }
        return game;
    }

    // What a Convert takes besides the row: the storage passes the game object's own metadata, or a part of the row.
    private static object? Argument(Type type, object stored, object game, Filler filler) {
        if (type == typeof(GameModel.Marriage)) {
            return filler.Marriage;
        }
        foreach (object holder in new[] { stored, game }) {
            foreach ((string _, Type memberType, Func<object, object?> get) in Members(holder.GetType())) {
                if (memberType == type) {
                    return get(holder);
                }
            }
        }
        return filler.Make(type);
    }

    private static IEnumerable<(string Name, Type Type, Func<object, object?> Get)> Members(Type type) {
        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
            if (property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0) {
                yield return (property.Name, property.PropertyType, instance => Get(property, instance));
            }
        }
        foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance)) {
            yield return (field.Name, field.FieldType, field.GetValue);
        }
    }

    // Null when the member needs one that is not set (a new home's name is its plot's).
    private static object? Get(PropertyInfo property, object? instance) {
        try {
            return property.GetValue(instance);
        } catch (TargetInvocationException ex) when (ex.InnerException is NullReferenceException) {
            return null;
        }
    }

    private static bool IsPlain(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
        || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid);

    private static void Compare(object? before, object? after, string path, SortedSet<string> lost) {
        if (ReferenceEquals(before, after)) {
            return;
        }
        if (before == null || after == null) {
            lost.Add(path);
            return;
        }
        Type type = before.GetType();
        if (IsPlain(type)) {
            if (!before.Equals(after)) {
                lost.Add(path);
            }
            return;
        }
        if (before is IDictionary map && after is IDictionary afterMap) {
            if (map.Count != afterMap.Count) {
                lost.Add(path);
                return;
            }
            foreach (DictionaryEntry entry in map) {
                Compare(entry.Value, afterMap.Contains(entry.Key) ? afterMap[entry.Key] : null, path, lost);
            }
            return;
        }
        if (before is IEnumerable list && after is IEnumerable afterList) {
            object?[] left = list.Cast<object?>().ToArray();
            object?[] right = afterList.Cast<object?>().ToArray();
            if (left.Length != right.Length) {
                lost.Add(path);
                return;
            }
            for (int i = 0; i < left.Length; i++) {
                Compare(left[i], right[i], path, lost);
            }
            return;
        }
        if (type != after.GetType()) {
            lost.Add(path);
            return;
        }
        foreach ((string name, Type _, Func<object, object?> get) in Members(type)) {
            Compare(get(before), get(after), $"{path}.{name}", lost);
        }
    }

    // Fills objects with values that differ from each other and from what the object starts with.
    private sealed class Filler {
        private const int MaxDepth = 7;
        public GameModel.Marriage? Marriage;
        private int next;

        public object? Make(Type type, object? start = null, int depth = 0) {
            type = Nullable.GetUnderlyingType(type) ?? type;
            int value = ++next;
            if (type == typeof(string)) {
                return $"text{value}";
            }
            if (type == typeof(bool)) {
                return start is not true;
            }
            if (type.IsEnum) {
                object[] values = Enum.GetValues(type).Cast<object>().Where(entry => !entry.Equals(start) && Convert.ToInt64(entry) != 0).ToArray();
                return values.Length == 0 ? Activator.CreateInstance(type) : values[value % values.Length];
            }
            if (type == typeof(byte) || type == typeof(sbyte)) {
                return Convert.ChangeType(value % 120 + 1, type);
            }
            if (type.IsPrimitive || type == typeof(decimal)) {
                return Convert.ChangeType(value, type);
            }
            if (type == typeof(DateTime)) {
                return DateTime.UnixEpoch.AddDays(1).AddSeconds(value);
            }
            if (type == typeof(DateTimeOffset)) {
                return DateTimeOffset.UnixEpoch.AddDays(1).AddSeconds(value);
            }
            if (type == typeof(TimeSpan)) {
                return TimeSpan.FromSeconds(value);
            }
            if (type == typeof(ItemMetadata)) {
                return TestGameSession.Metadata(ItemId);
            }
            if (depth > MaxDepth) {
                return type.IsValueType ? Activator.CreateInstance(type) : null;
            }
            if (type.IsArray) {
                Type element = type.GetElementType()!;
                var array = Array.CreateInstance(element, 2);
                for (int i = 0; i < array.Length; i++) {
                    array.SetValue(Make(element, null, depth + 1), i);
                }
                return array;
            }
            if (CollectionOf(type) is { } collection) {
                Type? concrete = Concrete(type, collection);
                if (concrete == null) {
                    return null;
                }
                object made = Activator.CreateInstance(concrete)!;
                Add(made, collection, depth);
                return made;
            }
            if (type.IsAbstract) {
                Type? derived = type.Assembly.GetTypes().Where(entry => !entry.IsAbstract && type.IsAssignableFrom(entry)).OrderBy(entry => entry.Name).FirstOrDefault();
                return derived == null ? null : Make(derived, null, depth);
            }
            object? instance = Construct(type, depth);
            if (instance != null) {
                Fill(instance, depth);
            }
            return instance;
        }

        private object? Construct(Type type, int depth) {
            // The longest constructor that takes the values made for it; a copy constructor is none.
            foreach (ConstructorInfo constructor in type.GetConstructors().OrderByDescending(entry => entry.GetParameters().Length)) {
                ParameterInfo[] parameters = constructor.GetParameters();
                if (parameters.Any(parameter => parameter.ParameterType == type)) {
                    continue;
                }
                try {
                    return constructor.Invoke(parameters.Select(parameter => Make(parameter.ParameterType, null, depth + 1)).ToArray());
                } catch (TargetInvocationException) {
                    // These values are not for it: the next shorter one.
                }
            }
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }

        private void Fill(object instance, int depth) {
            Type type = instance.GetType();
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
                if (property.GetMethod == null || property.GetIndexParameters().Length != 0) {
                    continue;
                }
                object? start = Get(property, instance);
                if (property.SetMethod is { IsPublic: true }) {
                    property.SetValue(instance, Make(property.PropertyType, start, depth + 1));
                } else if (start != null && CollectionOf(property.PropertyType) is { } collection && Count(start, collection) == 0) {
                    Add(start, collection, depth);
                }
            }
            foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance)) {
                object? start = field.GetValue(instance);
                if (!field.IsInitOnly) {
                    field.SetValue(instance, Make(field.FieldType, start, depth + 1));
                } else if (start != null && CollectionOf(field.FieldType) is { } collection && Count(start, collection) == 0) {
                    Add(start, collection, depth);
                }
            }
        }

        private void Add(object target, Type collection, int depth) {
            Type element = collection.GetGenericArguments()[0];
            if ((bool) collection.GetProperty("IsReadOnly")!.GetValue(target)!) {
                return;
            }
            for (int i = 0, tries = 0; i < 2 && tries < 20; tries++) {
                try {
                    collection.GetMethod("Add")!.Invoke(target, [Keyed(Make(element, null, depth + 1), element)]);
                    i++;
                } catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) {
                    // A key it has already: the next value.
                }
            }
        }

        // An entry of a dictionary whose values hold their key (an Id, or a member of the key's enum) goes under that key.
        private static object? Keyed(object? made, Type element) {
            if (made == null || !element.IsGenericType || element.GetGenericTypeDefinition() != typeof(KeyValuePair<,>)) {
                return made;
            }
            Type key = element.GetGenericArguments()[0];
            object? value = element.GetProperty("Value")!.GetValue(made);
            if (value == null || IsPlain(value.GetType())) {
                return made;
            }
            foreach ((string name, Type type, Func<object, object?> get) in Members(value.GetType())) {
                if (type == key && (name == "Id" || key.IsEnum)) {
                    return Activator.CreateInstance(element, get(value), value);
                }
            }
            return made;
        }

        private static int Count(object target, Type collection) =>
            collection.IsInstanceOfType(target) ? (int) collection.GetProperty("Count")!.GetValue(target)! : -1;

        // The ICollection<T> a collection type is filled through; null for any other type.
        private static Type? CollectionOf(Type type) {
            IEnumerable<Type> interfaces = type.IsInterface ? type.GetInterfaces().Append(type) : type.GetInterfaces();
            interfaces = interfaces.Where(entry => entry.IsGenericType).ToArray();
            Type? collection = interfaces.FirstOrDefault(entry => entry.GetGenericTypeDefinition() == typeof(ICollection<>));
            if (collection != null || !type.IsInterface) {
                return collection;
            }
            Type? dictionary = interfaces.FirstOrDefault(entry => entry.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));
            if (dictionary != null) {
                return typeof(ICollection<>).MakeGenericType(typeof(KeyValuePair<,>).MakeGenericType(dictionary.GetGenericArguments()));
            }
            Type? sequence = interfaces.FirstOrDefault(entry => entry.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return sequence == null ? null : typeof(ICollection<>).MakeGenericType(sequence.GetGenericArguments());
        }

        private static Type? Concrete(Type type, Type collection) {
            if (!type.IsAbstract) {
                return type.GetConstructor(Type.EmptyTypes) == null ? null : type;
            }
            Type element = collection.GetGenericArguments()[0];
            var known = new List<Type> { typeof(List<>).MakeGenericType(element), typeof(HashSet<>).MakeGenericType(element) };
            if (element.IsGenericType && element.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)) {
                known.Add(typeof(Dictionary<,>).MakeGenericType(element.GetGenericArguments()));
            }
            return known.FirstOrDefault(type.IsAssignableFrom);
        }
    }
}

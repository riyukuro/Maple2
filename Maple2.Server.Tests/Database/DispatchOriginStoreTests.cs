using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Maple2.Database.Storage;
using Maple2.Model.Game;

namespace Maple2.Server.Tests.Database;

// Character.Dispatch (where a quest or guide move sent the player from) is stored with the character in the profile
// JSON column, so a relog in the guide field still leads back by its contents guide portal. No migration: the
// profile column is JSON.
public class DispatchOriginStoreTests {
    private static readonly JsonSerializerOptions Options = (JsonSerializerOptions) typeof(GameStorage).Assembly
        .GetType("Maple2.Database.Extensions.PropertyBuilderExtensions", true)!
        .GetField("Options", BindingFlags.NonPublic | BindingFlags.Static)!
        .GetValue(null)!;

    // The character as a save and a load see it (the database model and its profile JSON).
    internal static Character RoundTrip(Character character) {
        Maple2.Database.Model.Character stored = character;
        string json = JsonSerializer.Serialize(stored.Profile, Options);
        stored.Profile = JsonSerializer.Deserialize<Maple2.Database.Model.Profile>(json, Options)!;
        return stored;
    }

    [Test]
    public void RoundTrip_KeepsTheDispatchOrigin() {
        var character = new Character {
            AccountId = 1, Id = 2, Name = "Dispatch", Mastery = new Mastery(),
            Dispatch = new DispatchOrigin(52100404, 2000487, new Vector3(1234, -567, 1800)),
        };
        character.ReturnMaps.Push(52100404);

        Assert.That(RoundTrip(character).Dispatch, Is.EqualTo(new DispatchOrigin(52100404, 2000487, new Vector3(1234, -567, 1800))));
    }

    [Test]
    public void RoundTrip_KeepsNoDispatchOrigin() {
        var character = new Character { AccountId = 1, Id = 2, Name = "Dispatch", Mastery = new Mastery() };
        character.ReturnMaps.Push(2000062);

        Assert.That(RoundTrip(character).Dispatch, Is.Null);
    }

    // A profile written before the fields has none of them: no way back.
    [Test]
    public void OldProfile_HasNoDispatchOrigin() {
        var profile = JsonSerializer.Deserialize<Maple2.Database.Model.Profile>("{\"Motto\":\"\",\"Picture\":\"\",\"Title\":0}", Options)!;
        Assert.That(profile.DispatchToMapId, Is.Zero);
    }
}

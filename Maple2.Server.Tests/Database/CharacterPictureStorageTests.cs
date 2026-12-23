using System;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Model;
using Maple2.Database.Storage;
using Maple2.Server.Tests.Login;

namespace Maple2.Server.Tests.Database;

// Writes of a part of a character, and reads that take a part of the account with it.
public class CharacterPictureStorageTests {
    // A new profile picture changes the picture and nothing else of the profile column: each other value of it is set to
    // one of its own first, so a value added to the profile later is checked too.
    [Test]
    public void SetCharacterPicture_KeepsTheRestOfTheProfile() {
        var test = new TestLoginSession();
        long characterId = test.AddCharacter("Pictured");
        PropertyInfo[] values = typeof(Profile).GetProperties();
        using (var context = new Ms2Context(test.Rows.Options)) {
            Character row = context.Character.Single(character => character.Id == characterId);
            var profile = new Profile { Motto = "motto", Picture = "old" };
            for (int i = 0; i < values.Length; i++) {
                if (values[i].PropertyType != typeof(string)) {
                    values[i].SetValue(profile, Convert.ChangeType(i + 1, values[i].PropertyType));
                }
            }
            profile.ChampionGuildName = "champion";
            row.Profile = profile;
            context.SaveChanges();
        }
        string[] before = Values(test, characterId, values);

        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SetCharacterPicture(characterId, test.AccountId, "new"), Is.True);
        }

        string[] after = Values(test, characterId, values);
        Assert.That(after.Except(before), Is.EqualTo(new[] { "Picture=new" }));
        Assert.That(before.Except(after), Is.EqualTo(new[] { "Picture=old" }));
    }

    private static string[] Values(TestLoginSession test, long characterId, PropertyInfo[] values) {
        using var context = new Ms2Context(test.Rows.Options);
        Profile profile = context.Character.Single(character => character.Id == characterId).Profile;
        return values.Select(value => $"{value.Name}={value.GetValue(profile)}").ToArray();
    }

    // The account's permissions come with the player info of an owner of an outdoor plot too.
    [TestCase(false)]
    [TestCase(true)]
    public void PlayerInfo_HasTheAccountsPermissions(bool outdoorPlot) {
        var test = new TestLoginSession();
        long characterId = test.AddCharacter("Permitted");
        using (var context = new Ms2Context(test.Rows.Options)) {
            context.Account.Single(account => account.Id == test.AccountId).Permissions = nameof(Maple2.Model.Enum.AdminPermissions.Admin);
            if (outdoorPlot) {
                context.UgcMap.Add(new UgcMap { OwnerId = test.AccountId, MapId = 2000062, Number = 5, Name = "plot" });
            }
            context.SaveChanges();
        }

        using GameStorage.Request db = test.Storage.Context();
        Maple2.Model.Game.PlayerInfo? info = db.GetPlayerInfo(characterId);
        Assert.That(info, Is.Not.Null);
        Assert.That((info!.PlotNumber, info.AccountAdminPermissions), Is.EqualTo((outdoorPlot ? 5 : 0, Maple2.Model.Enum.AdminPermissions.Admin)));
    }
}

using System.Collections.Generic;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using AccountRow = Maple2.Database.Model.Account;
using CharacterCurrency = Maple2.Database.Model.CharacterCurrency;
using CharacterRow = Maple2.Database.Model.Character;
using Cooldown = Maple2.Database.Model.Cooldown;
using Experience = Maple2.Database.Model.Experience;
using Profile = Maple2.Database.Model.Profile;

namespace Maple2.Server.Tests.Database;

// The permissions of an account row as the account and its characters get them. An empty value kept every character of the
// account out of the game: the character list, and each entry, threw on it.
public class AccountPermissionsTests {
    [TestCase("", AdminPermissions.None)]
    [TestCase(null, AdminPermissions.None)]
    [TestCase("None", AdminPermissions.None)]
    [TestCase("NoSuchPermission", AdminPermissions.None)]
    [TestCase("debug", AdminPermissions.Debug)]
    [TestCase("Warp, Ban", AdminPermissions.Warp | AdminPermissions.Ban)]
    [TestCase("Admin", AdminPermissions.Admin)]
    [TestCase("GameMaster, Debug", AdminPermissions.GameMaster | AdminPermissions.Debug)]
    [TestCase("80", AdminPermissions.SpawnItem | AdminPermissions.Debug)]
    [TestCase("-1", AdminPermissions.None)]
    [TestCase("2048", AdminPermissions.None)]
    [TestCase("9999", AdminPermissions.None)]
    [TestCase("2147483646", AdminPermissions.None)]
    public void AStoredValue_IsReadTheSameWay_ForTheAccountAndItsCharacters(string? stored, AdminPermissions expected) {
        Assert.That(AccountRow.PermissionsOf(stored), Is.EqualTo(expected));

        MethodInfo build = typeof(GameStorage.Request).GetMethod("BuildPlayerInfo", BindingFlags.Static | BindingFlags.NonPublic)!;
        var row = new CharacterRow {
            Name = "Test",
            Experience = new Experience(),
            Profile = new Profile { Motto = "", Picture = "" },
            Cooldown = new Cooldown(),
            Currency = new CharacterCurrency(),
            Mastery = new Mastery(),
        };
        var info = (PlayerInfo) build.Invoke(null, [row, stored, null, null, new AchievementInfo(), 0L, "", 0L, new List<long>()])!;
        Assert.That(info.AccountAdminPermissions, Is.EqualTo(expected));
    }
}

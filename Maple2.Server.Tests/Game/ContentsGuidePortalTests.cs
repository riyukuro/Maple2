using System.Linq;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// A contents guide portal (PortalType.ContentsGuide, 15) has no target map: it stands in the fields a quest's
// directAccept/directComplete or the guide window sends the player to, and leads back to where the player came from.
// Five of the eleven such portals stand in fields that name themselves as their return field, so going back by the
// return field alone sent the player into the field they stood in (KR 10003467: 02000487 to 52100404, whose
// portal 1 led into 52100404 again).
public class ContentsGuidePortalTests {
    private const int Origin = 2000487;
    private static readonly Vector3 Spot = new(1234, -567, 1800);

    // The type 15 portals of the data, with the field's enterReturnId (0 = none): every one of them.
    private static readonly (int MapId, int PortalId, int EnterReturnId)[] GuidePortals = [
        (52100404, 1, 52100404),
        (2000394, 2, 2000394),
        (63000044, 1, 63000044),
        (63000046, 1, 63000046),
        (63000052, 1, 63000052),
        (52000057, 1, 0),
        (52000060, 1, 0),
        (52000062, 1, 0),
        (52000063, 1, 0),
        (52000064, 1, 0),
        (52000064, 2, 0),
    ];

    private static System.Collections.Generic.IEnumerable<TestCaseData> AllGuidePortals() =>
        GuidePortals.Select(portal => new TestCaseData(portal.MapId, portal.PortalId, portal.EnterReturnId)
            .SetArgDisplayNames($"{portal.MapId} portal {portal.PortalId}"));

    private static MapMetadata Map(int id, int enterReturnId) {
        MapMetadata map = TestGameSession.Map(id);
        return map with {
            Property = map.Property with { EnterReturnId = enterReturnId },
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        };
    }

    // The player stands at Spot in the origin field (an open field that saved itself as the return field) and the
    // guide field runs; returns the guide field.
    private static FieldManager InTheOrigin(TestGameSession test, int mapId, int enterReturnId, out FieldManager origin) {
        GameSession session = test.Start();
        MapMetadata guideMap = Map(mapId, enterReturnId);
        test.AddMap(guideMap, Map(Origin, Origin));
        test.EnterMap(guideMap);
        FieldManager guide = session.Field!;
        test.EnterMap(Map(Origin, Origin));
        origin = session.Field!;
        QuestConditionWiringTests.SetSkills(test);
        QuestConditionWiringTests.ReadyFieldChange(test, guide);
        session.Player.Value.Character.ReturnMaps.Push(Origin);
        session.Player.Position = Spot;
        return guide;
    }

    private static void SpawnGuidePortal(FieldManager field, int portalId) {
        field.SpawnPortal(new Portal(portalId, 0, 0, PortalType.ContentsGuide, PortalActionType.Interact, Vector3.Zero, Vector3.Zero,
            new Vector3(150, 150, 150), 0, 0, true, true, true));
    }

    // The dispatch move keeps the field and spot it left; the guide field's portal leads back there and uses it up.
    [TestCaseSource(nameof(AllGuidePortals))]
    public void TheGuidePortal_LeadsBackToTheDispatchOrigin(int mapId, int portalId, int enterReturnId) {
        var test = new TestGameSession();
        FieldManager guide = InTheOrigin(test, mapId, enterReturnId, out FieldManager origin);
        GameSession session = test.Session;
        Character character = session.Player.Value.Character;

        Assert.That(session.SendDispatchMove(mapId), Is.True);
        Assert.That(session.Field, Is.SameAs(guide));
        Assert.That(character.Dispatch, Is.EqualTo(new DispatchOrigin(mapId, Origin, Spot)));

        QuestConditionWiringTests.ReadyFieldChange(test, origin);
        SpawnGuidePortal(guide, portalId);
        session.Player.Position = Vector3.Zero;
        Assert.That(guide.UsePortal(session, portalId, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.Position, Is.EqualTo(Spot));
            Assert.That(character.Dispatch, Is.Null);
        });
    }

    // A relog in the guide field: the character is saved and loaded again (the profile JSON), the arrival in the guide
    // field keeps the way back, and the portal still leads there.
    [Test]
    public void AfterARelog_TheGuidePortalStillLeadsBack() {
        var test = new TestGameSession();
        FieldManager guide = InTheOrigin(test, 52100404, 52100404, out FieldManager origin);
        GameSession session = test.Session;
        Character character = session.Player.Value.Character;
        Assert.That(session.SendDispatchMove(52100404), Is.True);

        Character loaded = Database.DispatchOriginStoreTests.RoundTrip(character);
        character.Dispatch = null;
        character.Dispatch = loaded.Dispatch;
        Assert.That(FieldEntryRules.KeepsDispatch(character.Dispatch, 52100404), Is.True, "the login arrival in 52100404 ends the way back");

        QuestConditionWiringTests.ReadyFieldChange(test, origin);
        SpawnGuidePortal(guide, 1);
        Assert.That(guide.UsePortal(session, 1, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.Position, Is.EqualTo(Spot));
        });
    }

    // Nothing kept (a GM warp in): the return field when it is another field, else the default return field; never
    // the field the player stands in.
    [TestCaseSource(nameof(AllGuidePortals))]
    public void WithNothingKept_TheGuidePortalLeavesTheField(int mapId, int portalId, int enterReturnId) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        int expected = enterReturnId == mapId ? Constant.DefaultReturnMapId : Origin;
        MapMetadata guideMap = Map(mapId, enterReturnId);
        test.AddMap(guideMap, Map(Origin, Origin), Map(Constant.DefaultReturnMapId, Constant.DefaultReturnMapId));
        test.EnterMap(Map(expected, expected));
        FieldManager target = session.Field!;
        test.EnterMap(guideMap);
        FieldManager guide = session.Field!;
        QuestConditionWiringTests.SetSkills(test);
        QuestConditionWiringTests.ReadyFieldChange(test, target);
        Character character = session.Player.Value.Character;
        character.ReturnMaps.Push(Origin);
        // The entry into the guide field saves its return field as an arrival does (FieldManager.SpawnPlayer).
        if (enterReturnId != 0) {
            character.ReturnMaps.Push(enterReturnId);
        }
        character.Dispatch = null;
        SpawnGuidePortal(guide, portalId);

        Assert.That(guide.UsePortal(session, portalId, ""), Is.True);

        Assert.That(session.Field, Is.SameAs(target));
    }

    // The guide window's next row into the guide field the player stands in (KR rows 12 and 13 both lead to 52000057
    // portal 1): the way back to the open field is kept, and the portal still leads there.
    [Test]
    public void AGuideMoveIntoTheSameGuideField_KeepsTheWayBack() {
        var test = new TestGameSession();
        FieldManager guide = InTheOrigin(test, 52000057, 0, out FieldManager origin);
        GameSession session = test.Session;
        Character character = session.Player.Value.Character;
        SpawnGuidePortal(guide, 1);
        Assert.That(session.SendDispatchMove(52000057), Is.True);

        session.Player.Position = Vector3.Zero;
        QuestConditionWiringTests.ReadyFieldChange(test, guide);
        session.SendDispatchMove(52000057);
        Assert.That(character.Dispatch, Is.EqualTo(new DispatchOrigin(52000057, Origin, Spot)));

        QuestConditionWiringTests.ReadyFieldChange(test, origin);
        Assert.That(guide.UsePortal(session, 1, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.Position, Is.EqualTo(Spot));
        });
    }

    // The fields a guide test walks through, in order of entry: the origin (an open field) is entered last, the player
    // stands there at Spot with the first one ready.
    private static FieldManager[] Walk(TestGameSession test, params MapMetadata[] maps) {
        GameSession session = test.Start();
        test.AddMap(maps);
        var fields = new FieldManager[maps.Length];
        for (int i = maps.Length - 1; i >= 0; i--) {
            test.EnterMap(maps[i]);
            fields[i] = session.Field!;
        }
        QuestConditionWiringTests.SetSkills(test);
        session.Player.Value.Character.ReturnMaps.Push(maps[0].Id);
        session.Player.Position = Spot;
        return fields;
    }

    private static void Move(TestGameSession test, FieldManager to, Vector3 standing) {
        test.Session.Player.Position = standing;
        QuestConditionWiringTests.ReadyFieldChange(test, to);
        Assert.That(test.Session.SendDispatchMove(to.MapId), Is.True);
        Assert.That(test.Session.Field, Is.SameAs(to));
    }

    // A guide move from one guide field into another (63000044, then the window's row into 63000046): the way back is
    // carried on, so the second field's portal leads to the open field the player first came from, not into the first
    // guide field, whose own portal would then have nothing kept and send the player to the default return field.
    [Test]
    public void AGuideMoveOnToAnotherGuideField_CarriesTheWayBack() {
        var test = new TestGameSession();
        FieldManager[] fields = Walk(test, Map(Origin, Origin), Map(63000044, 63000044), Map(63000046, 63000046));
        (FieldManager origin, FieldManager first, FieldManager second) = (fields[0], fields[1], fields[2]);
        Character character = test.Session.Player.Value.Character;
        SpawnGuidePortal(first, 1);
        SpawnGuidePortal(second, 1);

        Move(test, first, Spot);
        Move(test, second, Vector3.Zero);
        Assert.That(character.Dispatch, Is.EqualTo(new DispatchOrigin(63000046, Origin, Spot)));

        QuestConditionWiringTests.ReadyFieldChange(test, origin);
        Assert.That(second.UsePortal(test.Session, 1, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(test.Session.Field, Is.SameAs(origin));
            Assert.That(test.Session.Player.Position, Is.EqualTo(Spot));
            Assert.That(character.Dispatch, Is.Null);
        });
    }

    // A guide move out of an open field that is no guide field (63000044, then a row into 63000056, which has no
    // contents guide portal, then a row into 63000046): the way back is the field the player actually came from,
    // 63000056 and the spot there, not the first open field.
    [Test]
    public void AGuideMoveOutOfAnOpenFieldThatIsNoGuideField_LeadsBackThere() {
        var test = new TestGameSession();
        FieldManager[] fields = Walk(test, Map(Origin, Origin), Map(63000044, 63000044), Map(63000056, 63000056), Map(63000046, 63000046));
        (FieldManager first, FieldManager plain, FieldManager second) = (fields[1], fields[2], fields[3]);
        Character character = test.Session.Player.Value.Character;
        SpawnGuidePortal(first, 1);
        SpawnGuidePortal(second, 1);
        var there = new Vector3(400, 500, 600);

        Move(test, first, Spot);
        Move(test, plain, Vector3.Zero);
        Move(test, second, there);
        Assert.That(character.Dispatch, Is.EqualTo(new DispatchOrigin(63000046, 63000056, there)));

        QuestConditionWiringTests.ReadyFieldChange(test, plain);
        Assert.That(second.UsePortal(test.Session, 1, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(test.Session.Field, Is.SameAs(plain));
            Assert.That(test.Session.Player.Position, Is.EqualTo(there));
        });
    }

    // The rule alone: a move from the guide field the way back was made for carries it on (a move back into the open
    // field needs none); any other move keeps the field it leaves when KeepsDispatchOrigin allows it.
    [Test]
    public void DispatchAfterMove_CarriesAWayBackFromItsGuideField() {
        var kept = new DispatchOrigin(63000044, Origin, Spot);
        var here = new Vector3(1, 2, 3);
        Assert.Multiple(() => {
            Assert.That(FieldEntryRules.DispatchAfterMove(kept, 63000044, true, 63000046, true, here), Is.EqualTo(new DispatchOrigin(63000046, Origin, Spot)));
            Assert.That(FieldEntryRules.DispatchAfterMove(kept, 63000044, true, 63000044, true, here), Is.EqualTo(kept));
            Assert.That(FieldEntryRules.DispatchAfterMove(kept, 63000044, true, Origin, true, here), Is.Null);
            Assert.That(FieldEntryRules.DispatchAfterMove(null, Origin, false, 63000044, true, here), Is.EqualTo(new DispatchOrigin(63000044, Origin, here)));
            Assert.That(FieldEntryRules.DispatchAfterMove(null, Origin, false, 63000044, false, here), Is.Null);
            Assert.That(FieldEntryRules.DispatchAfterMove(kept, 2000062, false, 63000052, true, here), Is.EqualTo(new DispatchOrigin(63000052, 2000062, here)));
        });
    }

    // A way back kept for an open field with no guide portal is not carried out of it: that field is the way back now.
    [Test]
    public void DispatchAfterMove_OutOfAnOpenFieldWithNoGuidePortal_LeadsBackThere() {
        var kept = new DispatchOrigin(63000044, Origin, Spot);
        var here = new Vector3(1, 2, 3);
        Assert.That(FieldEntryRules.DispatchAfterMove(kept, 63000044, false, 63000046, true, here), Is.EqualTo(new DispatchOrigin(63000046, 63000044, here)));
    }

    // A way back kept for a home (guide rows into 62000000) is carried on: a home is not open, so it is no way back.
    [Test]
    public void DispatchAfterMove_OutOfAHome_CarriesTheWayBack() {
        var home = new DispatchOrigin(62000000, Origin, Spot);
        var here = new Vector3(1, 2, 3);
        Assert.That(FieldEntryRules.DispatchAfterMove(home, 62000000, false, 63000046, false, here), Is.EqualTo(new DispatchOrigin(63000046, Origin, Spot)));
    }

    // A dispatch from a dungeon field keeps no way back (a move by map id would not enter that dungeon again).
    [Test]
    public void ADispatchFromAnInstance_KeepsNoWayBack() {
        Assert.Multiple(() => {
            Assert.That(FieldEntryRules.KeepsDispatchOrigin(Origin, 52100404, openField: false), Is.False);
            Assert.That(FieldEntryRules.KeepsDispatchOrigin(52100404, 52100404, openField: true), Is.False);
            Assert.That(FieldEntryRules.KeepsDispatchOrigin(Origin, 52100404, openField: true), Is.True);
        });
    }

    // An arrival elsewhere ends the way back; the arrival in the guide field (the dispatch's own, or a login) keeps it.
    [Test]
    public void TheWayBack_LastsOnlyInTheGuideField() {
        var origin = new DispatchOrigin(52100404, Origin, Spot);
        Assert.Multiple(() => {
            Assert.That(FieldEntryRules.KeepsDispatch(origin, 52100404), Is.True);
            Assert.That(FieldEntryRules.KeepsDispatch(origin, Origin), Is.False);
            Assert.That(FieldEntryRules.KeepsDispatch(null, 52100404), Is.False);
        });
    }

    // Whole list, the rule alone: before, every portal went to the return field, which for the five fields that name
    // themselves is the field itself; now none of the eleven leads into its own field, with or without a way back.
    [Test]
    public void EveryGuidePortal_LeavesItsField() {
        int loopedBefore = 0;
        foreach ((int mapId, int portalId, int enterReturnId) in GuidePortals) {
            int returnMap = enterReturnId != 0 ? enterReturnId : Origin;
            if (returnMap == mapId) {
                loopedBefore++;
            }
            FieldEntryRules.GuideExit kept = FieldEntryRules.GuidePortalExit(mapId, new DispatchOrigin(mapId, Origin, Spot), returnMap,
                Constant.DefaultReturnMapId);
            FieldEntryRules.GuideExit none = FieldEntryRules.GuidePortalExit(mapId, null, returnMap, Constant.DefaultReturnMapId);
            TestContext.Out.WriteLine($"{mapId} portal {portalId}: return field {returnMap} (before: {(returnMap == mapId ? "loops" : "leaves")}), "
                                      + $"now {kept} with a way back, {none} without");
            Assert.Multiple(() => {
                Assert.That(kept, Is.EqualTo(FieldEntryRules.GuideExit.Origin), $"{mapId} portal {portalId}");
                Assert.That(none, Is.EqualTo(returnMap == mapId ? FieldEntryRules.GuideExit.Default : FieldEntryRules.GuideExit.ReturnField),
                    $"{mapId} portal {portalId}");
            });
        }
        Assert.That(loopedBefore, Is.EqualTo(5));
    }
}

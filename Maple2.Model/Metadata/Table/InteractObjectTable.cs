using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

public record InteractObjectTable(IReadOnlyDictionary<int, InteractObjectMetadata> Entries) : Table;

public record InteractObjectMetadata(
    int Id,
    InteractType Type,
    int Collection,
    int ReactCount,
    int TargetPortalId,
    int GuildPosterId,
    int WeaponItemId,
    InteractObjectMetadataItem Item,
    InteractObjectMetadataTime Time,
    InteractObjectMetadataDrop Drop,
    InteractObjectMetadataEffect AdditionalEffect,
    InteractObjectMetadataSpawn[] Spawn,
    InteractObjectMetadataUi? Ui = null,
    // The row's <validate interactionDistance>: how near the client must be to start or keep using the object
    // (stateinteractdata.cpp:382, worldservice_1.cpp:4567). 0 when not ingested.
    float InteractionDistance = 0,
    // The row's <webOpen type url>: the page the server opens on the client when the object is used (WebOpen 0x9b);
    // null when the row has no url.
    InteractObjectMetadataWebOpen? WebOpen = null,
    // The row's gates other than its item, which the client tests before it starts the object (CInteractObject::vfunc_4
    // @0x1413fd740); null when not ingested. Its buff gate is AdditionalEffect.Condition.
    InteractObjectMetadataGates? Gates = null,
    // The row's <reward>; null when it gives nothing or is not ingested.
    InteractObjectMetadataReward? Reward = null);

// <reward exp expType relativeExpRate firstExpType firstRelativeExpRate> (iodata.cpp:222-240): a fixed exp, and an
// exp type with its rate for every use and for the first use. A type counts only when it is set and its rate is above
// 0 (ExpInfo::IsValid, iodata.cpp:96-117).
public record InteractObjectMetadataReward(long Exp, ExpType FirstExpType, float FirstRate, ExpType ExpType, float Rate);

// <homePrivilege check>: usable only by the owner of a plot in the plot's field whose UGC group lists the row
// (UgcMapGroup.PrivilegeInteract; CHomePrivilege::FUN_14050d890). <arena canInteractTeamId>: usable only by a player
// whose PvP point is that team (CPvPInfo::GetPoint; 201 red, 202 blue), 0 for anyone. <quest maskQuestID
// maskQuestState>: the quest mask the player's quests must pass (QuestMaskRules.Visible), null for none. <mastery type
// value>: the life skill and the grade it must reach. <validate fieldID>: read by the client and never tested.
public record InteractObjectMetadataGates(
    bool HomePrivilege,
    int ArenaTeam,
    QuestMaskNpcTable.Mask? Quest,
    MasteryType MasteryType,
    int MasteryGrade,
    int FieldId);

// The page of an object's <webOpen>: the WebOpen kind (0 the system browser, 1 the maview browser, 2 the adventure
// bar; CSceneStateGame::OnWebOpen) and the url, e.g. 1 "maview:/Rank/Guild" for the guild ranking boards in town.
public record InteractObjectMetadataWebOpen(byte Type, string Url);

// The page a Ui object opens (<ui swf value>): the swf's type name and its parameter, e.g. CardReverseGameDialog with
// the BonusGame id of its deck.
public record InteractObjectMetadataUi(string Swf, string Value);

public record InteractObjectMetadataItem(int Id, int Amount, int Rarity, int CheckAmount, int RecipeId);

public record InteractObjectMetadataTime(int Reset, int React, int Hide);

// <drop>: ObjectLevel is its objectLevel as the client reads it, -1 for "mapLevel", else the number it starts with
// (0 for none and for "DungeonLevel"; iodata.cpp:222-240). The client raises the drops of an object by DropHeight and
// throws them DropDistance away itself (CDropItem::SetState for drop kind 33, dropitem.cpp:451-462).
public record InteractObjectMetadataDrop(int Rarity, int[] GlobalDropBoxIds, int[] IndividualDropBoxIds, float DropHeight, float DropDistance,
    int ObjectLevel = 0);

public record InteractObjectMetadataEffect(
    InteractObjectMetadataEffect.ConditionEffect[] Condition,
    InteractObjectMetadataEffect.InvokeEffect[] Invoke,
    int ModifyCode,
    int ModifyTime
) {
    public record ConditionEffect(int Id, short Level);
    public record InvokeEffect(int Id, short Level, int Probability);
}

public record InteractObjectMetadataSpawn(int Id, int Radius, int Count, int Probability, int LifeTime);

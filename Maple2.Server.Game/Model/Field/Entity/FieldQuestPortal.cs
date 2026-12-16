using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Game.Model;

public class FieldQuestPortal : FieldPortal {
    public readonly FieldPlayer Owner;
    // Field tick at which the summon was requested; sent in Quest mode 0x12 (CQuestManager::OnQuest,
    // client/ms2/questmanager_2.cpp:1125-1128; IsPortalSummonRequestActive, :1644-1651), while StartTick
    // (m_nEventTime) is RequestTick + QuestPortalSummonTime and EndTick (m_nEndTime) is RequestTick + QuestPortalKeepTime.
    public long RequestTick;

    public FieldQuestPortal(FieldPlayer owner, FieldManager field, int objectId, Portal value) : base(field, objectId, value) {
        Owner = owner;
    }
}

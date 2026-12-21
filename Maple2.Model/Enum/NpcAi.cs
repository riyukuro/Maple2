namespace Maple2.Model.Enum;

public enum AiConditionTargetState {
    GrabTarget,
    HoldMe,
}

public enum AiConditionOp {
    Equal,
    Greater,
    Less,
    GreaterEqual,
    LessEqual,
}

public enum NodeSummonOption {
    None,
    MasterHp,
    HitDamage,
    LinkHp,
}

public enum NodeSummonMaster {
    Master,
    Slave,
    None,
}

public enum NodeAiTarget {
    DefaultTarget,
    Hostile,
    Friendly,
}

public enum NodeTargetType {
    Rand,
    Near,
    Far,
    Mid,
    NearAssociated,
    RankAssociated,
    HasAdditional,
    RandAssociated,
    GrabbedUser,
    Random = Rand,
}

public enum NodeJumpType {
    JumpA = 1,
    JumpB = 2,
}

public enum NodeRideType {
    Slave,
}

public enum NodeBuffType {
    Add,
    Remove,
}

// The side popup kind byte of NpcNotice mode 3 (CSceneStateGame::OnNpcNotice, scenestategame.cpp:9145-9196, the UISidePopupTalk
// kinds): the values are the client's, not the AI xml's (its sidePopup type is talk 1, cutin 2; AiMapper.PopupKind maps it).
public enum NodePopupType : byte {
    Talk = 0,
    Movie = 1,
    CutIn = 2,
    TalkBottom = 3,
}

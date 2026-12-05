using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Game.Shop;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Session;

public partial class GameSession {
    private const int ITEM_LOCK_MAX_STAGED_ITEMS = 18;
    public readonly long[] ItemLockStaging = new long[ITEM_LOCK_MAX_STAGED_ITEMS];

    private const int DISMANTLE_MAX_STAGED_ITEMS = 100;
    public bool DismantleOpened = false;
    public byte DismantleType;
    // The donation box (the Ui object whose page is ItemBreakDonationDialog) was used in this field: the client opens
    // the donation dialog only from that object, so the server takes one dialog open (type 2) per use.
    public bool DonationBoxUsed;
    public readonly (long Uid, int Amount)[] DismantleStaging = new (long, int)[DISMANTLE_MAX_STAGED_ITEMS];

    public Item? StagedUgcItem = null;
    public GuildPoster? StagedGuildPoster = null;
    public long StagedGuildEmblemUgc = 0;
    public readonly UgcFeeBook UgcFees = new();
    // The banner slots the last banner upload (Ugc mode 1) put its design on, on the field of that upload.
    public Maple2.Model.Game.Ugc.UgcBanner? StagedBanner = null;

    public Item? StagedInstrumentItem = null;
    public Item? StagedScoreItem = null;
    public bool EnsembleReady = false;

    // The result to keep of the item dialog (ChangeAttributes) and of the remake scroll dialog (ChangeAttributesScroll):
    // each dialog keeps or resumes only its own.
    public Item? ChangeAttributesItem = null;
    public Item? ChangeAttributesScrollItem = null;

    public TradeManager? Trade;
    public StorageManager? Storage;

    public PetManager? Pet;
    // GM toggles (see FieldPlayer.InvisibleFromNpc / DeathPower); they last as long as the session.
    public bool GmInvisibleFromNpc;
    public bool GmDeathPower;
    // Buffs the GM effect control window (0x5C) created; its reset button takes off those still on.
    public readonly List<Buff> GmEffects = [];
    public FieldInstrument? Instrument;

    public FieldGuideObject? GuideObject;
    // The guide of this player's last magicControl cast (SkillMagicControlGuide), apart from GuideObject: the client
    // keeps it in its own guide slot (PC::GetGuide(2), stateskill.cpp:557) beside a fishing or construction guide.
    public FieldGuideObject? MagicGuide;
    public HeldCube? HeldCube;

    public LiftupWeapon? HeldLiftup;

    public NpcScriptManager? NpcScript { get; set; }

    public BeautyShop? BeautyShop;

    public int BonusGameId;
    // The roulette the current npc talk opened (OpenDialog RouletteDialog): the only game a BonusGame load may take.
    // Each new talk (NpcScriptManager) starts with none.
    public int BonusGameOffered;
    // Whether the current npc talk opened the treasure map appraise free (OpenDialog ItemTreasureMapDialog "free"):
    // only then may an appraise roll the map's free box. Each new talk (NpcScriptManager) starts without it.
    public bool TreasureMapFree;
    // The npc whose talk opened a beauty dialog (OpenDialog BeautyShopDialog or BeautyStyleDialog): the only npc a
    // Beauty shop open may name. Each new talk (NpcScriptManager) starts with none; the open takes it.
    public int BeautyNpcOffered;

    // The card game (CardReverseGameDialog) of the Ui object last used: its deck, cost and picks left.
    public CardReverseGame? CardReverseGame;

    public MiniGameUserRecord? MiniGameRecord;

    // The selected super chat item (charObj+0x11f0): the item id, which the chat line and the field packet carry.
    public int SuperChatId;
    public int SuperChatItemId;

    // The players whose whispers reached this session, by name: the client's whisper block option answers a received
    // whisper with chat kind 6 naming the sender, and only such a sender is sent the reject notice.
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> WhisperedBy = new();

    // The club invites this player's client lists (Club 7 sent, no Club 8 yet).
    public readonly ClubInviteList ClubInvites = new();

    // The chat spam restriction (FastChat and SameChat constants) of this player's lines.
    public readonly ChatRestriction ChatRestriction = new();

    // The account's live restrictions (AdminBlock 0x62), loaded at server entry and replaced whole when a GM changes
    // one.
    public volatile AccountBlock[] AccountBlocks = [];

    public long ReportCooldown = 0;

    // Ends the magic guide: the field's clients take it off and the magics that follow it end (GuideObject mode 1,
    // CSkillMagicControlGuide::vfunc_128, cubecraft_1.cpp:1356).
    public void RemoveMagicGuide() {
        FieldGuideObject? guide = MagicGuide;
        if (guide == null) {
            return;
        }
        MagicGuide = null;
        Field?.Broadcast(Packets.GuideObjectPacket.Remove(guide));
    }

    // A magic guide ends after its skill's duration (SkillMetadataMagicControl.Duration), on the player's field tick.
    public void ExpireMagicGuide(long tick) {
        if (MagicGuide?.Value is SkillMagicControlGuide control && tick >= control.EndTick) {
            RemoveMagicGuide();
        }
    }

    // Stops the magic guide where it is (GuideObject mode 3); it stays until its duration ends. The owner's client
    // stops its own when the cast's state ends (StateSkill, stateskill.cpp:556); the other clients are told here.
    public void ReleaseMagicGuide() {
        if (MagicGuide is not { Value: SkillMagicControlGuide { Released: false } control } guide) {
            return;
        }
        control.Released = true;
        Field?.Broadcast(Packets.GuideObjectPacket.Release(guide));
    }

    public bool CanHold() {
        return GuideObject == null
               && Ride.Ride == null
               && HeldCube == null;
    }
}

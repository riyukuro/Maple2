using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Session;

public partial class GameSession {
    private const int ITEM_LOCK_MAX_STAGED_ITEMS = 18;
    public readonly long[] ItemLockStaging = new long[ITEM_LOCK_MAX_STAGED_ITEMS];

    private const int DISMANTLE_MAX_STAGED_ITEMS = 100;
    public bool DismantleOpened = false;
    // The server opened a storage window in this field (StorageInventoryHandler.HandleLoad): a bank npc's talk, the
    // home or inventory bank, the bank pass, or a storage cube taken into use. Taken by the load that opens the storage.
    public bool BankOpened {
        get => bankOpened;
        set {
            bankOpened = value;
            // A new window has no place until its opener gives one.
            if (value) {
                BankPlace = null;
            }
        }
    }
    private bool bankOpened;
    // Where the player opened the storage at a bank npc; null for a window that is not bound to a place.
    public NpcPlace? BankPlace;
    public byte DismantleType;
    // The donation box (the Ui object whose page is ItemBreakDonationDialog) was used in this field: the client opens
    // the donation dialog only from that object, so the server takes one dialog open (type 2) per use.
    public bool DonationBoxUsed;
    public readonly (long Uid, int Amount)[] DismantleStaging = new (long, int)[DISMANTLE_MAX_STAGED_ITEMS];

    public Item? StagedUgcItem = null;
    // The blueprint of the bag whose picture is being uploaded, and the look it gets when the upload is confirmed.
    public (Item Item, UgcItemLook Look)? StagedBlueprint = null;
    public GuildPoster? StagedGuildPoster = null;
    public long StagedGuildEmblemUgc = 0;
    public readonly UgcFeeBook UgcFees = new();
    // The banner slots the last banner upload (Ugc mode 1) put its design on, on the field of that upload.
    public Maple2.Model.Game.Ugc.UgcBanner? StagedBanner = null;

    public Item? StagedInstrumentItem = null;
    public Item? StagedScoreItem = null;
    public bool EnsembleReady = false;

    // The result to keep of the remake scroll dialog (ChangeAttributesScroll). It lives with the session: the client's
    // scroll dialog never asks for a waiting result, so it could not show one again. The item dialog's result
    // (ChangeAttributes) is stored (PendingItemManager).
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
    // The checks on what counts for the player's progress (MS2_PROGRESS_CHECKS).
    public readonly ProgressChecks Progress = new();
    public HeldCube? HeldCube;

    public LiftupWeapon? HeldLiftup;

    public NpcScriptManager? NpcScript { get; set; }

    public BeautyShop? BeautyShop;

    public int BonusGameId;
    // The roulette the current npc talk opened (OpenDialog RouletteDialog): the only game a BonusGame load may take.
    // Each new talk (NpcScriptManager) starts with none.
    public int BonusGameOffered;
    // Whether the current npc talk opened the treasure map appraise free (OpenDialog ItemTreasureMapDialog "free"):
    // only then may an appraise roll the map's free box. Each new talk (NpcScriptManager) and each field change
    // (LeaveField) starts without it.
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

    // The chat spam restriction (FastChat and SameChat constants) of this player's lines and the rate limits on its
    // chat lines, whispers and trade requests: the character's own, kept on this server across its sessions
    // (CharacterLimits.Of, at EnterServer).
    public CharacterLimits Limits = new();
    public ChatRestriction ChatRestriction => Limits.Chat;

    // The GM test hook's copy of this session's last packets (PacketTape, DebugCommand "flood"); null, keeping nothing,
    // until a GM turns it on.
    public volatile PacketTape? Tape;

    protected override void OnReceived(byte[] packet, int length) => Tape?.Record(packet, length, Environment.TickCount64);

    // The account's live restrictions (AdminBlock 0x62), loaded at server entry and replaced whole when a GM changes
    // one.
    public volatile AccountBlock[] AccountBlocks = [];

    public long ReportCooldown = 0;

    // Ends the magic guide: the field's clients take it off and the magics that follow it end (GuideObject mode 1,
    // CSkillMagicControlGuide::vfunc_128, cubecraft_1.cpp:1356).
    // A cancel, a leave or a death takes it off without its fire (FireMagicGuide).
    public void RemoveMagicGuide() {
        FieldGuideObject? guide = MagicGuide;
        if (guide == null) {
            return;
        }
        MagicGuide = null;
        magicGuideCast = null;
        magicGuideAttack = null;
        Field?.Broadcast(Packets.GuideObjectPacket.Remove(guide));
    }

    // The cast that made MagicGuide and the attack point it was made at, kept for its fire when it ends.
    private SkillRecord? magicGuideCast;
    private SkillMetadataAttack? magicGuideAttack;

    public void HoldMagicGuide(FieldGuideObject guide, SkillRecord cast) {
        MagicGuide = guide;
        magicGuideCast = cast;
        magicGuideAttack = cast.Attack;
    }

    // The guide ends on its own (its duration, or a newer cast's guide takes its place): taken off, then on enable 2 its
    // cast attack's actionSkill regions are placed at it (MagicControlRules.FiresAtEnd). Before, the server fired
    // nothing for it and KMS2's Ion Cannon hit nothing.
    public void EndMagicGuide() {
        FieldGuideObject? guide = MagicGuide;
        SkillRecord? cast = magicGuideCast;
        SkillMetadataAttack? attack = magicGuideAttack;
        RemoveMagicGuide();
        if (guide != null && cast != null && attack != null) {
            FireMagicGuide(guide, cast, attack);
        }
    }

    // One set per guide (RemoveMagicGuide forgets the cast before it fires), with the delay, interval and fire count of
    // the attack's actionSkill rows, at the guide's position: the client's magic stands there (CMagic::FUN_1414607e0,
    // magicdata.cpp:1565), on the cast's z (MagicControlRules.GuidePosition), where the cube path's drop from the magic
    // path's fire height lands (KMS2 106002111: 0,0,-300 under 10600211's 0,600,300). The regions hit and broadcast as
    // every other placed splash (FieldSkill.Fire) with the caster's damage.
    private void FireMagicGuide(FieldGuideObject guide, SkillRecord cast, SkillMetadataAttack attack) {
        if (Field == null || cast.CancelTick != 0 || Player.IsDead
            || !MagicControlRules.FiresAtEnd(cast.Metadata.Property.MagicControl)) {
            return;
        }
        foreach (SkillEffectMetadata effect in attack.Skills) {
            if (effect.Splash != null) {
                Field.AddSkill(cast.Caster, effect, [guide.Position], cast.Rotation);
            }
        }
    }

    // A magic guide ends after its skill's duration (SkillMetadataMagicControl.Duration), on the player's field tick.
    public void ExpireMagicGuide(long tick) {
        if (MagicGuide?.Value is SkillMagicControlGuide control && tick >= control.EndTick) {
            EndMagicGuide();
        }
    }

    // The owner's death: the guide stays until it ends, but fires nothing.
    public void DropMagicGuideFire() {
        magicGuideCast = null;
        magicGuideAttack = null;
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

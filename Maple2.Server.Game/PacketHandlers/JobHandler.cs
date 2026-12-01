using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Validators;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

public class JobHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Job;

    public const string RankResetFeature = "JobChange_01";
    // CFieldData::HasLimitContent(0x10): the skill tree is not applied on the map (s_msg_skillbook_set_disable_field).
    public const int SkillTreeLimitContent = 0x10;

    private enum Command : byte {
        Advance = 2,
        Learn = 7,
        Load = 8,
        Update = 9,
        Reset = 10,
        AutoDistribute = 11,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Advance:
                HandleAdvance(session, packet);
                return;
            case Command.Learn:
                HandleLearn(session, packet);
                return;
            case Command.Load:
                HandleLoad(session);
                return;
            case Command.Update:
                HandleUpdate(session, packet);
                return;
            case Command.Reset:
                HandleReset(session, packet);
                return;
            case Command.AutoDistribute:
                AutoDistribute(session, packet);
                return;
        }
    }

    private void HandleAdvance(GameSession session, IByteReader packet) {
        if (session.Field is null) return;
        int npcId = packet.ReadInt();

        if (!session.Field.Npcs.TryGetValue(npcId, out FieldNpc? npc)) {
            return;
        }

        if (session.NpcScript?.Npc?.Value.Id != npc.Value.Id ||
            session.NpcScript.JobCondition == null) {
            return;
        }

        // Most job condition rows change no job (doctors, movers); the confirm box of those scripts sends this too.
        JobConditionMetadata condition = session.NpcScript.JobCondition;
        if (!JobRules.IsJobChange(condition.ChangeToJobCode)) {
            return;
        }
        Job job = JobRules.BaseJob(condition.ChangeToJobCode)!.Value;

        // The row's conditions again: the box can be confirmed by a character the script would not offer it to.
        JobError? error = JobRules.AdvanceError(condition.JobCode, condition.Level,
            session.Player.Value.Character.Job.Code(), session.Player.Value.Character.Level);
        if (error != null) {
            session.Send(JobPacket.Error(session.Player, error.Value));
            return;
        }

        Job currentJob = session.Player.Value.Character.Job;
        if (currentJob.Code() != job.Code()) {
            foreach (SkillTab skillTab in session.Config.Skill.SkillBook.SkillTabs) {
                skillTab.Skills.Clear();
            }
            session.ConditionUpdate(ConditionType.job_change, codeLong: (int) session.NpcScript.JobCondition.ChangeToJobCode);
        }

        session.Player.Value.Character.Job = job;
        session.Config.Skill.ChangeJob(job);

        session.Player.Buffs.Clear();
        session.Player.Buffs.Initialize();
        session.Player.Buffs.LoadFieldBuffs();
        session.Stats.Refresh();
        session.Field.Broadcast(JobPacket.Advance(session.Player, session.Config.Skill.SkillInfo));
        session.ConditionUpdate(ConditionType.job, codeLong: (int) session.NpcScript.JobCondition.ChangeToJobCode);
        session.Player.Flag |= PlayerObjectFlag.Job;
    }

    // A skill book item's learn box (UIMessageBox::HandleLearnSkillButton, uimessagebox.cpp:1294, sends it with the item's
    // skill and level; JobSystemCli::SendRequest, jobsystemcli.cpp:169).
    private void HandleLearn(GameSession session, IByteReader packet) {
        (int job, long itemUid, int skillId, short level) = SkillBookRules.ReadLearn(packet);
        SkillBookRules.LearnError error = session.Config.Skill.LearnSkillBook(job, itemUid, skillId, level);
        if (error != SkillBookRules.LearnError.None) {
            Logger.Information("Skill book learn of item {ItemUid} refused ({Error}) for {CharacterId}", itemUid, error, session.CharacterId);
        }
    }

    private void HandleLoad(GameSession session) {
        session.Send(JobPacket.Load(session.Player, session.Config.Skill.SkillInfo));
    }

    // Modes 9 and 11 come only from UISkillBookTreeDialog::RequestJob, which runs CanApply right before the send
    // (uiskillbookautodistributedialog.cpp:612): no battle stance, no map with limit content 0x10. One the client
    // could not send stores nothing; the reply still carries the stored tree, so the dialog re-reads it and does not
    // wait. Reset (10) is sent from its confirm box with no second check, so a stance that came after the box is
    // the client's own and is served.
    private static bool ApplyRefused(GameSession session) {
        return session.Field != null && (session.Player.ShowsBattleStance(Environment.TickCount64)
                                         || (session.Field.Metadata.Property.LimitContent & SkillTreeLimitContent) != 0);
    }

    private void HandleUpdate(GameSession session, IByteReader packet) {
        if (!ApplyRefused(session)) {
            UpdateTree(session, packet);
        }

        session.Send(JobPacket.Update(session.Player, session.Config.Skill.SkillInfo));
        session.Config.UpdateHotbarSkills();
        session.Config.Skill.UpdatePassiveBuffs();
    }

    private void HandleReset(GameSession session, IByteReader packet) {
        // The client sends its job rank number: 0 every rank, 1 base job, 2 awakening.
        SkillRank? rank = JobRules.ReadResetRank(packet);
        // The reset box offers one rank only with JobChange_01 on (UISkillBookTreeDialog::OnResetConfirm,
        // uiskillbookautodistributedialog.cpp:956); with it off the client always sends 0, every rank. A rank it could
        // not send resets nothing, but is still answered with the stored tree: the client sets its wait flag after
        // this send (:979) and clears it only on a Job 9, 10 or 11 answer (CSceneStateGame::OnJob, scenestategame.cpp:7514,
        // RefreshSlotsIfShown) or a close, so with no answer every button of the skill window stayed dead.
        if (rank == null || (rank != SkillRank.Both && !session.ServerTableMetadata.FeatureTable.IsOn(RankResetFeature))) {
            Logger.Information("Skill reset of rank {Rank} refused for {CharacterId}", rank, session.CharacterId);
            session.Send(JobPacket.Reset(session.Player, session.Config.Skill.SkillInfo));
            return;
        }
        session.Config.Skill.ResetSkills(rank.Value);

        session.Send(JobPacket.Reset(session.Player, session.Config.Skill.SkillInfo));
        session.Config.UpdateHotbarSkills();
        session.Config.Skill.UpdatePassiveBuffs();
    }

    private void AutoDistribute(GameSession session, IByteReader packet) {
        if (!ApplyRefused(session)) {
            UpdateTree(session, packet);
        }

        session.Send(JobPacket.AutoDistribute(session.Player, session.Config.Skill.SkillInfo));
        session.Config.UpdateHotbarSkills();
        session.Config.Skill.UpdatePassiveBuffs();
    }

    // Modes 9 and 11: i32 count, then per skill i32 id, i16 level, bool learned; the client sends the whole tree.
    // The tree is stored only if it passes the client's own check (JobSkillRules.Check), whole or not at all.
    // Either way the reply carries the stored tree: the client has no skill point error and re-reads it.
    private void UpdateTree(GameSession session, IByteReader packet) {
        int count = packet.ReadInt();
        var sent = new List<(int Id, short Level, bool Learned)>(Math.Max(0, Math.Min(count, 1000)));
        for (int i = 0; i < count; i++) {
            int skillId = packet.ReadInt();
            short level = packet.ReadShort();
            bool learned = packet.ReadBool();
            sent.Add((skillId, level, learned));
        }

        List<JobSkillState> tree = JobSkillRules.Apply(session.Config.Skill.Tree(), sent);
        JobSkillError error = session.Config.Skill.Check(tree);
        if (error != JobSkillError.None) {
            Logger.Information("Job skill tree refused ({Error}) for {CharacterId}", error, session.CharacterId);
            return;
        }

        foreach (JobSkillState skill in tree) {
            session.Config.Skill.UpdateSkill(skill.Id, skill.Level, skill.Level > 0);
        }
    }
}

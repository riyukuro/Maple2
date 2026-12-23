using Maple2.Model.Enum;

namespace Maple2.Database.Storage;

/// <summary>
/// What a completion adds to a character beside its wallet (GameStorage.Request.SaveProgress).
/// RestExp: the rest exp the gain used up. Job: the job the character takes (the awakening), null none.
/// </summary>
public readonly record struct ProgressGain(long Exp = 0, long RestExp = 0, AllianceType Alliance = AllianceType.AnyFaction, int Fame = 0, Job? Job = null) {
    public bool IsEmpty => Exp <= 0 && RestExp <= 0 && Fame == 0 && Job == null;
}

using VintageHorizons.Net;

namespace VintageHorizons;

/// <summary>
/// A claim that this cache holds chunk column (<see cref="Cx"/>, <see cref="Cz"/>) exactly as
/// the savegame stored it under <see cref="Fingerprint"/> (the Rule 2 landscape fingerprint, as
/// <see cref="LodSavegameScan.Seal"/> gives it). A direct import carries its claim on the frozen
/// level-0 save snapshot, so the row and the claim commit in one SQLite transaction (plan phase 3).
/// <see cref="AttemptId"/> names the import attempt that earned it, so a claim staged again by a
/// later attempt is never mistaken for an earlier one's acknowledgement.
/// </summary>
public readonly record struct LodColumnClaim(int Cx, int Cz, ulong Fingerprint, long AttemptId = 0)
{
    /// <summary>The level-0 section the column lies in.</summary>
    public long SectionKey => LodWorldGenSections.KeyForChunk(Cx, Cz);
}

/// <summary>
/// Claim rows written on the storage thread outside a section snapshot, in order: a recorded
/// fingerprint (<see cref="Forget"/> false) or a dropped one (true). <see cref="Confirm"/> asks
/// for an owning-thread acknowledgement once the rows are durable.
/// </summary>
public sealed record LodColumnClaimWrite(LodColumnClaim[] Claims, bool Forget, bool Confirm);

/// <summary>The storage thread's answer to a confirmed <see cref="LodColumnClaimWrite"/>.</summary>
public readonly record struct LodClaimWriteCompletion(LodColumnClaim[] Claims, bool Succeeded);

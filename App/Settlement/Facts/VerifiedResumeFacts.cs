using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.RealFacts;
using LMUPowerPack.Settlement.ResumeEvidence;

namespace LMUPowerPack.Settlement.Facts;

internal sealed record VerifiedResumeBuild(
    VerifiedSettlementFacts Facts,
    ImmutableArray<VerifiedArchiveLease> Leases);

/// <summary>
/// Reconstructs a selected resume branch through the existing ResumeEvidenceMerger. It never
/// concatenates raw observations or adopts only the leaf: every persisted branch segment is
/// reopened, merged with its stored checkpoint, and compared to the persisted derivation digest,
/// evidence sequence and terminal leaf before any settlement facts are produced.
/// </summary>
internal static class VerifiedResumeFacts
{
    internal static async Task<VerifiedResumeBuild> BuildAsync(
        OfficialAttemptBinding binding,
        OfficialRunExecution execution,
        OfficialSessionBinding session,
        OfficialResumeBranchRecord branch,
        LmuEvidenceStore evidence,
        CancellationToken ct = default,
        bool mergeContinuousContacts = true)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(branch);
        ArgumentNullException.ThrowIfNull(evidence);

        var layout = execution.Eligibility?.Layout
            ?? throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                "Resume settlement requires the frozen layout mapping.");
        if (branch.CareerId != binding.CareerId || branch.AttemptId != binding.AttemptId
            || branch.SessionId != session.SessionId || branch.Kind != session.Kind
            || branch.Evidence.IsDefaultOrEmpty || branch.Checkpoints.IsDefault)
            throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                "The stored resume branch does not match the bound session.");

        var leases = ImmutableArray.CreateBuilder<VerifiedArchiveLease>();
        try
        {
            var observations = new List<RealSessionObservation>(branch.Evidence.Length);
            for (var index = 0; index < branch.Evidence.Length; index++)
            {
                var reference = branch.Evidence[index];
                if (reference.Sequence != index
                    || reference.IsTerminal != (index == branch.Evidence.Length - 1)
                    || reference.Length <= 0 || string.IsNullOrWhiteSpace(reference.Sha256))
                    throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                        "The stored resume evidence sequence is invalid.");
                var archive = new LmuArchivedEvidence(
                    evidence.ArchivePathFor(execution.RunId, reference.Sha256), string.Empty,
                    reference.Sha256, reference.Length, DateTime.UtcNow);
                var lease = await VerifiedArchiveLease.OpenAsync(evidence, archive, ct).ConfigureAwait(false);
                if (execution.NativeSessionId is { } native)
                {
                    var original = execution.Checkpoint?.Sessions.SingleOrDefault(s => s.SessionId == session.SessionId)?.Evidence;
                    var knownOriginal = original?.Sha256 == reference.Sha256 && original.Length == reference.Length
                        && original.NativeSessionId == native && original.NativeLoadTimestamp == lease.Parsed.Timestamp;
                    var knownReload = execution.ResumeLoad is { } load && load.SessionId == session.SessionId
                        && load.NativeSessionId == native && load.ObservationId == branch.ObservationId
                        && load.LoadWindow.Contains(lease.Parsed.Timestamp);
                    if (!knownOriginal && !knownReload)
                    {
                        lease.Dispose();
                        throw new OfficialPersistenceException(OfficialPersistenceError.Conflict,
                            "Resume evidence has no verified association with this native load.");
                    }
                    var timestamp = lease.Parsed.Timestamp;
                    lease.Dispose();
                    lease = await VerifiedArchiveLease.OpenAsync(evidence,
                        archive with { NativeSessionId = native, NativeLoadTimestamp = timestamp }, ct).ConfigureAwait(false);
                }
                leases.Add(lease);
                observations.Add(RealSessionFactsReader.Read(lease.Xml, lease.Sha256, lease.Length));
            }

            if (branch.Checkpoints.Length != branch.Evidence.Length - 1
                || branch.LeafSha256 != branch.Evidence[^1].Sha256
                || branch.LeafLength != branch.Evidence[^1].Length)
                return Invalid("The stored resume branch leaf or checkpoint count is invalid.", leases);

            var identity = new ResumeEvidenceIdentity(binding.AttemptId.Value, session.SessionId.Value,
                session.Kind, execution.Eligibility!.ExpectedPlayerName, execution.Eligibility.ExpectedVehicleFile,
                layout.RequiredTrackData.Trim(),
                new TrackLayoutFacts(layout.LayoutKey, layout.TurnCount, layout.Source,
                    layout.RulesVersion, layout.RequiredTrackData, layout.TrackAssetId));
            var segments = observations.Select((observation, index) => new ResumeEvidenceSegment(
                observation, index == 0 ? null : new ResumeCheckpointReference(
                    branch.Checkpoints[index - 1].SaveHash,
                    branch.Checkpoints[index - 1].SessionElapsedTime))).ToImmutableArray();
            var merged = ResumeEvidenceMerger.Merge(identity, segments, mergeContinuousContacts);

            if (!merged.IsReady || merged.DerivationDigest is null
                || merged.DerivationDigest != branch.DerivationDigest
                || merged.TerminalEvidence is null
                || merged.TerminalEvidence.Sha256 != branch.LeafSha256
                || merged.TerminalEvidence.Length != branch.LeafLength
                || !merged.EvidenceReferences.SequenceEqual(branch.Evidence.Select(r =>
                    new ResumeEvidenceReference(r.Sha256, r.Length, r.Sequence, r.IsTerminal)))
                || !merged.Checkpoints.SequenceEqual(branch.Checkpoints.Select(c =>
                    new ResumeEvidenceCheckpoint(c.SaveHash, c.SessionElapsedTime,
                        c.ParentEvidenceSha256, c.ChildEvidenceSha256)))
                || merged.TerminalLaps.Length != branch.TerminalLaps
                || merged.TerminalCompletedLaps != branch.TerminalCompletedLaps
                || !branch.SafetyFactsReady
                || merged.Records.IsDefaultOrEmpty)
                return Invalid("The selected resume branch does not match its persisted derivation or safety chain.", leases);

            var terminalLease = leases[^1];
            OfficialObservedFacts terminal;
            try { terminal = OfficialEvidenceFactsReader.Read(terminalLease.Xml); }
            catch (FormatException)
            {
                return Invalid("The resume terminal evidence cannot be parsed.", leases);
            }

            var evidenceFacts = branch.Evidence.Select(reference =>
            {
                var observation = observations.FirstOrDefault(o =>
                    string.Equals(o.EvidenceSha256, reference.Sha256, StringComparison.Ordinal)
                    && o.EvidenceLength == reference.Length);
                return new VerifiedEvidenceFacts(reference.Sha256, reference.Length,
                    observation?.ReaderVersion ?? RealFactsVersions.ReaderVersion,
                    observation?.Kind, observation is not null,
                    observation?.Issues ?? ImmutableArray<RealFactsIssue>.Empty);
            }).ToImmutableArray();

            // A resumed leaf does not prove the full stream/lap history: stream counts and class
            // sector minima stay Unknown. Final-lap and cumulative driver fields remain readable.
            var goalFacts = session.Kind == SessionKind.Race
                ? OfficialGoalFactsReader.Read(terminalLease.Xml, fullHistory: false)
                : null;
            var facts = new VerifiedSettlementFacts(
                observations[^1].ReaderVersion,
                session.SessionId,
                terminal.Kind,
                terminal.CarClass,
                terminal.FinishStatus,
                terminal.ClassPosition,
                merged.TerminalCompletedLaps ?? observations[^1].LapsCompletedField ?? 0,
                merged.Records,
                evidenceFacts,
                [],
                goalFacts);
            return new VerifiedResumeBuild(facts, leases.ToImmutable());        }
        catch
        {
            foreach (var lease in leases) lease.Dispose();
            throw;
        }
    }

    private static VerifiedResumeBuild Invalid(string issue, ImmutableArray<VerifiedArchiveLease>.Builder leases)
    {
        var facts = new VerifiedSettlementFacts(
            RealFactsVersions.ReaderVersion,
            default,
            null, null, null, null, 0,
            ImmutableArray<SafetyRecord>.Empty,
            leases.Count == 0
                ? ImmutableArray<VerifiedEvidenceFacts>.Empty
                : leases.Select(l => new VerifiedEvidenceFacts(
                    l.Sha256, l.Length, RealFactsVersions.ReaderVersion, null, false,
                    ImmutableArray<RealFactsIssue>.Empty)).ToImmutableArray(),
            [VerifiedFactsIssue.UnmergedEvidenceChain]);
        return new VerifiedResumeBuild(facts, leases.ToImmutable());
    }
}

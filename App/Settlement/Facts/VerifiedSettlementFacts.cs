using System.Collections.Immutable;
using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.RealFacts;

namespace LMUPowerPack.Settlement.Facts;

/// <summary>Readiness defects from the verified-facts builder; observations remain separate.</summary>
internal enum VerifiedFactsIssue
{
    NoVerifiedEvidence,
    UnmergedEvidenceChain,
    SessionNotBound,
    ExecutionAttemptMismatch,
    MissingFrozenSetup,
    AmbiguousFrozenSetup,
    UnsupportedFrozenCarClass,
    MissingObservedCarClass,
    UnsupportedObservedCarClass,
    MissingFrozenLayout,
    EvidenceKindUnknown,
    EvidenceKindMismatch,
    RealFactsNotReady,
    GoalObservationUnavailable,
    NativeSessionMismatch
}

/// <summary>Evidence provenance retained per lease; hashes/lengths come from the opened archive.</summary>
internal sealed record VerifiedEvidenceFacts(
    string Sha256,
    long Length,
    string ReaderVersion,
    SessionKind? Kind,
    bool IsReady,
    ImmutableArray<RealFactsIssue> ReadinessIssues);

/// <summary>
/// Explicitly reviewed native-class to observed-scoring-class mapping. LMU lists the car as
/// <c>LMGT3</c> while the result XML reports the player's scoring class as <c>GT3</c>; the existing
/// <see cref="LmuSeasonContent.GridFilterName"/> vocabulary is the evidence for that exact pair.
/// This is not a general normalization: every other native value, including substrings, is rejected.
/// </summary>
internal static class ReviewedScoringClassMapping
{
    internal const string Lmgt3Native = "LMGT3";
    internal const string Gt3Observed = "GT3";

    internal static bool TryMap(string? nativeCarClass, out string observedScoringClass)
    {
        observedScoringClass = string.Empty;
        var native = nativeCarClass?.Trim();
        if (string.Equals(native, Gt3Observed, StringComparison.OrdinalIgnoreCase))
        {
            observedScoringClass = Gt3Observed;
            return true;
        }
        if (string.Equals(native, Lmgt3Native, StringComparison.OrdinalIgnoreCase)
            && string.Equals(LmuSeasonContent.GridFilterName(Lmgt3Native), Gt3Observed,
                StringComparison.Ordinal))
        {
            observedScoringClass = Gt3Observed;
            return true;
        }
        return false;
    }
}

/// <summary>
/// In-memory verified facts for one bound session. This is evidence, not settlement authority: it
/// contains no award, receipt, ledger mutation or finality inference. <see cref="CarClass"/> is the
/// observed XML class, never a substituted frozen setup value. <see cref="IsReady"/> requires
/// every structural/safety readiness check plus an explicit observed GT3 class; goal observations
/// are deliberately allowed to be missing here and become Unknown at evaluation time.
/// </summary>
internal sealed record VerifiedSettlementFacts(
    string ReaderVersion,
    SessionId SessionId,
    SessionKind? Kind,
    string? CarClass,
    string? FinishStatus,
    int? ClassPosition,
    int CompletedLapCount,
    ImmutableArray<SafetyRecord> SafetyRecords,
    ImmutableArray<VerifiedEvidenceFacts> Evidence,
    ImmutableArray<VerifiedFactsIssue> Issues,
    OfficialVerifiedGoalFacts? GoalFacts = null)
{
    public bool IsReady =>
        !Issues.IsDefault && Issues.IsEmpty
        && !Evidence.IsDefaultOrEmpty
        && Evidence.All(evidence => evidence.IsReady
            && !evidence.ReadinessIssues.IsDefault
            && evidence.ReadinessIssues.IsEmpty)
        && Kind is SessionKind.Qualifying or SessionKind.Race
        && !SafetyRecords.IsDefault
        && string.Equals(ReaderVersion, RealFactsVersions.ReaderVersion, StringComparison.Ordinal)
        && string.Equals(CarClass, "GT3", StringComparison.OrdinalIgnoreCase);

    public ImmutableArray<GoalEvidenceReference> EvidenceReferences =>
        Evidence.IsDefaultOrEmpty
            ? ImmutableArray<GoalEvidenceReference>.Empty
            : Evidence.Select(evidence => new GoalEvidenceReference(evidence.Sha256, evidence.Length))
                .ToImmutableArray();

    internal GoalEvaluationFacts ToGoalEvaluationFacts() =>
        new(Kind, FinishStatus, ClassPosition, IsReady, EvidenceReferences, GoalFacts: GoalFacts);
}

/// <summary>
/// Factory-owned, read-only handle to exactly one verified archive. The private constructor and
/// the only factory <see cref="OpenAsync"/> keep the archive's SHA-256/length inseparable from the
/// lease parsed from those exact bytes; callers cannot pair metadata from one archive with another
/// archive's document. The handle owns and disposes the underlying verified lease.
/// </summary>
internal sealed class VerifiedArchiveLease : IDisposable
{
    private readonly LmuVerifiedArchive _lease;

    private VerifiedArchiveLease(LmuArchivedEvidence archive, LmuVerifiedArchive lease)
    {
        Sha256 = archive.Sha256;
        Length = archive.Length;
        NativeSessionId = archive.NativeSessionId;
        NativeLoadTimestamp = archive.NativeLoadTimestamp;
        _lease = lease;
    }

    internal string Sha256 { get; }
    internal long Length { get; }
    internal long? NativeSessionId { get; }
    internal DateTime? NativeLoadTimestamp { get; }
    internal XDocument Xml => _lease.Xml;
    internal LmuResultDocument Parsed => _lease.Parsed;

    /// <summary>
    /// Opens the exact archive through the evidence store's hash/length/reparse verification.
    /// A metadata/bytes mismatch throws <see cref="LmuPersistenceException"/> before a handle exists.
    /// </summary>
    internal static async Task<VerifiedArchiveLease> OpenAsync(
        LmuEvidenceStore store, LmuArchivedEvidence archive, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(archive);
        var lease = await store.OpenVerifiedAsync(archive, ct).ConfigureAwait(false);
        return new VerifiedArchiveLease(archive, lease);
    }

    public void Dispose() => _lease.Dispose();
}

/// <summary>
/// Builds settlement facts from already-verified archive leases plus the frozen pre-dispatch
/// binding/setup/layout. It reuses the RealFacts reader/normalizer and never infers a final DNF or
/// appends the DNF extra 4x. Supplying bytes or a FactSource value alone cannot create authority:
/// callers must have real leases, a bound session and a frozen eligible execution.
/// </summary>
internal static class VerifiedSettlementFactsBuilder
{
    internal static VerifiedSettlementFacts Build(
        OfficialAttemptBinding binding,
        OfficialRunExecution execution,
        SessionId sessionId,
        IReadOnlyList<VerifiedArchiveLease> orderedLeases,
        bool mergeContinuousContacts = true)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(orderedLeases);

        var issues = new List<VerifiedFactsIssue>();
        var session = binding.Sessions.SingleOrDefault(candidate => candidate.SessionId == sessionId);
        if (session is null)
        {
            Add(issues, VerifiedFactsIssue.SessionNotBound);
            return EmptyFacts(sessionId, issues);
        }

        if (execution.AttemptId != binding.AttemptId)
            Add(issues, VerifiedFactsIssue.ExecutionAttemptMismatch);

        var setupSessions = execution.Setup.Sessions.Where(candidate => candidate.Kind == session.Kind).ToArray();
        if (setupSessions.Length == 0)
            Add(issues, VerifiedFactsIssue.MissingFrozenSetup);
        else if (setupSessions.Length > 1)
            Add(issues, VerifiedFactsIssue.AmbiguousFrozenSetup);

        if (!ReviewedScoringClassMapping.TryMap(execution.Setup.CarClass, out _))
            Add(issues, VerifiedFactsIssue.UnsupportedFrozenCarClass);

        var layout = FrozenLayout(execution, issues);
        if (orderedLeases.Count == 0)
            Add(issues, VerifiedFactsIssue.NoVerifiedEvidence);
        else if (orderedLeases.Count > 1)
            // Merging a resume chain is a separate contract. Never concatenate raw events or adopt
            // only the leaf while claiming a complete ordered safety sequence.
            Add(issues, VerifiedFactsIssue.UnmergedEvidenceChain);

        var evidenceFacts = ImmutableArray.CreateBuilder<VerifiedEvidenceFacts>(orderedLeases.Count);
        RealSessionFacts? terminalFacts = null;
        foreach (var lease in orderedLeases)
        {
            if (execution.NativeSessionId is { } native && (lease.NativeSessionId != native
                || lease.NativeLoadTimestamp != lease.Parsed.Timestamp))
                Add(issues, VerifiedFactsIssue.NativeSessionMismatch);
            var observation = RealSessionFactsReader.Read(
                lease.Xml, lease.Sha256, lease.Length);
            var facts = RealSessionFactsNormalizer.Normalize(observation, layout, mergeContinuousContacts);
            terminalFacts = facts;
            evidenceFacts.Add(new VerifiedEvidenceFacts(
                observation.EvidenceSha256, observation.EvidenceLength, observation.ReaderVersion,
                facts.Kind, facts.IsReady, facts.Issues));

            if (!facts.IsReady)
                Add(issues, VerifiedFactsIssue.RealFactsNotReady);
            if (facts.Kind is null)
                Add(issues, VerifiedFactsIssue.EvidenceKindUnknown);
            else if (facts.Kind != session.Kind)
                Add(issues, VerifiedFactsIssue.EvidenceKindMismatch);
        }

        GoalObservation? observationFacts = null;
        var terminalLease = orderedLeases.Count == 0 ? null : orderedLeases[^1];
        if (terminalLease is not null)
        {
            try
            {
                var observed = OfficialEvidenceFactsReader.Read(terminalLease.Xml);
                observationFacts = new GoalObservation(
                    observed.FinishStatus, observed.ClassPosition, observed.CarClass);
            }
            catch (FormatException)
            {
                Add(issues, VerifiedFactsIssue.GoalObservationUnavailable);
            }
        }

        var observedCarClass = observationFacts?.CarClass;
        if (string.IsNullOrWhiteSpace(observedCarClass))
            Add(issues, VerifiedFactsIssue.MissingObservedCarClass);
        else if (!string.Equals(observedCarClass, "GT3", StringComparison.OrdinalIgnoreCase))
            Add(issues, VerifiedFactsIssue.UnsupportedObservedCarClass);

        var single = orderedLeases.Count == 1 && terminalFacts is { IsReady: true } factsReady
            && factsReady.Kind == session.Kind
            ? factsReady
            : null;
        // Race-only measurement facts. They are evidence for individual goals, never part of the
        // safety readiness decision above.
        var goalFacts = session.Kind == SessionKind.Race && terminalLease is not null
            ? OfficialGoalFactsReader.Read(terminalLease.Xml)
            : null;
        return new VerifiedSettlementFacts(
            terminalFacts?.ReaderVersion ?? RealFactsVersions.ReaderVersion,
            sessionId,
            terminalFacts?.Kind,
            observedCarClass,
            observationFacts?.FinishStatus,
            observationFacts?.ClassPosition,
            single?.CompletedLapCount ?? 0,
            single?.SafetyRecords ?? ImmutableArray<SafetyRecord>.Empty,
            evidenceFacts.ToImmutable(),
            issues.ToImmutableArray(),
            goalFacts);
    }

    private static TrackLayoutFacts? FrozenLayout(
        OfficialRunExecution execution, List<VerifiedFactsIssue> issues)
    {
        if (execution.Eligibility?.Layout is not { } layout)
        {
            Add(issues, VerifiedFactsIssue.MissingFrozenLayout);
            return null;
        }
        return new TrackLayoutFacts(layout.LayoutKey, layout.TurnCount, layout.Source,
            layout.RulesVersion, layout.RequiredTrackData, layout.TrackAssetId);
    }

    private static VerifiedSettlementFacts EmptyFacts(
        SessionId sessionId, List<VerifiedFactsIssue> issues) =>
        new(RealFactsVersions.ReaderVersion, sessionId, null, null, null, null, 0,
            ImmutableArray<SafetyRecord>.Empty, ImmutableArray<VerifiedEvidenceFacts>.Empty,
            issues.ToImmutableArray());

    private sealed record GoalObservation(string? FinishStatus, int? ClassPosition, string? CarClass);

    private static void Add(List<VerifiedFactsIssue> issues, VerifiedFactsIssue issue)
    {
        if (!issues.Contains(issue)) issues.Add(issue);
    }
}

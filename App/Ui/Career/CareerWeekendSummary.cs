using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.App.Ui.Career;

public sealed record CareerWeekendSummary(CareerId CareerId, AttemptId AttemptId, string Title,
    DateTime CompletedAtUtc, ResultState Outcome, ImmutableArray<SessionResultRow> Sessions)
{
    public static CareerWeekendSummary? Build(CareerDetail? career,
        IReadOnlyList<LmuSessionHistoryEntry> history, AttemptId attempt)
    {
        var audit = career?.Audits.Where(a => a.AttemptId == attempt).OrderByDescending(a => a.CompletedAtUtc).FirstOrDefault();
        if (career is null || audit is null || career.Summary.SyntheticFixture) return null;
        var terminal = career.Receipts.FirstOrDefault(r => r.RequestFingerprint == audit.TerminalReceiptFingerprint);
        var sessionKeys = terminal?.RunId is { } runId
            ? career.Receipts.Where(r => r.RunId == runId).Select(r => "receipt:" + r.SessionId.Value).ToHashSet(StringComparer.Ordinal)
            : null;
        var sessions = CareerResultsProjection.Build(career, history, null, null)
            .Where(r => r.AttemptId == attempt && r.Settled && (sessionKeys is null || sessionKeys.Contains(r.Key)))
            .OrderBy(r => r.Kind).ToImmutableArray();
        if (sessions.IsEmpty) return null;
        return new(career.Summary.CareerId, attempt, sessions[0].Title, audit.CompletedAtUtc, audit.Outcome, sessions);
    }
}

/// <summary>Session-only notifications: seed existing audits, then announce each newly completed weekend once.</summary>
public sealed class CareerWeekendSummaryNotices
{
    private readonly Dictionary<CareerId, HashSet<string>> _known = [];
    private readonly Dictionary<CareerId, AttemptId> _pending = [];

    public void Observe(CareerDetail detail)
    {
        if (!_known.TryGetValue(detail.Summary.CareerId, out var known))
        {
            _known[detail.Summary.CareerId] = detail.Audits.Select(a => a.AuditId).ToHashSet(StringComparer.Ordinal);
            return;
        }
        foreach (var audit in detail.Audits.OrderBy(a => a.CompletedAtUtc))
            if (known.Add(audit.AuditId))
                _pending[detail.Summary.CareerId] = audit.AttemptId;
    }

    public AttemptId? Pending(CareerId career) => _pending.TryGetValue(career, out var attempt) ? attempt : null;
    public void Dismiss(CareerId career, AttemptId attempt)
    {
        if (Pending(career) == attempt) _pending.Remove(career);
    }
}

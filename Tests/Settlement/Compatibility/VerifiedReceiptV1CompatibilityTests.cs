using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Compatibility;

/// <summary>
/// Pins the exact legacy verified-receipt fingerprint and facts digest captured before the v2
/// measurement-facts schema existed. Adding GoalPredicate parameters or optional receipt facts must
/// never move these values for an existing v1 receipt.
/// </summary>
public sealed class VerifiedReceiptV1CompatibilityTests
{
    [Fact]
    public void V1_receipt_fingerprint_and_facts_digest_stay_byte_stable()
    {
        var receipt = new OfficialVerifiedSettlementReceipt(
            "official-verified-receipt-v1", new Guid("11111111-1111-1111-1111-111111111111"), "",
            FactSource.VerifiedLmu, new CareerId("career"), new EventId("event"), new AttemptId("attempt"),
            new StageId("stage"), new SessionId("session"), SessionKind.Race, "rules-v0.5",
            new string('A', 64), new string('B', 64), new string('C', 64), "review", new string('D', 64), 2,
            [new OfficialVerifiedEvidenceRef(new string('E', 64), 100, "lmu-real-facts-v1")],
            new string('F', 64),
            [new SafetyRecord(SafetyRecordKind.Corner), new SafetyRecord(SafetyRecordKind.X)],
            false, true, 2,
            [new OfficialVerifiedGoalOutcome(new StableGoalId("goal"), GoalPredicate.ClassPositionAtMost(3),
                "Met", "ClassPositionAtMostMet", 2)],
            [new StableGoalId("goal")], ResultState.Finished, new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc),
            [new OfficialSessionBinding(new SessionId("session"), SessionKind.Race)],
            null, null, null);

        Assert.Equal("0331CA7EB47EB68BA0436CB6E02517CFF702026CB1FD228C5FF5E1935FE5DA65",
            OfficialVerifiedFingerprints.Receipt(receipt));
        Assert.Equal("0FFFFE2F076E3CED744A6E3E647EE5770716DFEEDC6E9CE7617CAFF79E81B45C",
            OfficialVerifiedFingerprints.FactsDigest(SessionKind.Race, receipt.SafetyRecords,
                false, true, 2));
    }

    [Fact]
    public void V2_fingerprint_and_facts_digest_include_measurement_facts()
    {
        var facts = new OfficialVerifiedGoalFacts(
            OfficialVerifiedGoalFacts.GoalFactsVersion,
            4,
            [
                new OfficialVerifiedGoalSector(1, 10, 10, true),
                new OfficialVerifiedGoalSector(2, 20, 19, true),
                new OfficialVerifiedGoalSector(3, 30, 29, true)
            ],
            0, 0, 1, 0.1, 0.2);
        var receipt = new OfficialVerifiedSettlementReceipt(
            "official-verified-receipt-v2", new Guid("11111111-1111-1111-1111-111111111111"), "",
            FactSource.VerifiedLmu, new CareerId("career"), new EventId("event"), new AttemptId("attempt"),
            new StageId("stage"), new SessionId("session"), SessionKind.Race, "rules-v0.5",
            new string('A', 64), new string('B', 64), new string('C', 64), "review", new string('D', 64), 2,
            [new OfficialVerifiedEvidenceRef(new string('E', 64), 100, "lmu-real-facts-v1")],
            new string('F', 64),
            [new SafetyRecord(SafetyRecordKind.Corner), new SafetyRecord(SafetyRecordKind.X)],
            false, true, 2,
            [new OfficialVerifiedGoalOutcome(new StableGoalId("goal"), GoalPredicate.ClassPositionAtMost(3),
                "Met", "ClassPositionAtMostMet", 2)],
            [new StableGoalId("goal")], ResultState.Finished, new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc),
            [new OfficialSessionBinding(new SessionId("session"), SessionKind.Race)],
            null, null, null, facts);

        var fingerprint = OfficialVerifiedFingerprints.Receipt(receipt);
        var digest = OfficialVerifiedFingerprints.FactsDigest(SessionKind.Race, receipt.SafetyRecords,
            false, true, 2, facts);
        Assert.NotEqual("0331CA7EB47EB68BA0436CB6E02517CFF702026CB1FD228C5FF5E1935FE5DA65", fingerprint);
        Assert.NotEqual("0FFFFE2F076E3CED744A6E3E647EE5770716DFEEDC6E9CE7617CAFF79E81B45C", digest);
        Assert.NotEqual(digest, OfficialVerifiedFingerprints.FactsDigest(SessionKind.Race,
            receipt.SafetyRecords, false, true, 2));
    }
}

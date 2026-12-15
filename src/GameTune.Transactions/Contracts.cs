using System.Collections.Immutable;

namespace GameTune.Transactions;

public enum OperationId { FramePacing = 1, BackgroundWork = 2 }
public enum MockValue { Missing, PacingStandard, PacingSteady, WorkNormal, WorkQuiet }
public enum OperationRisk { Low, Moderate }
public enum VerificationMethod { ExactStampedReadBack = 1 }
public enum FixturePlatform { Unknown, SyntheticWindows }
public enum FixtureAdapter { Unknown, SyntheticAdapter }

public sealed record FixtureFacts(
    FixturePlatform Platform, int Build, FixtureAdapter Adapter,
    bool? Stable, bool? OnExternalPower, bool? ConflictPresent);

public sealed record Compatibility(
    FixturePlatform Platform, int Build, FixtureAdapter Adapter, bool RequiresExternalPower)
{
    public bool AllowsApply(FixtureFacts facts) =>
        AllowsInverse(facts) && facts.Stable is true && facts.ConflictPresent is false &&
        (!RequiresExternalPower || facts.OnExternalPower is true);

    // Exact fixture restoration does not require the health or power conditions that gate apply.
    public bool AllowsInverse(FixtureFacts facts) =>
        facts.Platform == Platform && facts.Build == Build && facts.Adapter == Adapter;
}

public sealed record OperationRule(
    OperationId Id, int Version, int Order, OperationRisk Risk, Compatibility Compatibility,
    VerificationMethod Verification, bool RequiresReboot, ImmutableArray<MockValue> Targets)
{
    internal bool SupportsImage(MockValue value) => value == MockValue.Missing || Targets.Contains(value);
}

public static class OperationRegistry
{
    // These names and compatibility facts describe fixture slots, not host settings.
    public static ImmutableArray<OperationRule> Rules { get; } =
    [
        new(OperationId.FramePacing, 1, 1, OperationRisk.Low,
            new(FixturePlatform.SyntheticWindows, 1, FixtureAdapter.SyntheticAdapter, false),
            VerificationMethod.ExactStampedReadBack, false, [MockValue.PacingStandard, MockValue.PacingSteady]),
        new(OperationId.BackgroundWork, 1, 2, OperationRisk.Moderate,
            new(FixturePlatform.SyntheticWindows, 1, FixtureAdapter.SyntheticAdapter, true),
            VerificationMethod.ExactStampedReadBack, false, [MockValue.WorkNormal, MockValue.WorkQuiet])
    ];

    internal static OperationRule? Find(OperationId id) => Rules.FirstOrDefault(rule => rule.Id == id);
}

public readonly record struct FixtureIdentity(Guid ScopeId, Guid OwnerId);
public readonly record struct OperationRequest(OperationId Operation, MockValue Target);

public enum TransactionCommand { Inspect = 1, Apply, Reconcile, Rollback }

[Flags]
public enum ModeledPermissions { None = 0, Inspect = 1, Apply = 2, Reconcile = 4, Rollback = 8 }

public sealed record TransactionRequest(
    int Version, FixtureIdentity Fixture, TransactionCommand Command,
    Guid? TransactionId, ImmutableArray<OperationRequest> Operations, bool CompensateOnKnownRejection = false)
{
    public const int CurrentVersion = 1;

    internal bool IsWellFormed()
    {
        if (Version != CurrentVersion || Fixture.ScopeId == Guid.Empty || Fixture.OwnerId == Guid.Empty ||
            Operations.IsDefault || Operations.Length > OperationRegistry.Rules.Length)
            return false;

        if (CompensateOnKnownRejection && Command != TransactionCommand.Apply)
            return false;

        switch (Command)
        {
            case TransactionCommand.Inspect:
            case TransactionCommand.Reconcile:
                return TransactionId is null && Operations.IsEmpty;
            case TransactionCommand.Rollback:
                return TransactionId is Guid id && id != Guid.Empty && Operations.IsEmpty;
            case TransactionCommand.Apply:
                return TransactionId is null && !Operations.IsEmpty &&
                    Operations.Select(operation => operation.Operation).Distinct().Count() == Operations.Length &&
                    Operations.All(operation => OperationRegistry.Find(operation.Operation)?.Targets
                        .Contains(operation.Target) == true);
            default:
                return false;
        }
    }

    internal bool Matches(TransactionRequest other) =>
        Version == other.Version && Fixture == other.Fixture && Command == other.Command &&
        TransactionId == other.TransactionId && CompensateOnKnownRejection == other.CompensateOnKnownRejection &&
        Operations.SequenceEqual(other.Operations);
}

public enum TransactionPhase
{
    Applying = 1, Verified, RecoveryAvailable, RollingBack, RolledBack, NoChange, NeedsReview
}

public enum TransactionStatus
{
    Inspected, Ready, Verified, RecoveryAvailable, RollbackPending, RolledBack, NoChange, NeedsReview,
    ApplyRejected, Compensated,
    InvalidRequest, AuthorizationDenied, Incompatible, Busy, MissingStorage, CorruptStorage,
    UnsafeStorage, StorageFull, StorageDenied, StorageUnavailable, NotCurrent, Blocked
}

public sealed record TransactionResult(TransactionStatus Status, Guid? TransactionId = null, TransactionPhase? JournalPhase = null)
{
    public bool UsesTemporaryFixture => true;
    public bool UsesModeledAuthorization => true;
}

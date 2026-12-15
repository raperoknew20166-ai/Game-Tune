namespace GameTune.Transactions;

public readonly record struct ModeledGrant(Guid SessionId, Guid Nonce);

// Trusted fixture-side input only. This type does not authenticate any OS principal.
public sealed class ModeledAuthority(FixtureIdentity fixture, ModeledPermissions permissions)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly Guid _session = Guid.NewGuid();
    private readonly object _gate = new();
    private IssuedGrant? _pending;

    public FixtureIdentity Fixture { get; } = fixture;

    internal TimeProvider Clock { private get; init; } = TimeProvider.System;

    public ModeledGrant? Authorize(TransactionRequest? request, bool explicitConsent = false)
    {
        const ModeledPermissions known = ModeledPermissions.Inspect | ModeledPermissions.Apply |
            ModeledPermissions.Reconcile | ModeledPermissions.Rollback;
        if ((permissions & ~known) != 0 || request is null || !request.IsWellFormed() || request.Fixture != Fixture)
            return null;

        var required = request.Command switch
        {
            TransactionCommand.Inspect => ModeledPermissions.Inspect,
            TransactionCommand.Apply when explicitConsent && request.CompensateOnKnownRejection =>
                ModeledPermissions.Apply | ModeledPermissions.Rollback,
            TransactionCommand.Apply when explicitConsent => ModeledPermissions.Apply,
            TransactionCommand.Reconcile => ModeledPermissions.Reconcile,
            TransactionCommand.Rollback when explicitConsent => ModeledPermissions.Rollback,
            _ => ModeledPermissions.None
        };
        if (required == ModeledPermissions.None || (permissions & required) != required)
            return null;

        lock (_gate)
        {
            var grant = new ModeledGrant(_session, Guid.NewGuid());
            _pending = new(grant, request, Clock.GetTimestamp());
            return grant;
        }
    }

    internal bool Consume(TransactionRequest request, ModeledGrant grant)
    {
        lock (_gate)
        {
            if (_pending is not { } issued || grant != issued.Grant)
                return false;

            _pending = null;
            var elapsed = Clock.GetElapsedTime(issued.Timestamp);
            return elapsed >= TimeSpan.Zero && elapsed < Lifetime && issued.Request.Matches(request);
        }
    }

    private sealed record IssuedGrant(ModeledGrant Grant, TransactionRequest Request, long Timestamp);
}

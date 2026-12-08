using BuildSystem.Agent.Tools;

namespace BuildSystem.Agent;

public sealed partial class AgentJournal
{
    private void InitializePreparedTargetCreationPins() => Execute("""
        CREATE TABLE IF NOT EXISTS target_creation_prepared_pins(
            permit TEXT NOT NULL PRIMARY KEY REFERENCES target_creation_permit_bindings(permit) ON DELETE RESTRICT,
            reserved_bytes INTEGER NOT NULL CHECK(typeof(reserved_bytes)='integer' AND reserved_bytes>0));
        CREATE TRIGGER IF NOT EXISTS target_creation_prepared_pins_no_update
            BEFORE UPDATE ON target_creation_prepared_pins
            BEGIN SELECT RAISE(ABORT,'Prepared target creation pins are immutable.'); END;
        CREATE TRIGGER IF NOT EXISTS target_creation_prepared_pins_no_delete
            BEFORE DELETE ON target_creation_prepared_pins
            BEGIN SELECT RAISE(ABORT,'Prepared target creation pins are immutable.'); END;
        """);

    private long? ReadPreparedBudget(Guid permitId)
    {
        using var command = Command("SELECT reserved_bytes FROM target_creation_prepared_pins WHERE permit=$0", permitId.ToString());
        return command.ExecuteScalar() switch
        {
            null => null,
            long bytes when bytes > 0 => bytes,
            _ => throw new InvalidOperationException("Invalid persisted prepared database budget.")
        };
    }

    /// <summary>Pins the prepared mode and budget atomically with a new local permit binding.
    /// Call only after verified mode-aware transport; this method grants no authority.</summary>
    public TargetCreationPermitBindingReceipt SavePreparedTargetCreationPermitBinding(
        TargetCreationIntent intent, TargetCreationPermitBinding binding, long reservedBytes)
    {
        ValidateTargetCreationIntent(intent);
        _ = SqlPreparedDatabaseCreationPlan.Create(intent.ReservationId, reservedBytes);
        if (binding?.CredentialId is null || binding.EndpointMappingId is null)
            throw new ArgumentException("Prepared target creation requires credential and endpoint pins.", nameof(binding));
        return SaveTargetCreationPermitBindingCore(intent, binding, reservedBytes);
    }

    /// <summary>Consumes the shared attempt slot for prepared mode. A replay is never a new receipt.
    /// The caller must separately obtain and verify a fresh server claim before any write.</summary>
    public TargetCreationAttemptReceipt TryBeginPreparedTargetCreation(TargetCreationPermitBinding binding,
        long expectedRevision, long reservedBytes)
    {
        if (!ValidTargetCreationPermitBinding(binding) || binding.CredentialId is null || reservedBytes <= 0)
            throw new ArgumentException("Invalid prepared target creation binding or budget.");
        return BeginTargetCreationCore(binding.OperationId, expectedRevision, binding.AttemptId, binding, reservedBytes);
    }
}

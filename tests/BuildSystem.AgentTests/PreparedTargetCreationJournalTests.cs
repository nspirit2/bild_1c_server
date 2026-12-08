using BuildSystem.Agent;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class PreparedTargetCreationJournalTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "prepared-journal-tests", Guid.NewGuid().ToString("N"));
    private const long Budget = 32L * 1024 * 1024;

    private static (TargetCreationIntent Intent, TargetCreationPermitBinding Binding) Fixture()
    {
        var reservation = Guid.NewGuid();
        var name = "bs_test_" + reservation.ToString("N");
        var intent = new TargetCreationIntent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 42, reservation,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), name, name);
        var issued = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        var binding = new TargetCreationPermitBinding(Guid.NewGuid(), intent.OperationId, Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), issued, issued.AddMinutes(5))
        { CredentialId = Guid.NewGuid(), EndpointMappingId = Guid.NewGuid() };
        return (intent, binding);
    }

    [Fact]
    public void Prepared_attempt_rejects_mode_and_budget_drift_and_cannot_restart()
    {
        var (intent, binding) = Fixture();
        using (var journal = new AgentJournal(directory))
        {
            var initial = journal.SaveTargetCreationIntent(intent);
            Assert.True(journal.SavePreparedTargetCreationPermitBinding(intent, binding, Budget).NewlyRecorded);
            Assert.Throws<InvalidOperationException>(() => journal.SaveTargetCreationPermitBinding(intent, binding));
            Assert.Throws<InvalidOperationException>(() => journal.TryBeginTargetCreation(intent.OperationId, 1, binding.AttemptId));
            Assert.Throws<InvalidOperationException>(() => journal.TryBeginPreparedTargetCreation(binding, 1, Budget + 1));
            Assert.Throws<InvalidOperationException>(() => journal.TryBeginPreparedTargetCreation(binding with { CredentialId = Guid.NewGuid() }, 1, Budget));
            Assert.Equal(initial, journal.GetTargetCreationIntent(intent.OperationId));
            var begun = journal.TryBeginPreparedTargetCreation(binding, 1, Budget);
            Assert.True(begun.NewlyRecorded);
            Assert.Equal(TargetCreationState.CreationInFlight, begun.Record.State);
        }
        using var reopened = new AgentJournal(directory);
        Assert.False(reopened.SavePreparedTargetCreationPermitBinding(intent, binding, Budget).NewlyRecorded);
        Assert.False(reopened.TryBeginPreparedTargetCreation(binding, 1, Budget).NewlyRecorded);
        Assert.Throws<InvalidOperationException>(() => reopened.TryBeginTargetCreation(intent.OperationId, 1, binding.AttemptId));
    }

    [Fact]
    public void Legacy_binding_cannot_be_upgraded_to_prepared_mode()
    {
        var (intent, binding) = Fixture();
        using var journal = new AgentJournal(directory);
        journal.SaveTargetCreationIntent(intent);
        journal.SaveTargetCreationPermitBinding(intent, binding);
        Assert.Throws<InvalidOperationException>(() => journal.SavePreparedTargetCreationPermitBinding(intent, binding, Budget));
        Assert.Throws<InvalidOperationException>(() => journal.TryBeginPreparedTargetCreation(binding, 1, Budget));
        Assert.True(journal.TryBeginTargetCreation(intent.OperationId, 1, binding.AttemptId).NewlyRecorded);
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
}

using BuildSystem.Agent;
using BuildSystem.Agent.Execution;
using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class PreparedRegistrationObserverChainTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("summary-id")]
    [InlineData("info-id")]
    [InlineData("server")]
    [InlineData("database")]
    [InlineData("jobs")]
    [InlineData("version")]
    [InlineData("claim")]
    [InlineData("truncated")]
    public async Task Summary_and_info_must_agree_under_the_same_physical_cluster(string mode)
    {
        var reservation = Guid.NewGuid();
        var name = $"bs_test_{reservation:N}";
        var intent = new TargetCreationIntent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 42, reservation,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), name, name);
        var options = new TargetCreationTrustedAdapterOptions
        {
            Enabled = true, ExclusiveNamespaceConfirmed = true, TrustedAgentId = Guid.NewGuid(),
            CanonicalClusterId = intent.CanonicalClusterId, RacClusterId = Guid.NewGuid(),
            CanonicalSqlServerId = intent.CanonicalSqlServerId, EndpointMappingId = Guid.NewGuid(),
            RacObservationMappingId = Guid.NewGuid(), SqlObservationMappingId = Guid.NewGuid(),
            TrustedRacToolId = "offline-rac", RacEndpoint = "offline.example:1545", SqlServer = "sql.example",
            WorkingDirectory = Path.GetFullPath(Path.GetTempPath()), ExpectedSqlMachineName = "offline"
        };
        var scope = new InfobaseRegistrationReadbackScope(intent.OperationId, intent.FencingToken,
            intent.TargetIncarnationId, reservation, intent.CanonicalClusterId, intent.CanonicalSqlServerId,
            options.RacObservationMappingId, options.SqlObservationMappingId, Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), name, options.SqlServer, name);
        var summaryId = mode == "summary-id" ? Guid.NewGuid() : scope.InfobaseId;
        var info = InfobaseRegistrationObservedProfileTests.Output(scope with
        {
            InfobaseId = mode == "info-id" ? Guid.NewGuid() : scope.InfobaseId,
            ExpectedSqlServer = mode == "server" ? "another.example" : options.SqlServer,
            ExpectedDatabaseName = mode == "database" ? "another" : name
        });
        if (mode == "jobs") info = info.Replace("scheduled-jobs-deny: on", "scheduled-jobs-deny: off");
        var runner = new Runner($"infobase: {summaryId:D}\nname: {name}\n", info, mode == "truncated");
        PreparedSqlTrustedObservers Create() => new(options, runner, intent, new("observer", "test-password"),
            mode == "version" ? "8.3.22.2558" : "8.3.22.2557");
        if (mode == "version")
        {
            Assert.Throws<InfobaseRegistrationObserverException>(Create);
            Assert.Empty(runner.Commands);
            return;
        }
        var observers = Create();
        Task Read() => observers.DemandRacRegistrationAsync(scope.AttemptId,
            mode == "claim" ? Guid.Empty : scope.ClaimId, scope.InfobaseId, default);
        if (mode == "valid") await Read();
        else if (mode == "summary-id") await Assert.ThrowsAsync<TargetCreationTrustedAdapterException>(Read);
        else await Assert.ThrowsAsync<InfobaseRegistrationObserverException>(Read);
        Assert.Equal(mode is "summary-id" or "claim" ? 1 : 2, runner.Commands.Count);
        Assert.Equal("summary", runner.Commands[0].Arguments[1].Value);
        foreach (var command in runner.Commands)
        {
            Assert.Contains(command.Arguments, a => a.Value == $"--cluster={options.RacClusterId:D}");
            Assert.Equal(options.RacEndpoint, command.Arguments.Last().Value);
            Assert.DoesNotContain(command.Arguments, a => a.Value is "create" or "update" or "drop");
        }
        if (runner.Commands.Count == 2)
        {
            Assert.Equal("info", runner.Commands[1].Arguments[1].Value);
            Assert.Contains(runner.Commands[1].Arguments, a => a.Value == $"--infobase={scope.InfobaseId:D}");
        }
    }

    private sealed class Runner(string summary, string info, bool truncated) : IProcessRunner
    {
        public List<ProcessCommand> Commands { get; } = [];
        public async Task<ProcessResult> RunAsync(ProcessCommand command, Func<ProcessOutput, Task>? onOutput = null,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            await onOutput!(new(ProcessOutputStream.StandardOutput, Commands.Count == 1 ? summary : info));
            return new(123, 0, ProcessCompletion.Exited, truncated && Commands.Count == 2);
        }
    }
}

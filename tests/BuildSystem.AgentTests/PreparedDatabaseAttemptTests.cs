using BuildSystem.Agent.Tools;
using Xunit;

namespace BuildSystem.AgentTests;

public sealed class PreparedDatabaseAttemptTests
{
    [Fact]
    public async Task Valid_attempt_creates_and_registers_once_under_the_same_hold()
    {
        var attempt = new Attempt();
        Assert.Equal<Guid?>(attempt.Acknowledgement, await attempt.RunAsync());

        Assert.Equal(1, attempt.BeginCalls);
        Assert.Equal(attempt.Binding, attempt.BegunBinding);
        Assert.Same(attempt.Plan, attempt.CreatedPlan);
        Assert.NotEqual(Guid.Empty, attempt.Marker);
        Assert.NotEqual(Guid.Empty, attempt.ObservedReadId);
        Assert.NotEqual(attempt.CreatedEvidence!.ReadId, attempt.ObservedReadId);
        Assert.Equal(1, attempt.CreateCalls);
        Assert.Equal(1, attempt.RegisterCalls);
        Assert.Same(attempt.Deadline, attempt.CreateDeadline);
        Assert.Same(attempt.Deadline, attempt.RegisterDeadline);
        var recipe = Assert.IsType<RacInfobaseCreationCommandRecipe>(attempt.RegisteredRecipe);
        Assert.Equal(attempt.Binding.Scope, recipe.Scope);
        Assert.Equal(attempt.Plan.DatabaseName, recipe.GeneratedName);
        Assert.False(recipe.Executable);
        Assert.DoesNotContain(recipe.Command.Arguments, a => a.Value == "--create-database");
        Assert.Contains(recipe.Command.Arguments, a => a.Value == "--scheduled-jobs-deny=on");
        Assert.Equal(new[] { "begin", "paired-absence", "create", "rac-absence", "observe", "rights-before", "register", "rights-after", "rac-readback", "observe", "dispose" },
            attempt.Events.Where(e => e != "current"));
        var createIndex = attempt.Events.IndexOf("create");
        var registerIndex = attempt.Events.IndexOf("register");
        Assert.Contains("current", attempt.Events.Take(createIndex));
        Assert.Contains("current", attempt.Events.Skip(createIndex + 1).Take(registerIndex - createIndex - 1));
        AssertDisposedOnce(attempt);
    }

    [Theory]
    [InlineData("create", 0)]
    [InlineData("register", 1)]
    [InlineData("rac-readback", 1)]
    public async Task Ambiguous_write_is_not_retried_or_followed_by_another_write(string failure, int registrations)
    {
        var attempt = new Attempt { FailAt = failure };
        Assert.Null(await attempt.RunAsync());
        Assert.Equal(1, attempt.BeginCalls);
        Assert.Equal(1, attempt.CreateCalls);
        Assert.Equal(registrations, attempt.RegisterCalls);
        AssertDisposedOnce(attempt);
    }

    [Theory]
    [InlineData("rights-before", 0)]
    [InlineData("rights-after", 1)]
    public async Task Failed_rights_check_suppresses_ack_and_never_retries(string failure, int registrations)
    {
        var attempt = new Attempt { FailAt = failure };
        Assert.Null(await attempt.RunAsync());
        Assert.Equal(1, attempt.CreateCalls);
        Assert.Equal(registrations, attempt.RegisterCalls);
        Assert.Equal(1, attempt.Events.Count(e => e == "observe"));
        Assert.Equal(failure, attempt.Events[^2]);
        AssertDisposedOnce(attempt);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    public async Task Cancellation_during_rights_probe_blocks_launch_or_ack(int cancelAt, int registrations)
    {
        using var cts = new CancellationTokenSource();
        int checks = 0, calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PreparedDatabasePhysicalHold.WithRightsChecksAsync(
            _ => Task.CompletedTask, _ =>
            {
                if (++checks == cancelAt) cts.Cancel();
                return Task.CompletedTask;
            }, _ => { calls++; return Task.FromResult(Guid.NewGuid()); }, cts.Token));
        Assert.Equal(cancelAt, checks);
        Assert.Equal(registrations, calls);
    }

    [Fact]
    public async Task Lost_hold_after_create_prevents_registration()
    {
        var attempt = new Attempt { LoseAfterCreate = true };
        Assert.Null(await attempt.RunAsync());
        Assert.Equal(1, attempt.CreateCalls);
        Assert.Equal(0, attempt.RegisterCalls);
        Assert.Contains("lost", attempt.Events);
        AssertDisposedOnce(attempt);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("created-marker")]
    [InlineData("observed-marker")]
    [InlineData("file-growth")]
    public async Task Mismatched_target_or_evidence_fails_closed(string mismatch)
    {
        var attempt = new Attempt { Mismatch = mismatch };
        Assert.Null(await attempt.RunAsync());
        Assert.Equal(mismatch == "hold" ? 0 : 1, attempt.CreateCalls);
        Assert.Equal(0, attempt.RegisterCalls);
        AssertDisposedOnce(attempt);
    }

    [Fact]
    public async Task Rac_ack_is_not_reported_if_file_growth_drifts_after_registration()
    {
        var attempt = new Attempt { Mismatch = "post-registration-growth" };
        Assert.Null(await attempt.RunAsync());
        Assert.Equal(1, attempt.CreateCalls);
        Assert.Equal(1, attempt.RegisterCalls);
        Assert.Equal(2, attempt.Events.Count(e => e == "observe"));
        AssertDisposedOnce(attempt);
    }

    [Fact]
    public async Task Empty_rac_acknowledgement_is_not_success()
    {
        var attempt = new Attempt { Acknowledgement = Guid.Empty };
        Assert.Null(await attempt.RunAsync());
        Assert.Equal(1, attempt.RegisterCalls);
        AssertDisposedOnce(attempt);
    }

    [Fact]
    public async Task Failed_disposal_does_not_report_success()
    {
        var attempt = new Attempt { FailAt = "dispose" };
        Assert.Null(await attempt.RunAsync());
        Assert.Equal(1, attempt.RegisterCalls);
        AssertDisposedOnce(attempt);
    }

    private static void AssertDisposedOnce(Attempt attempt)
    {
        Assert.Equal(1, attempt.DisposeCalls);
        Assert.Equal("dispose", attempt.Events[^1]);
    }

    private sealed class Attempt : IPreparedDatabaseAttemptSource, IPreparedDatabaseAttemptHold
    {
        private readonly RacInfobaseCreationRecipe builder;
        private static readonly RacInfobaseCreationCredentials Credentials = new("cluster-user", "cluster-password", "db-user", "db-password");
        public SqlPreparedDatabaseBinding Binding { get; }
        SqlPreparedDatabaseBinding IPreparedDatabaseAttemptHold.Binding => Mismatch == "hold"
            ? Binding with { Scope = Binding.Scope with { AttemptId = Guid.NewGuid() } }
            : Binding;
        public SqlPreparedDatabaseCreationPlan Plan { get; }
        public ProcessLaunchDeadline Deadline { get; } = new(TimeProvider.System,
            TimeProvider.System.GetTimestamp(), TimeSpan.FromMinutes(5));
        public List<string> Events { get; } = [];
        public Guid Acknowledgement { get; init; } = Guid.NewGuid();
        public string? FailAt { get; init; }
        public string? Mismatch { get; init; }
        public bool LoseAfterCreate { get; init; }
        public int BeginCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public int RegisterCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public SqlPreparedDatabaseBinding? BegunBinding { get; private set; }
        public SqlPreparedDatabaseCreationPlan? CreatedPlan { get; private set; }
        public Guid Marker { get; private set; }
        public Guid ObservedReadId { get; private set; }
        public SqlPreparedDatabaseEvidence? CreatedEvidence { get; private set; }
        public RacInfobaseCreationCommandRecipe? RegisteredRecipe { get; private set; }
        public ProcessLaunchDeadline? CreateDeadline { get; private set; }
        public ProcessLaunchDeadline? RegisterDeadline { get; private set; }

        public Attempt()
        {
            var scope = new RacInfobaseCreationScope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            Plan = SqlPreparedDatabaseCreationPlan.Create(scope.ReservationId, 16 * 1024 * 1024);
            Binding = new(scope, Plan.ReservedBytes);
            builder = new(new RacInfobaseCreationRecipeOptions
            {
                TrustedRacToolId = "offline-rac", CanonicalClusterId = scope.CanonicalClusterId,
                RacClusterId = Guid.NewGuid(), CanonicalSqlServerId = scope.CanonicalSqlServerId,
                EndpointMappingId = scope.EndpointMappingId, Endpoint = "rac.example:1545", SqlServer = "sql.example",
                WorkingDirectory = Path.GetFullPath(Path.GetTempPath()), Timeout = TimeSpan.FromSeconds(5),
                Enabled = true, ExclusiveNamespaceConfirmed = true
            });
        }

        public Task<Guid?> RunAsync() => PreparedDatabaseAttempt.RunAsync(this, Binding, Plan, builder, Credentials, Deadline, CancellationToken.None);

        public Task<IPreparedDatabaseAttemptHold> BeginOnceAsync(SqlPreparedDatabaseBinding binding, CancellationToken ct)
        {
            BeginCalls++;
            BegunBinding = binding;
            Events.Add("begin");
            return Task.FromResult<IPreparedDatabaseAttemptHold>(this);
        }

        public Task DemandCurrentAsync(CancellationToken ct)
        {
            Events.Add("current");
            if (LoseAfterCreate && CreateCalls != 0)
            {
                Events.Add("lost");
                return Task.FromException(new InvalidOperationException("Hold lost."));
            }
            return Task.CompletedTask;
        }

        public Task DemandPairedAbsenceAsync(CancellationToken ct)
        {
            Events.Add("paired-absence");
            return Task.CompletedTask;
        }

        public Task<SqlPreparedDatabaseEvidence> CreateOnceAsync(SqlPreparedDatabaseCreationPlan plan, Guid marker,
            ProcessLaunchDeadline deadline, CancellationToken ct)
        {
            CreateCalls++;
            Events.Add("create");
            CreatedPlan = plan;
            Marker = marker;
            CreateDeadline = deadline;
            if (FailAt == "create") return Task.FromException<SqlPreparedDatabaseEvidence>(new TimeoutException());
            var evidence = new SqlPreparedDatabaseEvidence(Binding, Guid.NewGuid(),
                Mismatch == "created-marker" ? Guid.NewGuid() : marker,
                new(Plan.DatabaseName, 7, new DateTime(2026, 12, 8), "ONLINE"),
                new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
            CreatedEvidence = evidence;
            return Task.FromResult(evidence);
        }

        public Task<(SqlPreparedDatabaseEvidence Evidence, IReadOnlyCollection<SqlPreparedDatabaseFile> Files)> ObserveAsync(Guid readId, CancellationToken ct)
        {
            Events.Add("observe");
            ObservedReadId = readId;
            var created = CreatedEvidence ?? throw new InvalidOperationException("Create not observed.");
            var evidence = created with { ReadId = readId, PreparationMarker = Mismatch == "observed-marker" ? Guid.NewGuid() : created.PreparationMarker };
            var growthMismatch = Mismatch == "file-growth" || (Mismatch == "post-registration-growth" && RegisterCalls != 0);
            IReadOnlyCollection<SqlPreparedDatabaseFile> files =
                [new(1, 0, 0, 1024, -1, 1024, false), new(2, 1, 0, 1024, 268435456, growthMismatch ? 512 : 1024, false)];
            return Task.FromResult((evidence, files));
        }

        public Task DemandRacAbsenceAsync(CancellationToken ct)
        {
            Events.Add("rac-absence");
            return Task.CompletedTask;
        }

        public Task<Guid> RegisterOnceAsync(RacInfobaseCreationCommandRecipe recipe, ProcessLaunchDeadline deadline, CancellationToken ct)
        {
            Task Rights(CancellationToken token)
            {
                var stage = RegisterCalls == 0 ? "rights-before" : "rights-after";
                Events.Add(stage);
                return FailAt == stage ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
            }
            return PreparedDatabasePhysicalHold.WithRightsChecksAsync(DemandCurrentAsync, Rights, _ =>
            {
                Events.Add("register");
                RegisterCalls++;
                RegisteredRecipe = recipe;
                RegisterDeadline = deadline;
                return FailAt == "register" ? Task.FromException<Guid>(new TimeoutException()) : Task.FromResult(Acknowledgement);
            }, ct);
        }

        public Task DemandRacRegistrationAsync(Guid id, CancellationToken ct)
        {
            Events.Add("rac-readback");
            return id != Acknowledgement || FailAt == "rac-readback"
                ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Events.Add("dispose");
            DisposeCalls++;
            return FailAt == "dispose" ? ValueTask.FromException(new InvalidOperationException("Disposal failed.")) : ValueTask.CompletedTask;
        }
    }
}

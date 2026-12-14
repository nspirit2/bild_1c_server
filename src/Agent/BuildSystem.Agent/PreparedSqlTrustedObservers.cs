using System.Data.Common;
using BuildSystem.Agent.Execution;
using BuildSystem.Agent.Tools;
using Microsoft.Data.SqlClient;

namespace BuildSystem.Agent;

/// <summary>Internal host composition. All connections use the same validated TLS/Integrated endpoint;
/// readback opens a separate nonpooled connection to the reservation-derived database only.</summary>
internal sealed class PreparedSqlTrustedObservers
{
    private readonly SqlDatabaseObserver sql;
    private readonly TimeSpan observationTimeout;
    private readonly InfobaseInventoryObserver rac;
    private readonly InfobaseRegistrationObserver registration;
    private readonly string expectedServer;
    private readonly TargetPresenceRequest request;
    private readonly InfobaseInventoryObserverCredentials observerCredential;
    private readonly string targetConnectionString;
    private readonly string name;
    internal SqlTargetNamespaceGuard Guard { get; }

    internal PreparedSqlTrustedObservers(TargetCreationTrustedAdapterOptions options, IProcessRunner runner,
        TargetCreationIntent intent, InfobaseInventoryObserverCredentials observerCredential, string racVersion)
    {
        if (!options.Enabled || !options.ExclusiveNamespaceConfirmed ||
            intent.CanonicalClusterId != options.CanonicalClusterId || intent.CanonicalSqlServerId != options.CanonicalSqlServerId ||
            options.EndpointMappingId == Guid.Empty || options.RacObservationMappingId == Guid.Empty ||
            options.SqlObservationMappingId == Guid.Empty || intent.ReservationId == Guid.Empty ||
            intent.OperationId == Guid.Empty || intent.TargetIncarnationId == Guid.Empty || intent.FencingToken <= 0)
            throw Unavailable();
        name = "bs_test_" + intent.ReservationId.ToString("N");
        if (intent.SqlDatabaseName != name || intent.InfobaseName != name) throw Unavailable();
        this.observerCredential = observerCredential ?? throw Unavailable();
        request = new(intent.OperationId, intent.FencingToken, intent.TargetIncarnationId, intent.ReservationId,
            options.CanonicalClusterId, options.CanonicalSqlServerId, options.RacObservationMappingId, options.SqlObservationMappingId);
        var master = TargetObservationHostFactory.BuildSqlConnectionString(new()
        { SqlServer = options.SqlServer, TimeoutSeconds = options.SqlTimeoutSeconds });
        targetConnectionString = new SqlConnectionStringBuilder(master) { InitialCatalog = name }.ConnectionString;
        DbConnection OpenMaster() => new SqlConnection(master);
        Guard = new(OpenMaster, new()
        {
            EndpointMappingId = options.EndpointMappingId, CanonicalSqlServerId = options.CanonicalSqlServerId,
            ExpectedMachineName = options.ExpectedSqlMachineName, ExpectedInstanceName = options.ExpectedSqlInstanceName,
            TimeoutSeconds = options.SqlTimeoutSeconds
        });
        rac = new(runner, new()
        {
            TrustedRacToolId = options.TrustedRacToolId, Endpoint = options.RacEndpoint,
            EndpointMappingId = options.RacObservationMappingId, CanonicalClusterId = options.CanonicalClusterId,
            RacClusterId = options.RacClusterId, WorkingDirectory = options.WorkingDirectory,
            Timeout = TimeSpan.FromSeconds(options.RacTimeoutSeconds)
        });
        expectedServer = options.SqlServer;
        registration = new(runner, new()
        {
            Enabled = true, TrustedRacToolId = options.TrustedRacToolId, TrustedRacVersion = racVersion,
            OutputProfileId = InfobaseRegistrationReadback.ObservedProfileId,
            Endpoint = options.RacEndpoint, WorkingDirectory = options.WorkingDirectory,
            Timeout = TimeSpan.FromSeconds(options.RacTimeoutSeconds), PhysicalClusterId = options.RacClusterId,
            CanonicalClusterId = request.CanonicalClusterId, CanonicalSqlServerId = request.CanonicalSqlServerId,
            RacEndpointMappingId = request.RacEndpointMappingId, SqlEndpointMappingId = request.SqlEndpointMappingId,
            ExpectedSqlServer = expectedServer
        });
        sql = new SqlDatabaseObserver(OpenMaster, new()
        {
            EndpointMappingId = options.SqlObservationMappingId, CanonicalSqlServerId = options.CanonicalSqlServerId,
            ExpectedMachineName = options.ExpectedSqlMachineName, ExpectedInstanceName = options.ExpectedSqlInstanceName,
            TimeoutSeconds = options.SqlTimeoutSeconds
        });
        if (options.TotalObservationTimeoutSeconds is < 1 or > 120) throw Unavailable();
        observationTimeout = TimeSpan.FromSeconds(options.TotalObservationTimeoutSeconds);
    }

    internal async Task DemandPairedAbsenceAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(observationTimeout);
        await DemandRacAbsenceAsync(linked.Token).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();
        var scope = new SqlDatabaseObservationScope(request.OperationId, request.FencingToken, request.TargetIncarnationId,
            request.CanonicalSqlServerId, request.SqlEndpointMappingId, request.ReservationId, Guid.NewGuid(), name);
        var observed = await sql.ObserveAsync(scope, linked.Token).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();
        if (observed.Scope != scope || observed.Observation != SqlDatabaseObservation.Absent) throw Unavailable();
    }

    internal async Task DemandRacAbsenceAsync(CancellationToken ct)
    {
        var scope = new InfobaseInventoryReadbackScope(request.OperationId, request.FencingToken, request.TargetIncarnationId,
            request.CanonicalClusterId, request.RacEndpointMappingId, request.ReservationId, Guid.NewGuid(), name);
        var observed = await rac.ObserveAsync(scope, observerCredential, ct).ConfigureAwait(false);
        if (observed.Scope != scope || observed.Observation != InfobaseInventoryObservation.Absent ||
            observed.Entries.Any(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))) throw Unavailable();
    }

    internal async Task DemandRacRegistrationAsync(Guid attemptId, Guid claimId, Guid acknowledgedId, CancellationToken ct)
    {
        var scope = new InfobaseInventoryReadbackScope(request.OperationId, request.FencingToken, request.TargetIncarnationId,
            request.CanonicalClusterId, request.RacEndpointMappingId, request.ReservationId, Guid.NewGuid(), name);
        var observed = await rac.ObserveAsync(scope, observerCredential, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        DemandExactRegistration(scope, observed, acknowledgedId);
        var detail = new InfobaseRegistrationReadbackScope(request.OperationId, request.FencingToken,
            request.TargetIncarnationId, request.ReservationId, request.CanonicalClusterId, request.CanonicalSqlServerId,
            request.RacEndpointMappingId, request.SqlEndpointMappingId, attemptId, claimId, acknowledgedId,
            Guid.NewGuid(), name, expectedServer, name);
        var info = await registration.ObserveAsync(detail,
            new(observerCredential.ClusterUser, observerCredential.ClusterPassword), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (info.Scope != detail || info.ProfileId != InfobaseRegistrationReadback.ObservedProfileId ||
            !info.ScheduledJobsBlocked || info.InfobaseId != acknowledgedId || info.InfobaseName != name ||
            info.DatabaseName != name || info.SqlServer != expectedServer || info.Dbms != "MSSQLServer")
            throw Unavailable();
    }

    // Summary identifies the registration, not its SQL endpoint or scheduled-job policy.
    internal static void DemandExactRegistration(InfobaseInventoryReadbackScope scope,
        InfobaseInventoryReadbackResult observed, Guid acknowledgedId)
    {
        if (acknowledgedId == Guid.Empty || observed.Scope != scope ||
            observed.Observation != InfobaseInventoryObservation.Present ||
            !observed.Entries.Any(e => e.InfobaseId == acknowledgedId &&
                string.Equals(e.Name, scope.ExpectedInfobaseName, StringComparison.Ordinal)))
            throw Unavailable();
    }

    internal Task<DbConnection> OpenTargetReaderAsync(CancellationToken ct) => OpenAsync(targetConnectionString, ct);

    internal Task<DbConnection> OpenRegistrationReaderAsync(RacInfobaseCreationCredentials credentials, bool preflight, CancellationToken ct)
    {
        // Same trusted endpoint, TLS and target catalog; never reuse an administrator's connection.
        var builder = new SqlConnectionStringBuilder(targetConnectionString)
        {
            InitialCatalog = preflight ? "master" : name,
            IntegratedSecurity = false, UserID = credentials.SqlUser, Password = credentials.SqlPassword,
            Pooling = false, ConnectRetryCount = 0, PersistSecurityInfo = false, Enlist = false
        };
        return OpenAsync(builder.ConnectionString, ct);
    }

    private static async Task<DbConnection> OpenAsync(string connectionString, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw Unavailable();
        }
    }

    private static TargetCreationTrustedAdapterException Unavailable() => new();
}

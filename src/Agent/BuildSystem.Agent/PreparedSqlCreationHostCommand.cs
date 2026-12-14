using System.Globalization;
using BuildSystem.Agent.Tools;
using Microsoft.Extensions.Configuration;

namespace BuildSystem.Agent;

internal static class PreparedSqlCreationHostCommand
{
    private const string Command = "run-prepared-sql-creation-once";
    private const string Section = "Agent:PreparedSqlCreation";

    internal static bool TryParse(string[] args, out Guid permitId)
    {
        permitId = default;
        return args.Length == 2 && args[0] == Command && args[1].Length == 36 &&
            Guid.TryParseExact(args[1], "D", out permitId) && permitId != Guid.Empty;
    }

    internal static (TargetCreationPermitBinding Binding, long Bytes) ReadPermit(Guid permitId,
        TargetCreationOneShotHostOptions options, IConfiguration configuration)
    {
        var expected = configuration.GetRequiredSection("Agent:PreparedSqlPermit");
        string[] fields = ["PermitId", "AttemptId", "RestoreIntentId", "ArtifactId", "IssuedAt", "ReservedBytes"];
        var children = expected.GetChildren().ToArray();
        if (expected.Value is not null || children.Length != fields.Length ||
            children.Any(c => c.GetChildren().Any() || !fields.Contains(c.Key, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException();
        Guid Pin(string key) => expected[key] is { Length: 36 } text &&
            Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty ? id : throw new InvalidOperationException();
        if (Pin("PermitId") != permitId || !TryReadIssuedAt(expected["IssuedAt"], out var issued) ||
            !long.TryParse(expected["ReservedBytes"], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ||
            bytes <= 0 || bytes.ToString(CultureInfo.InvariantCulture) != expected["ReservedBytes"])
            throw new InvalidOperationException();
        var binding = new TargetCreationPermitBinding(permitId, options.OperationId, Pin("AttemptId"),
            Pin("RestoreIntentId"), Pin("ArtifactId"), options.AgentId, issued, issued.AddMinutes(5))
        { CredentialId = options.CredentialId, EndpointMappingId = options.EndpointMappingId };
        return (binding, bytes);
    }

    // System.Text.Json trims trailing fractional zeroes. Accept the API spelling or the full
    // round-trip spelling only; never round sub-tick precision or infer a local offset.
    internal static bool TryReadIssuedAt(string? text, out DateTimeOffset issued)
    {
        issued = default;
        if (text is not { Length: >= 25 and <= 33 } || !text.EndsWith("+00:00", StringComparison.Ordinal))
            return false;
        var format = text.Length == 25 ? "yyyy-MM-dd'T'HH:mm:sszzz" : "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz";
        if (!DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ||
            value.Offset != TimeSpan.Zero || (text != value.ToString("O", CultureInfo.InvariantCulture) &&
            text != value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture))) return false;
        issued = value;
        return true;
    }

    internal static async Task<int> RunAsync(Guid permitId, IConfiguration configuration, TextWriter output, CancellationToken ct)
    {
        string status;
        int code;
        try
        {
            // Never elevate an existing schema-only deployment just by updating the agent.
            if (!configuration.GetValue<bool>("Agent:PreparedSqlMappingEnabled") ||
                !configuration.GetValue<bool>("Agent:PreparedSqlDbOwnerConfirmed"))
                return await EmitAsync(output, "PreparedSqlCreationDisabled", 3);
            var options = TargetCreationOneShotHostOptions.BindSection(configuration, Section);
            if (!options.Enabled)
                return await EmitAsync(output, "PreparedSqlCreationDisabled", 3);
            ct.ThrowIfCancellationRequested();
            if (permitId == Guid.Empty || !OperatingSystem.IsWindows()) throw new InvalidOperationException();
            var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(options.RacExecutable);
            var racVersion = new Version(version.FileMajorPart, version.FileMinorPart,
                version.FileBuildPart, version.FilePrivatePart).ToString();
            if (racVersion != "8.3.22.2557") throw new InvalidOperationException();
            var login = PreparedSqlLoginPin.FromConfiguration(configuration["Agent:PreparedSqlExpectedLogin"]);
            var directory = configuration["Agent:DataDirectory"];
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
                directory.Any(char.IsControl) || !File.Exists(Path.Combine(directory, "agent-journal.sqlite")))
                throw new InvalidOperationException();
            using var journal = new AgentJournal(directory);
            var local = journal.GetTargetCreationIntent(options.OperationId) ?? throw new InvalidOperationException();
            if (local.State != TargetCreationState.IntentRecorded)
            {
                status = "PreparedSqlCreationAlreadyAttempted";
                code = 2;
            }
            else
            {
                var (binding, bytes) = ReadPermit(permitId, options, configuration);
                _ = TargetCreationLocalPreflight.ValidateInitial(local, binding);
                _ = SqlPreparedDatabaseCreationPlan.Create(local.Intent.ReservationId, bytes);
                if (!Uri.TryCreate(configuration["Agent:ApiOrigin"], UriKind.Absolute, out var origin))
                    throw new InvalidOperationException();
                Func<string> bearer = () => TokenStore.Load(Path.Combine(directory, "agent-token.dpapi"));
                using var permits = new TargetCreationPermitHttpClient(new()
                { Enabled = true, PreparedSqlEnabled = true, BaseUri = origin, TimeoutSeconds = options.HttpTimeoutSeconds }, bearer);
                using var claims = new TargetCreationExecutionClaimHttpClient(new()
                { Enabled = true, PreparedSqlEnabled = true, BaseUri = origin, TimeoutSeconds = options.HttpTimeoutSeconds }, bearer);
                using var credentials = new TargetCreationCredentialHttpClient(new()
                { Enabled = true, PreparedSqlEnabled = true, BaseUri = origin, TimeoutSeconds = options.HttpTimeoutSeconds }, bearer);
                var runner = new ProcessRunner(new ProcessRunnerOptions
                {
                    TrustedTools = new Dictionary<string, string>(StringComparer.Ordinal)
                    { [TargetCreationOneShotHostOptions.TrustedToolId] = options.RacExecutable },
                    AllowedWorkspaceRoots = [options.RacWorkingDirectory],
                    InheritedEnvironmentVariables = ["SystemRoot", "WINDIR", "TEMP", "TMP"], MaxOutputCharacters = 65536
                });
                var observers = new PreparedSqlTrustedObservers(options.ToAdapterOptions(), runner, local.Intent,
                    ObservationCredentialStore.Load(directory), racVersion);
                var recipe = new RacInfobaseCreationRecipe(new()
                {
                    TrustedRacToolId = TargetCreationOneShotHostOptions.TrustedToolId, CanonicalClusterId = options.CanonicalClusterId,
                    RacClusterId = options.RacClusterId, CanonicalSqlServerId = options.CanonicalSqlServerId,
                    EndpointMappingId = options.EndpointMappingId, Endpoint = options.RacEndpoint, SqlServer = options.SqlServer,
                    Locale = "ru_RU", WorkingDirectory = options.RacWorkingDirectory, Timeout = TimeSpan.FromSeconds(options.CreationTimeoutSeconds),
                    Enabled = true, ExclusiveNamespaceConfirmed = options.ExclusiveNamespaceConfirmed
                });
                var invocation = new RacInfobaseCreationInvocation(runner, new() { Enabled = true });
                var coordinator = new PreparedSqlCreationCoordinator(journal, observers.Guard, recipe, invocation, new()
                {
                    Enabled = true, TrustedAgentId = options.AgentId, CanonicalClusterId = options.CanonicalClusterId,
                    CanonicalSqlServerId = options.CanonicalSqlServerId, EndpointMappingId = options.EndpointMappingId,
                    RacObservationMappingId = options.RacObservationMappingId, SqlObservationMappingId = options.SqlObservationMappingId
                }, TimeProvider.System, observers.OpenRegistrationReaderAsync, observers.DemandRacRegistrationAsync);
                var ack = await coordinator.RunWithTransportAsync(local.Intent, binding, bytes, login, credentials, permits, claims,
                    observers.DemandPairedAbsenceAsync, observers.DemandRacAbsenceAsync, observers.OpenTargetReaderAsync,
                    options.ExpectedSqlMachineName, options.ExpectedSqlInstanceName, options.SqlTimeoutSeconds, ct).ConfigureAwait(false);
                status = ack is not null ? "PreparedSqlRegistrationAcknowledged" : "PreparedSqlCreationUnavailable";
                code = ack is not null ? 0 : 5;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { status = "PreparedSqlCreationCancelled"; code = 130; }
        catch (Exception) { status = "PreparedSqlCreationUnavailable"; code = 5; }
        return await EmitAsync(output, status, code);
    }

    internal static async Task<int> EmitAsync(TextWriter output, string status, int code)
    {
        try
        {
            await output.WriteLineAsync("{\"status\":\"" + status +
                "\",\"executable\":false,\"ready\":false,\"scheduledJobsMustRemainBlocked\":true,\"retryAllowed\":false}");
            return code;
        }
        catch (Exception) { return 5; }
    }
}
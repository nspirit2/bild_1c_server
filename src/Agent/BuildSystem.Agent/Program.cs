using BuildSystem.Agent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Reject misspelled commands/extra flags before configuration, token IO or worker startup.
var preparedSqlCommand = PreparedSqlCreationHostCommand.TryParse(args, out var preparedSqlPermitId);
if (!preparedSqlCommand && !CleanupDeliveryCommand.SupportedArguments(args) && !TargetObservationCommand.IsObservationCommand(args) &&
    !TargetCreationStartCommand.IsStartCommand(args) && !TargetCreationOneShotCommand.IsOneShotCommand(args) &&
    !TargetCreationOneShotReadinessCommand.IsReadinessCommand(args) &&
    !AgentReadinessIdentityHostCommand.IsProbeCommand(args) &&
    !TargetRegistrationEvidenceDeliveryHostCommand.IsCommand(args))
{
    Console.Error.WriteLine("UnsupportedAgentCommand");
    Environment.ExitCode = 64;
    return;
}
// Positional explicit command arguments are not configuration key/value overrides.
HostApplicationBuilder builder;
try { builder = Host.CreateApplicationBuilder(Array.Empty<string>()); }
catch (Exception) when (preparedSqlCommand)
{
    Environment.ExitCode = await PreparedSqlCreationHostCommand.EmitAsync(Console.Out, "PreparedSqlCreationUnavailable", 5);
    return;
}
catch (Exception) when (TargetRegistrationEvidenceDeliveryHostCommand.IsCommand(args))
{
    Environment.ExitCode = await TargetRegistrationEvidenceDeliveryHostCommand.WriteConfigurationFailureAsync(Console.Out);
    return;
}
catch (Exception) when (AgentReadinessIdentityHostCommand.IsProbeCommand(args))
{
    Environment.ExitCode = await AgentReadinessIdentityHostCommand.WriteConfigurationFailureAsync(Console.Out);
    return;
}
catch (Exception) when (TargetCreationOneShotReadinessCommand.IsReadinessCommand(args))
{
    Environment.ExitCode = await TargetCreationOneShotReadinessCommand.WriteConfigurationFailureAsync(Console.Out);
    return;
}
catch (Exception) when (TargetCreationOneShotCommand.IsOneShotCommand(args))
{
    try { Console.Out.WriteLine("{\"status\":\"TargetCreationOneShotUnavailable\",\"executable\":false,\"freshAuthority\":false,\"scheduledJobsMustRemainBlocked\":true,\"retryAllowed\":false,\"physicalInvocationAttempted\":false,\"creationAcknowledged\":false}"); }
    catch (Exception) { } // A failed output attempt must not expose raw diagnostics or retry output.
    Environment.ExitCode = 5;
    return;
}
catch (Exception) when (TargetCreationStartCommand.IsStartCommand(args))
{
    Console.Out.WriteLine("{\"status\":\"TargetCreationStartUnavailable\",\"executable\":false,\"scheduledJobsMustRemainBlocked\":true,\"retryAllowed\":false}");
    Environment.ExitCode = 5;
    return;
}
catch (Exception) when (TargetObservationCommand.IsObservationCommand(args))
{
    Console.Error.WriteLine("TargetObservationConfigurationOrStorageFailure");
    Environment.ExitCode = 5;
    return;
}
if (TargetRegistrationEvidenceDeliveryHostCommand.TryParse(args, out var evidenceOperationId))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        Environment.ExitCode = await TargetRegistrationEvidenceDeliveryHostCommand.RunAsync(
            evidenceOperationId, builder.Configuration, Console.Out, cancellation.Token);
    }
    finally { Console.CancelKeyPress -= cancel; }
    return; // Explicit metadata delivery only, without hosted worker registration.
}
if (AgentReadinessIdentityHostCommand.IsProbeCommand(args))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try { Environment.ExitCode = await AgentReadinessIdentityHostCommand.RunAsync(builder.Configuration, Console.Out, cancellation.Token); }
    finally { Console.CancelKeyPress -= cancel; }
    return; // Identity observation only: no hosted worker, journal, archive staging or job pickup.
}
if (TargetCreationOneShotReadinessCommand.IsReadinessCommand(args))
{
    Environment.ExitCode = await TargetCreationOneShotReadinessCommand.RunAsync(builder.Configuration, Console.Out);
    return; // Offline static checks only: no worker, token load, journal open or host command.
}
if (preparedSqlCommand)
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try { Environment.ExitCode = await PreparedSqlCreationHostCommand.RunAsync(preparedSqlPermitId, builder.Configuration, Console.Out, cancellation.Token); }
    finally { Console.CancelKeyPress -= cancel; }
    return;
}
if (TargetCreationOneShotCommand.TryParse(args, out var oneShotPermitId))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try { Environment.ExitCode = await TargetCreationOneShotHostCommand.RunAsync(oneShotPermitId, builder.Configuration, Console.Out, cancellation.Token); }
    finally { Console.CancelKeyPress -= cancel; }
    return; // Explicit invocation only: no hosted worker or automatic pickup.
}
if (TargetCreationStartCommand.TryParse(args, out var creationPermitId))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try { Environment.ExitCode = await TargetCreationStartHostCommand.RunAsync(creationPermitId, builder.Configuration, Console.Out, cancellation.Token); }
    finally { Console.CancelKeyPress -= cancel; }
    return; // Metadata only: never register a hosted worker or execute CREATE.
}
if (TargetObservationCommand.TryParse(args, out var observationRequestId))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try { Environment.ExitCode = await TargetObservationHostCommand.RunAsync(observationRequestId, builder.Configuration, Console.Out, cancellation.Token); }
    finally { Console.CancelKeyPress -= cancel; }
    return; // No Windows service registration, hosted worker, archive staging or lease acquisition.
}
builder.Services.AddWindowsService(options => options.ServiceName = "BuildSystem.Agent");
var directory = builder.Configuration["Agent:DataDirectory"];
if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
    throw new InvalidOperationException("Agent__DataDirectory must be an existing service-only ACL protected absolute directory.");
var tokenPath = Path.Combine(directory, "agent-token.dpapi");
if (args.Length == 1 && args[0] == "import-token")
{
    Console.Error.WriteLine("Token (hidden terminal input or protected stdin):");
    string? token;
    if (Console.IsInputRedirected) token = Console.ReadLine();
    else
    {
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
        token = text.ToString();
    }
    TokenStore.Import(tokenPath, token ?? throw new InvalidOperationException("No token supplied."));
    Console.WriteLine("Credential protected for current Windows service account. Token not printed.");
    return;
}
if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This worker requires Windows DPAPI.");
var origin = builder.Configuration["Agent:ApiOrigin"] ?? throw new InvalidOperationException("Configure Agent__ApiOrigin.");
var apiOrigin = new Uri(origin);
if (!apiOrigin.IsAbsoluteUri || apiOrigin.Scheme != Uri.UriSchemeHttps ||
    !string.IsNullOrEmpty(apiOrigin.UserInfo) || !string.IsNullOrEmpty(apiOrigin.Query) ||
    !string.IsNullOrEmpty(apiOrigin.Fragment) || apiOrigin.AbsolutePath != "/")
    throw new ArgumentException("An HTTPS origin without credentials/path/query is required.");
if (CleanupDeliveryCommand.IsDeliveryCommand(args))
{
    try
    {
        using var transport = new AgentTransport(apiOrigin, TokenStore.Load(tokenPath));
        using var journal = new AgentJournal(directory);
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try { Environment.ExitCode = await CleanupDeliveryCommand.RunAsync(journal, transport, Console.Out, cancellation.Token); }
        finally { Console.CancelKeyPress -= cancel; }
    }
    catch (Exception)
    {
        Console.Error.WriteLine("CleanupResultStorageOrReplayFailure");
        Environment.ExitCode = 5;
    }
    return; // Never construct ArchiveStaging, register a hosted worker or claim authority.
}
builder.Services.AddSingleton(new AgentTransport(apiOrigin, TokenStore.Load(tokenPath)));
builder.Services.AddSingleton<IAgentTransport>(sp => sp.GetRequiredService<AgentTransport>());
builder.Services.AddSingleton<IArtifactTransport>(sp => sp.GetRequiredService<AgentTransport>());
builder.Services.AddSingleton(new AgentJournal(directory));
builder.Services.AddSingleton<ArtifactDelivery>();
if (builder.Configuration.GetValue<bool>("Agent:ArchiveStageEnabled"))
{
    // A separate loop, not a provisioning capability on the general probe dispatcher.
    var rootSection = builder.Configuration.GetSection("Agent:ArchiveRoots").GetChildren();
    var roots = rootSection.Select(section => new BuildSystem.Agent.Archives.ArchiveRoot(
        Guid.Parse(section["Id"] ?? throw new InvalidOperationException("Configure archive root ID.")),
        section["AbsolutePath"] ?? throw new InvalidOperationException("Configure approved archive root path."),
        section.GetValue<bool>("AtomicPublication"))).ToArray();
    var staging = builder.Configuration["Agent:StagingDirectory"] ?? throw new InvalidOperationException("Configure Agent__StagingDirectory.");
    builder.Services.AddSingleton(new BuildSystem.Agent.Archives.ArchiveStaging(roots, staging,
        builder.Configuration.GetValue<long>("Agent:MaxArchiveBytes"), builder.Configuration.GetValue<long>("Agent:MaxStagingBytes")));
    builder.Services.AddSingleton<IStageTransport>(sp => sp.GetRequiredService<AgentTransport>());
    builder.Services.AddSingleton<IStageCompletionTransport>(sp => sp.GetRequiredService<AgentTransport>());
    builder.Services.AddSingleton<StageCompletionDelivery>();
    builder.Services.AddSingleton(sp => new StageCoordinator(sp.GetRequiredService<AgentJournal>(),
        sp.GetRequiredService<BuildSystem.Agent.Archives.ArchiveStaging>(), sp.GetRequiredService<IStageTransport>().HeartbeatStageAsync));
    builder.Services.AddSingleton<StageWorker>();
    builder.Services.AddHostedService<StageHostedWorker>();
}
else builder.Services.AddHostedService<ProbeWorker>();
// Avoid default HTTP request logging; credentials and server snapshots are never logged by this host.
builder.Logging.SetMinimumLevel(LogLevel.Warning);
await builder.Build().RunAsync();
// end

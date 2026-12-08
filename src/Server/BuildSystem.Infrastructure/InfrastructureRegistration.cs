using BuildSystem.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

namespace BuildSystem.Infrastructure;

public static class InfrastructureRegistration
{
    public static IServiceCollection AddBuildSystemInfrastructure(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddDbContext<BuildSystemDbContext>(options => options.UseSqlServer(connectionString,
            sql => sql.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorNumbersToAdd: [51001])));
        services.AddScoped<IEnvironmentOrders, SqlEnvironmentOrders>();
        services.AddScoped<IAgentControl, SqlAgentControl>();
        services.AddScoped<IArchiveCatalog, SqlArchiveCatalog>();
        services.AddScoped<IArtifactReceipts, SqlArtifactReceipts>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new ArchiveStageOptions());
        services.AddScoped<IArchiveStageControl, SqlArchiveStageControl>();
        services.AddScoped<IStageCompletion, SqlStageCompletion>();
        services.AddScoped<IStageStatus, SqlStageStatus>();
        services.AddScoped<ICleanupStatus, SqlCleanupStatus>();
        services.AddScoped<IStageRetirement, SqlStageRetirement>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new RestoreIntentOptions());
        services.AddScoped<IRestoreIntents, SqlRestoreIntents>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new TargetCreationOperationOptions());
        services.AddScoped<SqlTargetCreationOperations>();
        services.AddScoped<ITargetCreationOperations>(sp => sp.GetRequiredService<SqlTargetCreationOperations>());
        services.AddScoped<ITargetCreationOperationReads>(sp => sp.GetRequiredService<SqlTargetCreationOperations>());
        services.AddScoped<ITargetCreationExecutionEvidenceReads, SqlTargetCreationExecutionEvidenceReads>();
        services.AddScoped<ITargetRegistrationEvidenceReads, SqlTargetRegistrationEvidenceReads>();
        services.AddSingleton(sp => new TargetRegistrationEvidenceReceiptOptions
        {
            Enabled = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>().GetValue<bool>("TargetRegistrationEvidenceReceipts:Enabled")
        });
        services.AddScoped<ITargetRegistrationEvidenceReceipts, SqlTargetRegistrationEvidenceReceipts>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new TargetCreationPermitOptions());
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new TargetCreationExecutionClaimOptions());
        services.AddScoped<ITargetCreationExecutionClaims, SqlTargetCreationExecutionClaims>();
        services.AddScoped<IPreparedSqlExecutionClaims, SqlTargetCreationExecutionClaims>();
        services.AddScoped<SqlTargetCreationPermits>();
        services.AddScoped<ITargetCreationPermits>(sp => sp.GetRequiredService<SqlTargetCreationPermits>());
        services.AddScoped<ITargetCreationPermitAgentStarts>(sp => sp.GetRequiredService<SqlTargetCreationPermits>());
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new TargetObservationOptions());
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped<ITargetObservations, SqlTargetObservations>(services);
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped<ITargetObservationReceipts, SqlTargetObservationReceipts>(services);
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped<ITargetObservationDelivery, SqlTargetObservationDelivery>(services);
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new StageRetirementOptions());
        services.AddScoped<IStageRetirementPlans, SqlStageRetirementPlans>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new StageCleanupOptions());
        services.AddScoped<IStageCleanup, SqlStageCleanup>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new StageCleanupResultOptions());
        services.AddScoped<IStageCleanupResults, SqlStageCleanupResults>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new StagingAllocationReleaseOptions());
        services.AddScoped<IStagingAllocationRelease, SqlStagingAllocationRelease>();
        services.AddScoped<IStageOperations, SqlStageOperations>();
        services.AddScoped<IArchiveCatalogBrowse, SqlArchiveCatalogBrowse>();
        services.AddScoped<IProjectBrowse, SqlProjectBrowse>();
        services.AddScoped<IEnvironmentBrowse, SqlEnvironmentBrowse>();
        services.AddScoped<IEnvironmentOrderSummary, SqlEnvironmentOrderSummary>();
        return services;
    }
}

// Design-time only. Migrations generate a model without requiring runtime credentials.
public sealed class BuildSystemDesignTimeFactory : IDesignTimeDbContextFactory<BuildSystemDbContext>
{
    public BuildSystemDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("BUILDSYSTEM_DESIGN_CONNECTION")
            ?? throw new InvalidOperationException("Set BUILDSYSTEM_DESIGN_CONNECTION explicitly for EF tooling.");
        return new BuildSystemDbContext(new DbContextOptionsBuilder<BuildSystemDbContext>()
            .UseSqlServer(connection).Options);
    }
}

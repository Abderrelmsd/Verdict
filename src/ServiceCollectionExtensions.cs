using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Verdict;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers evaluation, authoring, packs and the cache, with an in-memory store unless another is added
    /// (<see cref="AddVerdictPostgresStore"/>). Packs need Cipher's <c>IDigitalSignatureService</c>.
    /// </summary>
    public static IServiceCollection AddVerdict(this IServiceCollection services, Action<VerdictOptions>? configure = null)
    {
        var options = services.AddOptions<VerdictOptions>();
        if (configure is not null) options.Configure(configure);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(provider => new DomainRegistry(provider.GetServices<VerdictDomain>()));
        services.TryAddSingleton<IVerdictStore, InMemoryVerdictStore>();
        services.TryAddSingleton<VerdictCache>();
        services.TryAddSingleton<IVerdictCache>(provider => provider.GetRequiredService<VerdictCache>());
        services.TryAddSingleton<IVerdict, VerdictEngine>();
        services.TryAddSingleton<IVerdictAuthoring, VerdictAuthoring>();
        services.TryAddSingleton<IVerdictPacks, VerdictPacks>();
        return services;
    }

    /// <summary>Registers a domain a module asks.</summary>
    public static IServiceCollection AddVerdictDomain(this IServiceCollection services, VerdictDomain domain) => services.AddSingleton(domain);

    /// <summary>
    /// Stores rule sets in PostgreSQL. <paramref name="operatorDataSource"/> connects as a role that bypasses row-level security,
    /// for writing verified packs and finding overrides across tenants.
    /// </summary>
    public static IServiceCollection AddVerdictPostgresStore(this IServiceCollection services, NpgsqlDataSource dataSource, NpgsqlDataSource? operatorDataSource = null)
    {
        services.RemoveAll<IVerdictStore>();
        services.AddSingleton<IVerdictStore>(provider => new PostgresVerdictStore(dataSource, provider.GetRequiredService<IOptions<VerdictOptions>>().Value, operatorDataSource));
        return services;
    }
}

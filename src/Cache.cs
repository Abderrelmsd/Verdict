using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Verdict;

/// <summary>
/// Compiled rule sets per instance, bounded in size. A product calls <see cref="Invalidate"/> on every instance when a version
/// changes (its own event, e.g. over Mesh); <see cref="IVerdictObserver"/> tells the instance that made the change.
/// </summary>
public interface IVerdictCache
{
    void Invalidate(Guid versionId);

    /// <summary>Drops every resolution and compiled rule set.</summary>
    void Clear();
}

internal sealed class VerdictCache : IVerdictCache, IDisposable
{
    private MemoryCache _compiled;
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _keysByVersion = new();
    private readonly VerdictOptions _options;
    private long _generation;

    public VerdictCache(IOptions<VerdictOptions> options)
    {
        _options = options.Value;
        _compiled = New();
    }

    private MemoryCache New() => new(new MemoryCacheOptions { SizeLimit = _options.CacheSize, CompactionPercentage = 0.25 });

    /// <summary>Changes whenever anything is invalidated, so cached resolutions are read again.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    public CompiledRuleSet GetOrCompile(string key, IEnumerable<Guid> versions, Func<CompiledRuleSet> compile)
    {
        if (_compiled.TryGetValue(key, out CompiledRuleSet? hit)) return hit!;
        var compiled = compile();
        _compiled.Set(key, compiled, new MemoryCacheEntryOptions { Size = 1 });
        foreach (var v in versions) _keysByVersion.GetOrAdd(v, _ => new()).TryAdd(key, 0);
        return compiled;
    }

    public bool TryGetResolution<T>(string key, out T value) where T : class
    {
        value = null!;
        return _compiled.TryGetValue($"res:{Generation}:{key}", out T? v) && (value = v!) is not null;
    }

    public void SetResolution<T>(string key, T value) where T : class =>
        _compiled.Set($"res:{Generation}:{key}", value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = _options.ResolutionCacheDuration });

    public int Count => _compiled.Count;

    public void Invalidate(Guid versionId)
    {
        Interlocked.Increment(ref _generation);
        if (_keysByVersion.TryRemove(versionId, out var keys)) foreach (var key in keys.Keys) _compiled.Remove(key);
    }

    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        var old = _compiled;
        _compiled = New();
        _keysByVersion.Clear();
        old.Dispose();
    }

    public void Dispose() => _compiled.Dispose();
}

/// <summary>Told when a version becomes active, with the tenants whose overrides sit on it (to notify them).</summary>
public interface IVerdictObserver
{
    Task ActivatedAsync(RuleSet ruleSet, RuleSetVersion version, IReadOnlyList<Guid> overridingTenants, CancellationToken cancellationToken);
}

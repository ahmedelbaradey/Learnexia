using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Learnexia.IntegrationTests;

/// <summary>
/// Shared helpers for the per-test-host SSE suites (P3-04/05/06). Tokens are minted through the
/// shared <see cref="LearnexiaWebAppFactory"/>, then the SSE endpoint is called on a separate host.
/// </summary>
internal static class SseTestSupport
{
    /// <summary>
    /// P10 charge-on-delivery: a fresh student has no energy, so happy-path delivery returns an
    /// AiInsufficientEnergy error frame. Seed an ample allocation for the child encoded in the JWT.
    /// </summary>
    internal static async Task SeedEnergyForJwtAsync(WebApplicationFactory<Program> factory, string jwt, int balance = 500)
    {
        var payload = jwt.Split('.')[1];
        var padded = payload + new string('=', (4 - payload.Length % 4) % 4);
        var json = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(padded.Replace('-', '+').Replace('_', '/')));
        var doc = JsonDocument.Parse(json).RootElement;
        foreach (var prop in doc.EnumerateObject())
        {
            if (!string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase)) continue;
            var raw = prop.Value.ValueKind == JsonValueKind.Number ? prop.Value.GetInt32().ToString() : prop.Value.GetString() ?? "";
            if (int.TryParse(raw, out var childId))
            {
                await AiRuntimeTestFactory.SeedStudentBalanceAsync(factory, childId, balance);
                return;
            }
        }
        throw new InvalidOperationException($"Cannot parse child id from JWT payload: {json}");
    }

    /// <summary>
    /// Builds the IDistributedCache for a per-test SSE host: session keys (and anything else) go to
    /// the shared factory's cache so JWTs minted there stay valid (P6-07), while the AI response
    /// cache ("ai:" keys) stays host-local so one test's cached answer never short-circuits the
    /// stubbed safety layer in another test.
    /// </summary>
    internal static IDistributedCache SharedSessionCache(WebApplicationFactory<Program> sharedFactory)
        => new SessionSharingCache(
            sharedFactory.Services.GetRequiredService<IDistributedCache>(),
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));

    /// <summary>
    /// Decorates the host's own IDistributedCache (e.g. real Redis) so only "session:" keys go to the
    /// shared factory's cache; every other key (e.g. the "ai:rc:" response cache) keeps using the
    /// host's original cache. Use for per-test hosts that need their real cache but a shared session.
    /// </summary>
    internal static void ShareSessionsOnly(IServiceCollection services, IDistributedCache sharedSessions)
    {
        var orig = services.Last(d => d.ServiceType == typeof(IDistributedCache));
        services.Remove(orig);
        services.AddSingleton<IDistributedCache>(sp =>
        {
            IDistributedCache inner =
                orig.ImplementationInstance as IDistributedCache
                ?? (orig.ImplementationFactory is not null
                    ? (IDistributedCache)orig.ImplementationFactory(sp)
                    : (IDistributedCache)ActivatorUtilities.CreateInstance(sp, orig.ImplementationType!));
            return new SessionOnlySharingCache(sharedSessions, inner);
        });
    }

    private sealed class SessionOnlySharingCache : IDistributedCache
    {
        private readonly IDistributedCache _shared;
        private readonly IDistributedCache _own;
        public SessionOnlySharingCache(IDistributedCache shared, IDistributedCache own) { _shared = shared; _own = own; }
        private IDistributedCache Pick(string key) => key.StartsWith("session:", StringComparison.Ordinal) ? _shared : _own;
        public byte[]? Get(string key) => Pick(key).Get(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Pick(key).GetAsync(key, token);
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => Pick(key).Set(key, value, options);
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => Pick(key).SetAsync(key, value, options, token);
        public void Refresh(string key) => Pick(key).Refresh(key);
        public Task RefreshAsync(string key, CancellationToken token = default) => Pick(key).RefreshAsync(key, token);
        public void Remove(string key) => Pick(key).Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default) => Pick(key).RemoveAsync(key, token);
    }

    private sealed class SessionSharingCache : IDistributedCache
    {
        private readonly IDistributedCache _shared;
        private readonly IDistributedCache _local;

        public SessionSharingCache(IDistributedCache shared, IDistributedCache local)
        {
            _shared = shared;
            _local = local;
        }

        private IDistributedCache Pick(string key) => key.StartsWith("ai:", StringComparison.Ordinal) ? _local : _shared;

        public byte[]? Get(string key) => Pick(key).Get(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Pick(key).GetAsync(key, token);
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => Pick(key).Set(key, value, options);
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => Pick(key).SetAsync(key, value, options, token);
        public void Refresh(string key) => Pick(key).Refresh(key);
        public Task RefreshAsync(string key, CancellationToken token = default) => Pick(key).RefreshAsync(key, token);
        public void Remove(string key) => Pick(key).Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default) => Pick(key).RemoveAsync(key, token);
    }
}

/// <summary>Cache that never hits and discards writes; isolates SSE tests from the shared DB cache table.</summary>
internal sealed class SseNoOpAiResponseCache : Learnexia.Shared.Contracts.Ai.IAiResponseCache
{
    public Task<string?> GetApprovedAsync(string cacheKey, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    public Task WriteAsync(Learnexia.Shared.Contracts.Ai.AiCacheWriteEntry entry, CancellationToken cancellationToken) => Task.CompletedTask;
}

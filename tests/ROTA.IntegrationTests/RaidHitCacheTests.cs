using FluentAssertions;
using ROTA.Infrastructure.Services;
using ROTA.Shared.DTOs;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit.Abstractions;

namespace ROTA.IntegrationTests;

public class RaidHitCacheTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _out;
    private RedisContainer _redis = null!;
    private ConnectionMultiplexer _mux = null!;

    public RaidHitCacheTests(ITestOutputHelper output) => _out = output;

    public async Task InitializeAsync()
    {
        _redis = new RedisBuilder(TestContainerImages.Redis).Build();
        await _redis.StartAsync();
        _mux = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        _mux?.Dispose();
        if (_redis is not null) await _redis.DisposeAsync();
    }

    [Fact]
    public async Task ARepeatedHit_GetsTheFirstAnswer_AndItIsGoneWithinMinutes()
    {
        var cache = new RaidHitCache(_mux);
        (await cache.TryAcquireSlotAsync("k")).Acquired.Should().BeTrue();
        (await cache.TryAcquireSlotAsync("k")).Should().Be((false, (RaidHitResponse?)null), "the first is still in flight");

        await cache.StoreResultAsync("k", new RaidHitResponse { DamageDealt = 528 });
        (await cache.TryAcquireSlotAsync("k")).ExistingResponse!.DamageDealt.Should().Be(528);

        var db = _mux.GetDatabase();
        (await db.KeyTimeToLiveAsync("raidhit:k")).Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(10));
        _out.WriteLine("bytes per hit: " + await db.ExecuteAsync("MEMORY", "USAGE", "raidhit:k"));
    }
}

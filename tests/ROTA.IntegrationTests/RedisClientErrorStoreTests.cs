using FluentAssertions;
using ROTA.Application.Models;
using ROTA.Infrastructure.Services;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace ROTA.IntegrationTests;

public class RedisClientErrorStoreTests : IAsyncLifetime
{
    private RedisContainer _redis = null!;
    private ConnectionMultiplexer _mux = null!;
    private RedisClientErrorStore _store = null!;

    public async Task InitializeAsync()
    {
        _redis = new RedisBuilder(TestContainerImages.Redis).Build();
        await _redis.StartAsync();
        _mux = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
        _store = new RedisClientErrorStore(_mux);
    }

    public async Task DisposeAsync()
    {
        _mux?.Dispose();
        if (_redis is not null) await _redis.DisposeAsync();
    }

    private static string Word(int i) => new string((char)('a' + i % 26), 1 + i / 26);
    private static ClientErrorReport Fault(string message) => ClientErrorReport.Create("error", message, "at x", "0.5.1.0", "Firefox")!;

    [Fact]
    public async Task TwentyReportsAtOnce_CountTwenty_AndAlertOnce()
    {
        var alerts = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => _store.RecordAsync(Fault("boom"))));
        alerts.Count(a => a).Should().Be(1);
        var e = (await _store.ListAsync(10)).Should().ContainSingle().Subject;
        e.Count.Should().Be(20);
        e.Message.Should().Be("boom");
        e.Stack.Should().Be("at x");
    }

    [Fact]
    public async Task AFlood_OfDifferentFaults_StaysBounded()
    {
        int alerts = 0;
        for (int i = 0; i < RedisClientErrorStore.MaxFaults + 30; i++)
            if (await _store.RecordAsync(Fault("fault " + Word(i)))) alerts++;

        alerts.Should().Be(RedisClientErrorStore.MaxAlertsPerDay);
        (await _store.ListAsync(10_000)).Should().HaveCount(RedisClientErrorStore.MaxFaults);
        var keys = _mux.GetServer(_mux.GetEndPoints()[0]).Keys(pattern: "clienterr:fault:*").Count();
        keys.Should().Be(RedisClientErrorStore.MaxFaults, "evicted faults take their data with them");
    }
}

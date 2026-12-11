using FluentAssertions;
using ROTA.Infrastructure.Services;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace ROTA.IntegrationTests;

public class RedisPlayHoursTests : IAsyncLifetime
{
    private RedisContainer _redis = null!;
    private ConnectionMultiplexer _mux = null!;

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
    public async Task ListsTheAccountThatNeverSleeps_AndNotTheOneThatDoes()
    {
        var now = DateTimeOffset.UtcNow;
        Guid bot = Guid.NewGuid(), person = Guid.NewGuid();
        var db = _mux.GetDatabase();
        for (int ago = 0; ago < 60; ago++)
        {
            RedisPlayHours.Mark(db, bot, now.AddHours(-ago));
            RedisPlayHours.Mark(db, bot, now.AddHours(-ago));            // many actions in an hour are one hour
            if (ago % 24 < 14) RedisPlayHours.Mark(db, person, now.AddHours(-ago));
        }
        await db.PingAsync();

        var hours = new RedisPlayHours(_mux);
        (await hours.ListAsync(20, now)).Should().Equal((bot, 24, 60));
        (await hours.ListAsync(10, now)).Should().Equal((bot, 24, 60), (person, 14, 40));
    }

    [Fact]
    public async Task APacedAction_CountsTheHour()
    {
        var player = Guid.NewGuid();
        (await new RedisActionPacer(_mux).TryBeginAsync("raidhit", player, TimeSpan.FromSeconds(5))).Should().BeNull();
        await _mux.GetDatabase().PingAsync();
        (await new RedisPlayHours(_mux).ListAsync(1, DateTimeOffset.UtcNow)).Should().Equal((player, 1, 1));
    }
}

using ROTA.Application.Interfaces;
using StackExchange.Redis;

namespace ROTA.Infrastructure.Services;

/// <summary>One Redis set per clock hour, holding who played in it. Each set expires by itself.</summary>
public sealed class RedisPlayHours : IPlayHours
{
    private const int HoursKept = 72;
    private readonly IDatabase _redis;

    public RedisPlayHours(IConnectionMultiplexer mux) => _redis = mux.GetDatabase();

    private static long HourOf(DateTimeOffset at) => at.ToUnixTimeSeconds() / 3600;
    private static string Key(long hour) => $"playhour:{hour}";

    /// <summary>Called on every paced action, so it waits for nothing and losing one costs nothing.</summary>
    public static void Mark(IDatabase redis, Guid playerId, DateTimeOffset at)
    {
        var key = Key(HourOf(at));
        redis.SetAdd(key, playerId.ToString("N"), CommandFlags.FireAndForget);
        redis.KeyExpire(key, TimeSpan.FromHours(HoursKept + 1), CommandFlags.FireAndForget);
    }

    public async Task<IReadOnlyList<(Guid PlayerId, int LastDay, int LastThreeDays)>> ListAsync(int minLastDay, DateTimeOffset now)
    {
        long current = HourOf(now);
        var hours = await Task.WhenAll(Enumerable.Range(0, HoursKept).Select(ago => _redis.SetMembersAsync(Key(current - ago))));

        var totals = new Dictionary<Guid, (int Day, int All)>();
        for (int ago = 0; ago < hours.Length; ago++)
            foreach (var member in hours[ago])
            {
                var id = Guid.ParseExact(member.ToString(), "N");
                var (day, all) = totals.GetValueOrDefault(id);
                totals[id] = (ago < 24 ? day + 1 : day, all + 1);
            }

        return totals.Where(t => t.Value.Day >= minLastDay)
            .OrderByDescending(t => t.Value.All).ThenByDescending(t => t.Value.Day)
            .Select(t => (t.Key, t.Value.Day, t.Value.All)).ToList();
    }
}

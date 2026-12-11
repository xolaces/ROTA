using System.Globalization;
using ROTA.Application.Interfaces;
using ROTA.Application.Models;
using StackExchange.Redis;

namespace ROTA.Infrastructure.Services;

/// <summary>
/// Browser errors in Redis: one hash per fault plus an index ordered by when it was last seen. The
/// endpoint that feeds this is anonymous, so it is bounded: at most <see cref="MaxFaults"/> faults
/// (the stalest goes first) and <see cref="MaxAlertsPerDay"/> alerts a day. Diagnostics, not records:
/// losing them with Redis is fine.
/// </summary>
public sealed class RedisClientErrorStore : IClientErrorStore
{
    public const int MaxFaults = 200;
    public const int MaxAlertsPerDay = 10;

    private const string IndexKey = "clienterr:index";
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    private readonly IConnectionMultiplexer _mux;

    public RedisClientErrorStore(IConnectionMultiplexer mux) => _mux = mux;

    private static string Key(string fingerprint) => "clienterr:fault:" + fingerprint;

    public async Task<bool> RecordAsync(ClientErrorReport r, CancellationToken ct = default)
    {
        var db = _mux.GetDatabase();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var fp = r.Fingerprint;
        var key = Key(fp);

        // HINCRBY is atomic, so exactly one of two simultaneous first reports sees 1.
        bool isNew = await db.HashIncrementAsync(key, "count") == 1;
        if (isNew)
            await db.HashSetAsync(key, new HashEntry[]
            {
                new("first", now), new("kind", r.Kind), new("message", r.Message),
                new("stack", r.Stack ?? ""), new("version", r.Version), new("browser", r.Browser),
            });
        await db.HashSetAsync(key, "last", now);
        await db.KeyExpireAsync(key, KeepFor);
        await db.SortedSetAddAsync(IndexKey, fp, now);
        await db.KeyExpireAsync(IndexKey, KeepFor);

        if (!isNew) return false;

        long extra = await db.SortedSetLengthAsync(IndexKey) - MaxFaults;
        if (extra > 0)
            foreach (var old in await db.SortedSetPopAsync(IndexKey, extra))
                await db.KeyDeleteAsync(Key(old.Element.ToString()));

        var alertKey = "clienterr:alerts:" + DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var alerts = await db.StringIncrementAsync(alertKey);
        if (alerts == 1) await db.KeyExpireAsync(alertKey, TimeSpan.FromDays(2));
        return alerts <= MaxAlertsPerDay;
    }

    public async Task<IReadOnlyList<ClientErrorEntry>> ListAsync(int take, CancellationToken ct = default)
    {
        var db = _mux.GetDatabase();
        var ids = await db.SortedSetRangeByRankAsync(IndexKey, 0, Math.Clamp(take, 1, MaxFaults) - 1, Order.Descending);
        var list = new List<ClientErrorEntry>(ids.Length);
        foreach (var id in ids)
        {
            var h = (await db.HashGetAllAsync(Key(id.ToString()))).ToDictionary(e => e.Name.ToString(), e => e.Value);
            if (!h.TryGetValue("message", out var message)) continue;   // expired, or its first write is in flight
            list.Add(new ClientErrorEntry(
                id.ToString(), Number(h, "count"), When(h, "first"), When(h, "last"),
                Text(h, "kind"), message.ToString(), Text(h, "stack") is { Length: > 0 } s ? s : null,
                Text(h, "version"), Text(h, "browser")));
        }
        return list;
    }

    private static string Text(Dictionary<string, RedisValue> h, string k) => h.TryGetValue(k, out var v) ? v.ToString() : "";
    private static long Number(Dictionary<string, RedisValue> h, string k) => h.TryGetValue(k, out var v) && v.TryParse(out long n) ? n : 0;
    private static DateTimeOffset When(Dictionary<string, RedisValue> h, string k) => DateTimeOffset.FromUnixTimeMilliseconds(Number(h, k));
}

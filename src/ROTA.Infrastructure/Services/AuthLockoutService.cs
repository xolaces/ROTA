using ROTA.Application.Interfaces;
using StackExchange.Redis;

namespace ROTA.Infrastructure.Services;

// Wrong passwords are counted per email AND address, so a stranger who knows only an email can lock
// out their own address and nobody else (audit 2026-12-11, O3). A much higher count per email alone
// is the stop for one account tried from many addresses.
public sealed class AuthLockoutService : IAuthLockoutService
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
    private const int MaxAttemptsPerEmail = 50;
    private static readonly TimeSpan EmailWindow = TimeSpan.FromHours(1);

    private readonly IDatabase _redis;

    public AuthLockoutService(IConnectionMultiplexer mux)
    {
        _redis = mux.GetDatabase();
    }

    public async Task<bool> IsLockedOutAsync(string email, string ip, CancellationToken ct = default)
    {
        var values = await _redis.StringGetAsync(new RedisKey[] { PairKey(email, ip), EmailKey(email) });
        return (values[0].HasValue && (int)values[0] >= MaxAttempts)
            || (values[1].HasValue && (int)values[1] >= MaxAttemptsPerEmail);
    }

    public async Task RecordFailedAttemptAsync(string email, string ip, CancellationToken ct = default)
    {
        // The window starts at the first bad attempt.
        if (await _redis.StringIncrementAsync(PairKey(email, ip)) == 1)
            await _redis.KeyExpireAsync(PairKey(email, ip), LockoutDuration);
        if (await _redis.StringIncrementAsync(EmailKey(email)) == 1)
            await _redis.KeyExpireAsync(EmailKey(email), EmailWindow);
    }

    public async Task ClearAsync(string email, string ip, CancellationToken ct = default)
        => await _redis.KeyDeleteAsync(new RedisKey[] { PairKey(email, ip), EmailKey(email) });

    private static string PairKey(string email, string ip)
        => $"auth:lockout:{email.ToLowerInvariant()}:{ip}";

    private static string EmailKey(string email)
        => $"auth:lockout:{email.ToLowerInvariant()}";
}

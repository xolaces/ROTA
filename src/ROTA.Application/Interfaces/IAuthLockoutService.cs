namespace ROTA.Application.Interfaces;

public interface IAuthLockoutService
{
    Task<bool> IsLockedOutAsync(string email, string ip, CancellationToken ct = default);

    Task RecordFailedAttemptAsync(string email, string ip, CancellationToken ct = default);

    Task ClearAsync(string email, string ip, CancellationToken ct = default);
}

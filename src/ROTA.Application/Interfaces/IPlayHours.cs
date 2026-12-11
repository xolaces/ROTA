namespace ROTA.Application.Interfaces;

/// <summary>Which hours each account spent hitting raids or questing, kept for three days.</summary>
public interface IPlayHours
{
    /// <summary>
    /// Accounts that played in at least <paramref name="minLastDay"/> of the 24 hours up to
    /// <paramref name="now"/>, longest first. People sleep; an account that does not is worth a look.
    /// </summary>
    Task<IReadOnlyList<(Guid PlayerId, int LastDay, int LastThreeDays)>> ListAsync(int minLastDay, DateTimeOffset now);
}

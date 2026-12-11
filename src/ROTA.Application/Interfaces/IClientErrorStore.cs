using ROTA.Application.Models;

namespace ROTA.Application.Interfaces;

/// <summary>Errors reported by players' browsers, grouped by fault and kept for 30 days.</summary>
public interface IClientErrorStore
{
    /// <summary>Counts the report. True when it is a fault not seen before and the day's alert
    /// allowance has room, so the caller should tell the owner.</summary>
    Task<bool> RecordAsync(ClientErrorReport report, CancellationToken ct = default);

    /// <summary>Most recently seen first.</summary>
    Task<IReadOnlyList<ClientErrorEntry>> ListAsync(int take, CancellationToken ct = default);
}

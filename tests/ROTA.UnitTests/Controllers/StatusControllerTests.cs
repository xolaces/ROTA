using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using ROTA.Api.Controllers;
using ROTA.Application.Interfaces;

namespace ROTA.UnitTests.Controllers;

/// <summary>S10: /api/status names the minimum client version when the owner sets one.</summary>
public class StatusControllerTests
{
    private sealed class FakeNotices : IServiceNoticeStore
    {
        public Task<ServiceNotice> GetAsync(CancellationToken ct = default) => Task.FromResult(ServiceNotice.None);
        public Task SetMaintenanceAsync(bool on, string? message, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetMotdAsync(string? text, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static async Task<ServiceStatusResponse> Get(string? min)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Client:MinimumVersion"] = min })
            .Build();
        var result = await new StatusController(new FakeNotices(), config).Get(CancellationToken.None);
        return (ServiceStatusResponse)((OkObjectResult)result).Value!;
    }

    [Fact]
    public async Task Unset_NoMinimum() => (await Get(null)).MinClientVersion.Should().BeNull();

    [Fact]
    public async Task Blank_NoMinimum() => (await Get("  ")).MinClientVersion.Should().BeNull();

    [Fact]
    public async Task Set_IsPublishedTrimmed() => (await Get(" 0.5.1.0 ")).MinClientVersion.Should().Be("0.5.1.0");
}

using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ROTA.Application.Interfaces;
using ROTA.Application.Models;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Infrastructure.Persistence;
using System.Security.Cryptography;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace ROTA.IntegrationTests;

public class MarketDailyCapTests : IAsyncLifetime
{
    private const long Cap = 10_000;
    private PostgreSqlContainer _postgres = null!;
    private RedisContainer      _redis    = null!;
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder(TestContainerImages.Postgres)
            .WithDatabase("rota_marketcap_test")
            .WithUsername("test")
            .WithPassword("test")
            .Build();
        _redis = new RedisBuilder(TestContainerImages.Redis).Build();

        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());

        using var rsa = RSA.Create(2048);
        var publicKeyPem  = rsa.ExportSubjectPublicKeyInfoPem();
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host =>
            {
                host.UseContentRoot(FindApiContentRoot());
                host.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = _postgres.GetConnectionString(),
                        ["ConnectionStrings:Redis"]             = _redis.GetConnectionString(),
                        ["Jwt:PublicKey"]                       = publicKeyPem,
                        ["Jwt:PrivateKey"]                      = privateKeyPem,
                        ["Jwt:Issuer"]                          = "rota-test",
                        ["Jwt:Audience"]                        = "rota-test",
                        ["Seed:AdminPassword"]                  = "",
                        ["MarketConfig:Enabled"]                = "true",
                        ["MarketConfig:MinLevelToTrade"]        = "1",
                        ["MarketConfig:MinAccountAgeHours"]     = "0",
                        ["MarketConfig:MaxGoldReceivedPerDay"]  = Cap.ToString(),
                    });
                });
            });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        _factory?.Dispose();
        if (_redis is not null) await _redis.DisposeAsync();
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    private static string FindApiContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ROTA.slnx")))
            dir = dir.Parent;
        if (dir is null) throw new InvalidOperationException("Could not locate the repo root (ROTA.slnx).");
        return Path.Combine(dir.FullName, "src", "ROTA.Api");
    }

    private async Task<Guid> SeedAsync(Func<RotaDbContext, Guid> add)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        var id = add(db);
        await db.SaveChangesAsync();
        return id;
    }

    private Task<Guid> PlayerAsync() => SeedAsync(db =>
    {
        var p = Player.Create($"mkt_{Guid.NewGuid():N}"[..20], $"{Guid.NewGuid():N}@test.io", "hash");
        p.AddGold(1_000_000);
        db.Players.Add(p);
        return p.Id;
    });

    private Task<Guid> ListingAsync(Guid seller, long price) => SeedAsync(db =>
    {
        var l = MarketListing.Create(seller, MarketItemKind.Item, "test_scrap", 1, price, DateTimeOffset.UtcNow.AddDays(1));
        db.MarketListings.Add(l);
        return l.Id;
    });

    private async Task<bool> BuyAsync(Guid buyer, Guid listing)
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IMarketService>().BuyAsync(buyer, listing)).Success;
    }

    // Each buyer holds only their own lock. Without a shared one, all of them read the seller's day as empty.
    [Fact]
    public async Task ManyBuyersAtOnce_CannotPayASellerPastTheirDay()
    {
        var seller = await PlayerAsync();
        var sales = new List<(Guid Buyer, Guid Listing)>();
        for (int i = 0; i < 12; i++) sales.Add((await PlayerAsync(), await ListingAsync(seller, 4_000)));

        var bought = await Task.WhenAll(sales.Select(s => BuyAsync(s.Buyer, s.Listing)));

        using var scope = _factory.Services.CreateScope();
        var got = await scope.ServiceProvider.GetRequiredService<IMarketTransactionRepository>()
            .SumProceedsSinceAsync(seller, DateTimeOffset.UtcNow.AddHours(-1));
        got.Should().BeLessThanOrEqualTo(Cap);
        bought.Count(b => b).Should().Be(2, "two sales of 4,000 fit in 10,000 and a third does not");
    }

    [Fact]
    public async Task TwoPlayersBuyingFromEachOtherAtOnce_BothGetTheirGoods()
    {
        for (int round = 0; round < 15; round++)
        {
            Guid a = await PlayerAsync(), b = await PlayerAsync();
            Guid fromA = await ListingAsync(a, 500), fromB = await ListingAsync(b, 500);
            (await Task.WhenAll(BuyAsync(a, fromB), BuyAsync(b, fromA))).Should().Equal(true, true);
        }
    }
}

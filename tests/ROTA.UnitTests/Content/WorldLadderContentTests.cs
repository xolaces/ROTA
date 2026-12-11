using System.Text.Json;
using FluentAssertions;

namespace ROTA.UnitTests.Content;

/// <summary>
/// The World-raid damage ladder as shipped. Attack, Defense and Discernment follow Dawn's shape (owner,
/// 2026-12-10): the three pay the same, start partway up, and settle at about a quarter of the skill
/// points. Later years only add rungs at the top — docs/design/WORLD_LADDER_GROWTH.md.
/// </summary>
public class WorldLadderContentTests
{
    private record Rung(long Damage, int SkillPoints, int Attack, int Defense, int Discernment);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ROTA.slnx")))
            dir = dir.Parent;
        if (dir is null) throw new InvalidOperationException("Could not locate the repo root (ROTA.slnx).");
        return dir.FullName;
    }

    private static List<Rung> Ladder(string tableId, string difficulty)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(FindRepoRoot(), "src", "ROTA.Api", "content", "loot_tables.json")));
        return doc.RootElement.EnumerateArray()
            .Single(t => t.GetProperty("id").GetString() == tableId)
            .GetProperty("difficulties").GetProperty(difficulty).GetProperty("thresholdRewards").EnumerateArray()
            .Select(r => new Rung(
                r.GetProperty("damageThreshold").GetInt64(),
                r.GetProperty("unassignedStatPoints").GetInt32(),
                r.GetProperty("attackPoints").GetInt32(),
                r.GetProperty("defensePoints").GetInt32(),
                r.GetProperty("discernmentPoints").GetInt32()))
            .ToList();
    }

    [Theory]
    [InlineData("lt_raid_ironcolossus", "Normal")]
    [InlineData("lt_raid_ironcolossus", "Hard")]
    [InlineData("lt_raid_ironcolossus", "Legendary")]
    [InlineData("lt_raid_ironcolossus", "Nightmare")]
    [InlineData("lt_raid_malachar", "Normal")]
    [InlineData("lt_raid_malachar", "Hard")]
    [InlineData("lt_raid_malachar", "Legendary")]
    [InlineData("lt_raid_malachar", "Nightmare")]
    public void Stats_PayEqually_StartPartway_AndSettleNearAQuarterOfTheSkillPoints(string table, string difficulty)
    {
        var ladder = Ladder(table, difficulty);

        ladder.Should().BeInAscendingOrder(r => r.Damage);
        ladder.Should().OnlyContain(r => r.Attack == r.Defense && r.Defense == r.Discernment);
        ladder.Where(r => r.Damage < 425_000).Should().OnlyContain(r => r.Attack == 0);
        ladder.Where(r => r.Damage >= 425_000).Should().OnlyContain(r => r.Attack > 0);
        ladder.Select(r => r.Attack).Should().BeInAscendingOrder("a higher rung never pays less");

        double share = ladder.Sum(r => r.Attack) / (double)ladder.Sum(r => r.SkillPoints);
        share.Should().BeInRange(0.20, 0.30);
    }

    [Fact]
    public void BothWorldRaids_PayTheSameLadder()
    {
        foreach (var difficulty in new[] { "Normal", "Hard", "Legendary", "Nightmare" })
            Ladder("lt_raid_ironcolossus", difficulty).Should().Equal(Ladder("lt_raid_malachar", difficulty));
    }

    [Theory]
    [InlineData("lt_raid_ironcolossus", "wroughtbreaker")]
    [InlineData("lt_raid_malachar", "sovereign")]
    public void SetParts_RollOnEveryHit_AndNeverOnARung(string table, string set)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(FindRepoRoot(), "src", "ROTA.Api", "content", "loot_tables.json")));
        var parts = new[] { $"mat_{set}_scrap", $"mat_{set}_tack", "mat_pano_scrap", "mat_pano_tack" };

        foreach (var difficulty in doc.RootElement.EnumerateArray()
                     .Single(t => t.GetProperty("id").GetString() == table).GetProperty("difficulties").EnumerateObject())
        {
            difficulty.Value.GetProperty("onHitDrops").EnumerateArray()
                .Select(d => d.GetProperty("itemId").GetString()).Should().BeEquivalentTo(parts, difficulty.Name);
            difficulty.Value.GetProperty("thresholdRewards").EnumerateArray()
                .SelectMany(r => r.GetProperty("itemDrops").EnumerateArray())
                .Select(d => d.GetProperty("itemId").GetString()).Should().NotContain(parts, difficulty.Name);
        }
    }
}

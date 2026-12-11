// Load test for raid hits, against a LOCAL API only.
//
//   dotnet run tools/loadtest.cs -- <world raid id> <players> <seconds> [x20|x1] [http://localhost:5035]
//
// Every player hits the same world raid at the auto-hit pace (one hit every 0.8 s), which is the worst
// case the game has: one raid, one lock. Accounts lt0001, lt0002... are made on first use, so run the API
// with RateLimitConfig__AuthRequestsPerWindow raised, and give the accounts Stamina first.
#:property PublishAot=false
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

if (args.Length < 3) { Console.WriteLine("loadtest <raid id> <players> <seconds> [x20|x1] [url]"); return 1; }
string raid = args[0];
int players = int.Parse(args[1]), seconds = int.Parse(args[2]);
int size = args.Length > 3 && args[3] == "x1" ? 1 : 20;
var url = new Uri(args.Length > 4 ? args[4] : "http://localhost:5035");
if (!url.IsLoopback) { Console.WriteLine("Local servers only."); return 1; }

const string password = "LoadTest2026x";
var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 4096 }) { BaseAddress = url, Timeout = TimeSpan.FromSeconds(60) };

async Task<string> TokenAsync(int n)
{
    string name = $"lt{n:0000}", email = name + "@t.local";
    for (int attempt = 0; ; attempt++)
    {
        var r = await http.PostAsJsonAsync("/api/auth/login", new { email, password });
        if (r.IsSuccessStatusCode) return (await r.Content.ReadFromJsonAsync<JsonNode>())!["accessToken"]!.GetValue<string>();
        if (attempt > 0) throw new Exception($"{name}: login {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        await http.PostAsJsonAsync("/api/auth/register", new { username = name, email, password, betaKey = "", acceptedTermsVersion = 1 });
    }
}

var tokens = new string[players];
await Parallel.ForEachAsync(Enumerable.Range(0, players), new ParallelOptions { MaxDegreeOfParallelism = 8 },
    async (i, _) => tokens[i] = await TokenAsync(i + 1));
if (seconds == 0) { Console.WriteLine($"{players} accounts ready"); return 0; }

var times = new ConcurrentBag<double>();
var results = new ConcurrentDictionary<string, int>();
var clock = Stopwatch.StartNew();

// Someone who is not in the raid, opening their profile about three times a second.
var bystander = new List<double>();
int bystanderFailed = 0;
var watching = Task.Run(async () =>
{
    string token = await TokenAsync(players + 1);
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        var started = clock.Elapsed.TotalMilliseconds;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/players/me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode) bystanderFailed++;
        }
        catch { bystanderFailed++; }
        bystander.Add(clock.Elapsed.TotalMilliseconds - started);
        await Task.Delay(350);
    }
});

await Task.WhenAll(tokens.Select(async (token, i) =>
{
    await Task.Delay(i * 800 / players);     // spread the first hits over one interval
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        var started = clock.Elapsed.TotalMilliseconds;
        string outcome;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/raids/{raid}/hit")
            {
                Content = JsonContent.Create(new { hitSize = size, resourceType = "Stamina", idempotencyKey = Guid.NewGuid().ToString() }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request);
            outcome = ((int)response.StatusCode).ToString();
            if (!response.IsSuccessStatusCode && results.GetValueOrDefault(outcome) == 0)
                Console.WriteLine($"  first {outcome}: {(await response.Content.ReadAsStringAsync())[..Math.Min(160, (int)(response.Content.Headers.ContentLength ?? 160))]}");
        }
        catch (Exception e) { outcome = e.GetType().Name; }
        var took = clock.Elapsed.TotalMilliseconds - started;
        results.AddOrUpdate(outcome, 1, (_, n) => n + 1);
        if (outcome == "200") times.Add(took);
        var wait = 810 - took;               // the client waits out the server's 0.8 s between hits
        if (wait > 0) await Task.Delay((int)wait);
    }
}));
await watching;
var t = times.Order().ToArray();
var b = bystander.Order().ToArray();
double P(double p, double[]? of = null) => (of ??= t).Length == 0 ? 0 : of[Math.Min(of.Length - 1, (int)(of.Length * p))];
Console.WriteLine($"{players,4} players  asked {players / 0.81,5:0}/s  served {t.Length / clock.Elapsed.TotalSeconds,5:0.0}/s  " +
    $"p50 {P(.5),6:0} ms  p95 {P(.95),6:0} ms  max {P(1),6:0} ms  " + string.Join(" ", results.Select(r => r.Key + ":" + r.Value)) +
    $"  | someone else's profile: p50 {P(.5, b):0} ms  max {P(1, b):0} ms  failed {bystanderFailed}/{b.Length}");
return 0;

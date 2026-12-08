// Simule « 9 h 00 » : N candidats reçoivent leur lien et cliquent tous en même temps.
// Comportement de foule réaliste : tout le monde vise les premières heures du lundi matin,
// et en cas de conflit (409) on prend une des heures proposées par l'API.
//
//   dotnet run -c Release --project tools/Rentree.LoadTest -- [api] [organisation] [candidats] [étalement-secondes] [rencontres-outlook]
//   dotnet run -c Release --project tools/Rentree.LoadTest -- http://localhost:5080 college-horizon 1000 0 100
//
// [rencontres-outlook] : pendant la rafale, les intervieweurs ajoutent autant de rencontres d'une heure dans
// Outlook, au hasard, y compris par-dessus des entrevues qui viennent d'être réservées.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

var api = args.ElementAtOrDefault(0) ?? "http://localhost:5080";
var tenant = args.ElementAtOrDefault(1) ?? "college-horizon";
var count = int.Parse(args.ElementAtOrDefault(2) ?? "1000");
var spread = TimeSpan.FromSeconds(double.Parse(args.ElementAtOrDefault(3) ?? "0"));
var meetings = int.Parse(args.ElementAtOrDefault(4) ?? "0");

var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 2000, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
{
    BaseAddress = new Uri(api),
    Timeout = TimeSpan.FromSeconds(60),
};
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

var links = await (await http.PostAsJsonAsync("/dev/links", new { tenant, count })).Content.ReadFromJsonAsync<List<Link>>(json) ?? [];
Console.WriteLine($"{links.Count} liens générés pour « {tenant} ». Départ {(spread == TimeSpan.Zero ? "simultané" : $"étalé sur {spread.TotalSeconds:0} s")}.");

var pageLatency = new ConcurrentBag<double>();
var bookLatency = new ConcurrentBag<double>();
var outcomes = new ConcurrentDictionary<string, int>();
int conflicts = 0, throttled = 0;
var start = new TaskCompletionSource();

var clock = Stopwatch.StartNew();
var tasks = links.Select((link, i) => Task.Run(async () =>
{
    await start.Task;
    if (spread > TimeSpan.Zero) await Task.Delay(spread * i / links.Count);
    outcomes.AddOrUpdate(await Candidate(link), 1, (_, n) => n + 1);
})).ToList();
var outlook = Task.Run(async () =>
{
    if (meetings == 0) return 0;
    await start.Task;
    var tenants = await http.GetFromJsonAsync<List<DemoTenant>>("/dev/tenants", json) ?? [];
    var mailboxes = tenants.First(t => t.Slug == tenant).Mailboxes;
    var times = (await http.GetFromJsonAsync<Page>($"/api/b/{links[0].Token}", json))!.Times.Take(60).ToList();
    var window = spread > TimeSpan.Zero ? spread : TimeSpan.FromSeconds(5);
    var added = 0;
    for (var i = 0; i < meetings; i++)
    {
        await Task.Delay(window / meetings);
        var res = await http.PostAsJsonAsync("/dev/outlook/meetings", new
        {
            tenant, mailbox = mailboxes[Random.Shared.Next(mailboxes.Count)],
            startsAt = times[Random.Shared.Next(times.Count)].StartsAt, minutes = 60, subject = "Rencontre ajoutée dans Outlook",
        });
        if (res.IsSuccessStatusCode) added++;
    }
    return added;
});
start.SetResult();
await Task.WhenAll(tasks);
var meetingsAdded = await outlook;
var elapsed = clock.Elapsed;

Console.WriteLine();
Console.WriteLine($"Terminé en {elapsed.TotalSeconds:0.0} s");
foreach (var (k, v) in outcomes.OrderBy(x => x.Key)) Console.WriteLine($"  {k,-28} {v,5}");
Console.WriteLine($"  conflits 409 absorbés        {conflicts,5}");
Console.WriteLine($"  429 (limite du locataire)    {throttled,5}");
if (meetings > 0) Console.WriteLine($"  rencontres Outlook ajoutées  {meetingsAdded,5}  (pendant la rafale)");
Console.WriteLine();
Print("GET  page (plages)", pageLatency);
Print("POST réservation", bookLatency);

// Les effets externes (Outlook, courriels) se font en arrière-plan : combien de temps pour tout synchroniser ?
Console.WriteLine();
Console.WriteLine("Attente de la synchronisation Outlook et des courriels…");
var sync = Stopwatch.StartNew();
JsonElement stats;
while (true)
{
    stats = await http.GetFromJsonAsync<JsonElement>("/dev/stats", json);
    var t = stats.GetProperty("tenants").EnumerateArray().First(x => x.GetProperty("slug").GetString() == tenant);
    var i = stats.GetProperty("integration");
    var done = i.GetProperty("outboxPending").GetInt32() == 0
               && (i.GetProperty("busInFlight").ValueKind == JsonValueKind.Null || i.GetProperty("busInFlight").GetInt64() == 0)
               && t.GetProperty("calendarSynced").GetInt32() == t.GetProperty("confirmed").GetInt32();
    if (done || sync.Elapsed > TimeSpan.FromMinutes(3)) break;
    await Task.Delay(500);
}
Console.WriteLine($"Synchronisé {sync.Elapsed.TotalSeconds:0.0} s après la dernière réservation.");
Console.WriteLine(JsonSerializer.Serialize(stats, new JsonSerializerOptions { WriteIndented = true }));

var inv = stats.GetProperty("invariants");
var integration = stats.GetProperty("integration");
var noDuplicateInvite = integration.GetProperty("duplicateInvitations").GetInt64() == 0;
var ok = inv.EnumerateObject().All(p => p.Value.GetInt32() == 0) && noDuplicateInvite;
Console.WriteLine(ok
    ? "✔ Invariants respectés : aucune surréservation, aucun candidat en double, compteurs exacts, aucune invitation Teams en double."
    : "✘ INVARIANT VIOLÉ");
return ok ? 0 : 1;

async Task<string> Candidate(Link link)
{
    try
    {
        var sw = Stopwatch.StartNew();
        var page = await Send(() => http.GetAsync($"/api/b/{link.Token}"));
        pageLatency.Add(sw.Elapsed.TotalMilliseconds);
        if (!page.IsSuccessStatusCode) return $"erreur page {(int)page.StatusCode}";
        var times = (await page.Content.ReadFromJsonAsync<Page>(json))!.Times;
        if (times.Count == 0) return "complet (aucune plage)";

        // La foule vise les 20 premières heures (lundi matin).
        var target = times[Random.Shared.Next(Math.Min(20, times.Count))].StartsAt;
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            sw.Restart();
            // Comportement humain : après deux conflits, on clique « Prendre la première place libre ».
            var firstAvailable = attempt > 2;
            var res = await Send(() => http.PostAsJsonAsync($"/api/b/{link.Token}/book",
                firstAvailable ? new { startsAt = (DateTimeOffset?)null, firstAvailable } : new { startsAt = (DateTimeOffset?)target, firstAvailable }));
            bookLatency.Add(sw.Elapsed.TotalMilliseconds);
            var body = await res.Content.ReadFromJsonAsync<BookResponse>(json);
            switch (res.StatusCode)
            {
                case HttpStatusCode.Created:
                    return attempt == 1 ? "réservé du 1er coup" : firstAvailable ? "réservé (1re place libre)" : "réservé après conflit";
                case HttpStatusCode.OK: return "déjà réservé";
                case HttpStatusCode.Conflict:
                    Interlocked.Increment(ref conflicts);
                    if (body?.Alternatives is not { Count: > 0 } alts) return "complet (campagne pleine)";
                    target = alts[Random.Shared.Next(alts.Count)].StartsAt;
                    break;
                default: return $"erreur réservation {(int)res.StatusCode}";
            }
        }
        return "abandon (6 conflits)";
    }
    catch (Exception ex) { return $"exception {ex.GetType().Name}"; }
}

// Le front respecte Retry-After quand la limite du locataire est atteinte.
async Task<HttpResponseMessage> Send(Func<Task<HttpResponseMessage>> send)
{
    while (true)
    {
        var res = await send();
        if (res.StatusCode != HttpStatusCode.TooManyRequests) return res;
        Interlocked.Increment(ref throttled);
        await Task.Delay(TimeSpan.FromSeconds(1) + TimeSpan.FromMilliseconds(Random.Shared.Next(500)));
    }
}

static void Print(string label, ConcurrentBag<double> values)
{
    var v = values.OrderBy(x => x).ToArray();
    if (v.Length == 0) return;
    double P(double p) => v[Math.Min(v.Length - 1, (int)Math.Ceiling(p * v.Length) - 1)];
    Console.WriteLine($"  {label,-20} n={v.Length,5}  p50={P(.50),6:0} ms  p95={P(.95),6:0} ms  p99={P(.99),6:0} ms  max={v[^1],6:0} ms");
}

record Link(string CandidateId, string Email, string Token);
record DemoTenant(string Slug, List<string> Mailboxes);
record TimeOption(DateTimeOffset StartsAt, int Remaining);
record Page(List<TimeOption> Times);
record BookResponse(string Outcome, List<TimeOption>? Alternatives);

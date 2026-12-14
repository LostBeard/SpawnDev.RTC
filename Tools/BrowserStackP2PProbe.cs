#:package Microsoft.Playwright@1.63.0
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
// Off-network P2P probe: one SpawnDev.RTC chat room (the PUBLIC GitHub Pages demo, signalled by hub.spawndev.com) joined by
// a local Chrome on our LAN and BrowserStack desktop browsers in their data centers. No BrowserStack Local tunnel: their
// traffic goes over the internet, so ICE has to cross real NATs, falling back to the hub's TURN relay.
// Reads window.chatRoomState from every page: open data channels, and per peer the route (direct or relayed).
// Usage: dotnet run Tools/BrowserStackP2PProbe.cs [remoteCount=2]  (up to 4; each is one BrowserStack parallel: check the board)   Credentials: BROWSERSTACK_USERNAME / BROWSERSTACK_ACCESS_KEY (never printed).
using System.Text.Json;
using Microsoft.Playwright;

static string? Env(string n) => Environment.GetEnvironmentVariable(n) ?? Environment.GetEnvironmentVariable(n, EnvironmentVariableTarget.User);
var user = Env("BROWSERSTACK_USERNAME") ?? throw new Exception("BROWSERSTACK_USERNAME is not set");
var key = Env("BROWSERSTACK_ACCESS_KEY") ?? throw new Exception("BROWSERSTACK_ACCESS_KEY is not set");
int remotes = args.Length > 0 ? int.Parse(args[0]) : 2;
var room = "bs-p2p-" + Guid.NewGuid().ToString("N")[..10];
string Url(string name) => $"https://lostbeard.github.io/SpawnDev.RTC/chat?room={room}&autoJoin=true&noMedia=true&autoSend=hello-from-{name}";
var targets = new[] { ("OS X", "Golden Gate"), ("Windows", "11"), ("OS X", "Sonoma"), ("Windows", "10") }.Take(remotes).ToArray();
int expectedPeers = remotes; // every page should see everyone else: remotes + the local one, minus itself
Console.WriteLine($"room {room}: local Chrome + {remotes} BrowserStack browser(s)");

using var pw = await Playwright.CreateAsync();
var browsers = new List<IBrowser>();
var pages = new List<(string Name, IPage Page)>();
try
{
    var local = await pw.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = "chrome", Headless = true });
    browsers.Add(local);
    var lp = await local.NewPageAsync();
    lp.Console += (_, m) => { if (m.Text.Contains("[ChatRoom]") && (m.Text.Contains("EXCEPTION") || m.Text.Contains("OPEN"))) Console.WriteLine("  local console: " + m.Text); };
    await lp.GotoAsync(Url("local"));
    pages.Add(("local (LAN)", lp));

    var v = typeof(IPlaywright).Assembly.GetName().Version!;
    foreach (var (os, ver) in targets)
    {
        var caps = new Dictionary<string, object?>
        {
            ["browser"] = "chrome", ["browser_version"] = "latest", ["os"] = os, ["os_version"] = ver,
            ["name"] = $"SpawnDev.RTC off-network P2P {os} {ver}", ["build"] = "RTC P2P " + DateTime.Now.ToString("yyyy-MM-dd"),
            ["browserstack.username"] = user, ["browserstack.accessKey"] = key,
            ["client.playwrightVersion"] = $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}",
        };
        var endpoint = "wss://cdp.browserstack.com/playwright?caps=" + Uri.EscapeDataString(JsonSerializer.Serialize(caps));
        Console.WriteLine($"connecting BrowserStack {os} {ver}...");
        var b = await pw.Chromium.ConnectAsync(endpoint, new BrowserTypeConnectOptions { Timeout = 180000 });
        browsers.Add(b);
        var ctx = await b.NewContextAsync();
        var p = await ctx.NewPageAsync();
        var name = $"{os} {ver}".Replace("OS X", "mac");
        await p.GotoAsync(Url(name.Replace(' ', '-')), new PageGotoOptions { Timeout = 120000 });
        pages.Add(($"BrowserStack {os} {ver} (Chrome {b.Version})", p));
    }

    // Wait until every page has a data channel open to every other peer and a route for each, or 120 s.
    var until = DateTime.UtcNow.AddSeconds(120);
    var states = new Dictionary<string, JsonElement>();
    while (true)
    {
        bool all = true;
        foreach (var (n, p) in pages)
        {
            string? json;
            // A fresh browser's first visit reloads once for the service worker (cross-origin isolation); autoJoin rejoins.
            try { json = await p.EvaluateAsync<string>("() => JSON.stringify(window.chatRoomState ?? null)"); }
            catch (PlaywrightException) { json = "null"; }
            var st = JsonDocument.Parse(json ?? "null").RootElement.Clone();
            states[n] = st;
            if (st.ValueKind != JsonValueKind.Object || st.GetProperty("openChannels").GetInt32() < expectedPeers || st.GetProperty("routes").GetArrayLength() < expectedPeers) all = false;
        }
        if (all || DateTime.UtcNow > until) break;
        await Task.Delay(2000);
    }

    Console.WriteLine();
    foreach (var (n, _) in pages)
    {
        var st = states[n];
        if (st.ValueKind != JsonValueKind.Object) { Console.WriteLine($"{n}: no chat state (page did not load or join)"); continue; }
        Console.WriteLine($"{n}: peers {st.GetProperty("peerCount").GetInt32()}, open channels {st.GetProperty("openChannels").GetInt32()}/{expectedPeers}, messages received {st.GetProperty("incomingCount").GetInt32()}");
        foreach (var r in st.GetProperty("routes").EnumerateArray())
            Console.WriteLine($"    to {r.GetProperty("peer").GetString()}: {r.GetProperty("route").GetString()}");
        foreach (var m in st.GetProperty("messages").EnumerateArray())
            if (m.GetProperty("sender").GetString() is "System" or "Error")
                if (m.GetProperty("text").GetString() is string t && (t.Contains("TURN") || t.Contains("Error") || m.GetProperty("sender").GetString() == "Error")) Console.WriteLine($"    note: {t}");
    }
}
catch (Exception ex)
{
    // Connection errors can echo the endpoint URL, which carries the access key: never print it.
    var msg = ex.ToString().Replace(key, "***").Replace(Uri.EscapeDataString(key), "***").Replace(user, "<user>").Replace(Uri.EscapeDataString(user), "<user>");
    Console.WriteLine("PROBE FAILED: " + msg);
    Environment.ExitCode = 1;
}
finally
{
    foreach (var b in browsers) { try { await b.CloseAsync(); } catch { } }
}

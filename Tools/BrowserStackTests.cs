#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
// Runs the browser tests of the public demo (https://lostbeard.github.io/SpawnDev.RTC/tests) in real browsers at BrowserStack, side by side: Macs, iPhones, Android phones, Windows.
// Nothing of it runs on this computer, and no tunnel is needed. Publish the demo first (workflow deploy-ghpages.yml), it is what gets tested.
//   dotnet run Tools/BrowserStackTests.cs list Safari                          the newest browsers they have, by name
//   dotnet run Tools/BrowserStackTests.cs "<target>|<target>" [name part,...]    a target: Safari;latest;OS X;Tahoe  or a phone: iPhone 17;26   (at most 5 at once: check the board)
// On their newer Macs Firefox cannot look up the .local name it hides its own address behind (most likely macOS's permission for the local network), so two connections in one page fail there
// without a STUN server, with plain JavaScript too. The tests run with the address not hidden for that reason.
//   RTC_TESTS: another address of the test page. RTC_RESULTS: a folder for one JSON file per target.
// Credentials: BROWSERSTACK_USERNAME and BROWSERSTACK_ACCESS_KEY, of this process or of this Windows user. They are never printed.
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

// One test after the other, by the page's own Run buttons. A test that is not done after two minutes counts as failed.
const string Driver = """
    const parts = arguments[0]; const results = window.rtcTests = { total: 0, list: [], done: false };
    const wait = ms => new Promise(r => setTimeout(r, ms));
    const text = (row, name) => row.querySelector(name)?.textContent.trim() ?? '';
    const name = row => text(row, '.test-type-name') + '.' + text(row, '.test-method-name');
    const rows = () => [...document.querySelectorAll('table.unit-test-view tbody tr')];
    const names = rows().map(name).filter(n => !parts.length || parts.some(p => n.includes(p)));
    results.total = names.length;
    (async () => {
        for (const n of names) {
            const row = () => rows().find(r => name(r) === n), start = Date.now(); results.now = n;
            try {
                [...row().querySelectorAll('button')].find(b => b.textContent.trim() === 'Run').click();
                while (!row().classList.contains('test-state-done')) { if (Date.now() - start > 120000) throw new Error('not done after two minutes'); await wait(50); }
                const c = row().classList;
                results.list.push({ name: n, result: c.contains('test-unsupported') ? 'skipped' : c.contains('test-success') ? 'passed' : 'failed', text: text(row(), '.test-state').slice(0, 600), ms: Date.now() - start });
            } catch (e) { results.list.push({ name: n, result: 'failed', text: String(e), ms: Date.now() - start }); }
        }
        results.done = true;
    })();
    return names.length;
    """;

if (args.Length == 0) { Console.WriteLine("Which browsers? See the top of this file."); return 2; }
if (args[0] == "list")
{
    using var web = new Session();
    var all = await web.SendAsync(HttpMethod.Get, "https://api.browserstack.com/automate/browsers.json", null);
    static string? S(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    foreach (var line in all.EnumerateArray().Select(b => S(b, "device") is { } device ? $"{device};{S(b, "os_version")}  ({S(b, "browser")})" : $"{S(b, "browser")};{S(b, "browser_version")};{S(b, "os")};{S(b, "os_version")}")
        .Where(l => args.Length < 2 || l.Contains(args[1], StringComparison.OrdinalIgnoreCase)).Distinct().TakeLast(40)) Console.WriteLine(line);
    return 0;
}

var page = Environment.GetEnvironmentVariable("RTC_TESTS") ?? "https://lostbeard.github.io/SpawnDev.RTC/tests";
var filter = args.Length > 1 ? args[1].Split(',', StringSplitOptions.RemoveEmptyEntries) : [];
var failed = await Task.WhenAll(args[0].Split('|').Select(target => RunAsync(target.Trim())));
return failed.Sum() == 0 ? 0 : 1;

async Task<int> RunAsync(string target)
{
    using var web = new Session();
    var clock = Stopwatch.StartNew();
    var said = new StringBuilder($"== {target}\n");
    var bad = 0;
    try
    {
        await web.StartAsync(target.Split(';'));
        await web.PostAsync("url", new { url = page });
        for (; !(await web.RunAsync("return !!document.querySelector('table.unit-test-ready')")).GetBoolean(); await Task.Delay(1000))
            if (clock.Elapsed.TotalSeconds > 180) throw new TimeoutException("the test page did not start: " + (await web.RunAsync("return document.body.innerText.slice(0, 300)")).GetString());
        said.AppendLine("   " + (await web.RunAsync("return navigator.userAgent + ', build ' + (document.querySelector('strong')?.textContent ?? '?')")).GetString());
        var total = (await web.RunAsync(Driver, (object)filter)).GetInt32();
        if (total == 0) throw new InvalidOperationException("no test has such a name");
        JsonElement now;
        do
        {
            await Task.Delay(2000);
            if (target.StartsWith("iP")) await web.AllowAsync();   // "Would Like to Access the Microphone"
            if (clock.Elapsed.TotalMinutes > 12) throw new TimeoutException("not done after twelve minutes");
            now = await web.RunAsync("return window.rtcTests ?? null");
            if (now.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("the page was loaded again in the middle of the tests");
        }
        while (!now.GetProperty("done").GetBoolean());
        var list = now.GetProperty("list").EnumerateArray().Select(t => (Name: t.GetProperty("name").GetString()!, Result: t.GetProperty("result").GetString()!, Text: t.GetProperty("text").GetString()!, Ms: t.GetProperty("ms").GetInt32())).ToList();
        bad = list.Count(t => t.Result == "failed");
        said.AppendLine($"   {list.Count(t => t.Result == "passed")} passed, {bad} failed, {list.Count(t => t.Result == "skipped")} skipped, of {total}, in {clock.Elapsed.TotalSeconds:0} s");
        foreach (var t in list.Where(t => t.Result == "failed")) said.AppendLine($"   FAILED {t.Name} ({t.Ms} ms): {t.Text}");
        foreach (var t in list.OrderByDescending(t => t.Ms).Take(3)) said.AppendLine($"   slow: {t.Name} {t.Ms / 1000.0:0.0} s");
        if (Environment.GetEnvironmentVariable("RTC_RESULTS") is { Length: > 0 } folder)
            await File.WriteAllTextAsync(Path.Combine(folder, string.Concat(target.Select(c => char.IsLetterOrDigit(c) ? c : '-')) + ".json"), now.GetRawText());
    }
    catch (Exception ex)
    {
        bad++;
        string? at = null;
        try { at = (await web.RunAsync("return window.rtcTests ? window.rtcTests.list.length + ' done, at ' + window.rtcTests.now : null")).GetString(); } catch (Exception) { }
        said.AppendLine($"   STOPPED after {clock.Elapsed.TotalSeconds:0} s: {ex.Message} {at}");
    }
    finally { await web.EndAsync(); }
    lock (args) Console.Write(said);
    return bad;
}

/// <summary>One browser at BrowserStack, driven over WebDriver.</summary>
sealed class Session : IDisposable
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(4) };
    string? _session;

    public Session()
    {
        static string Of(string name) => Environment.GetEnvironmentVariable(name) ?? (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null) ?? throw new InvalidOperationException(name + " is not set");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Of("BROWSERSTACK_USERNAME")}:{Of("BROWSERSTACK_ACCESS_KEY")}")));
    }

    public async Task StartAsync(string[] target)
    {
        var options = new Dictionary<string, object> { ["buildName"] = "SpawnDev.RTC tests", ["sessionName"] = string.Join(' ', target), ["idleTimeout"] = 120 };
        var wanted = new Dictionary<string, object> { ["bstack:options"] = options };
        var browser = target.Length > 2 ? target[0].ToLowerInvariant() : target[0].StartsWith("iP") ? "safari" : "chrome";
        wanted["browserName"] = browser;
        if (target.Length > 2) { wanted["browserVersion"] = target[1]; options["os"] = target[2]; options["osVersion"] = target[3]; }
        else { options["deviceName"] = target[0]; options["osVersion"] = target[1]; options["realMobile"] = "true"; }
        // A camera and a microphone that need no question, as in the tests at home.
        if (browser is "chrome" or "edge") wanted[browser == "edge" ? "ms:edgeOptions" : "goog:chromeOptions"] = new { args = new[] { "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream", "--autoplay-policy=no-user-gesture-required" } };
        if (browser == "firefox") wanted["moz:firefoxOptions"] = new { prefs = new Dictionary<string, object> { ["media.navigator.streams.fake"] = true, ["media.navigator.permission.disabled"] = true, ["media.peerconnection.ice.obfuscate_host_addresses"] = false, ["media.autoplay.default"] = 0 } };
        _session = (await HubAsync(HttpMethod.Post, "session", new { capabilities = new { alwaysMatch = wanted } })).GetProperty("sessionId").GetString();
        await PostAsync("timeouts", new { script = 60_000, pageLoad = 180_000 });
    }

    Task<JsonElement> HubAsync(HttpMethod method, string path, object? body) => SendAsync(method, "https://hub-cloud.browserstack.com/wd/hub/" + path, body);
    public Task<JsonElement> PostAsync(string path, object body) => HubAsync(HttpMethod.Post, $"session/{_session}/{path}", body);
    public Task<JsonElement> RunAsync(string script, params object[] arguments) => PostAsync("execute/sync", new { script, args = arguments });

    /// <summary>Says yes to a question the browser asks, if there is one.</summary>
    public async Task AllowAsync() { try { await PostAsync("alert/accept", new { }); } catch (InvalidOperationException) { } }

    public async Task<JsonElement> SendAsync(HttpMethod method, string address, object? body)
    {
        using var request = new HttpRequestMessage(method, address) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var what = address.Split('/')[^1];
        JsonElement all;
        try { all = JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { throw new InvalidOperationException($"BrowserStack answered {(int)response.StatusCode} to {what}: {text[..Math.Min(text.Length, 300)]}"); }
        var value = all.ValueKind == JsonValueKind.Object && all.TryGetProperty("value", out var v) ? v : all;
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{what}: {(value.ValueKind == JsonValueKind.Object && value.TryGetProperty("message", out var m) ? m.GetString()!.Split('\n')[0] : text[..Math.Min(text.Length, 300)])}");
        return value;
    }

    public async Task EndAsync()
    {
        if (_session is not null) try { await HubAsync(HttpMethod.Delete, "session/" + _session, null); } catch (Exception) { }   // it ends by itself after two idle minutes
        _session = null;
    }

    public void Dispose() => _http.Dispose();
}

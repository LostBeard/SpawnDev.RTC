using Microsoft.Playwright;
using SpawnDev.UnitTesting;
using System.Diagnostics;
using System.Text.Json;

namespace PlaywrightMultiTest
{
    public class ProjectRunner
    {
        public static ProjectRunner Instance => GetRunner().GetAwaiter().GetResult()!;
        private static Task<ProjectRunner>? _projectRunner;
        public List<TestableProject> TestableProjects { get; } = new List<TestableProject>();

        /// <summary>
        /// Returns an initialized ProjectRunner singleton
        /// </summary>
        /// <returns></returns>
        static Task<ProjectRunner> GetRunner() => _projectRunner ??= new Func<Task<ProjectRunner>>(async () =>
        {
            var ret = new ProjectRunner();
            await ret.Init().ConfigureAwait(false);
            return ret;
        })();

        /// <summary>
        /// Private consturoctor to prevent external instantiation. The runner should only be created through the GetRunner property which ensures proper initialization.
        /// </summary>
        private ProjectRunner() { }

        /// <summary>
        /// The run's filter (PMT_FILTER, then the older PLAYWRIGHT_TEST_FILTER, then --filter), or null to run everything.
        /// </summary>
        private static string? _filter;

        /// <summary>Tests the filter selected, not counting the "Build X" entries. Zero with a filter set fails the run.</summary>
        private static int _filterSelected;

        /// <summary>
        /// Matches a filter against a test. The filter is a comma-separated list; a test matches when any
        /// entry is a SUBSTRING of its Name, TestTypeName or TestMethodName (a trailing * is accepted and
        /// ignored, so the old "RoomKey_*" form still works). Substring, as in the ILGPU / ML / WebTorrent
        /// harnesses: 2026-11-29 `PLAYWRIGHT_TEST_FILTER=DtlsFingerprints` matched nothing by exact name here
        /// while the Signaling tests, which were never filtered, ran anyway.
        /// </summary>
        private static bool FilterMatches(string filter, ProjectTest test)
        {
            foreach (var raw in filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var entry = raw.TrimEnd('*');
                if (entry.Length == 0) continue;
                if (test.Name?.Contains(entry, StringComparison.Ordinal) == true) return true;
                if (test.TestTypeName?.Contains(entry, StringComparison.Ordinal) == true) return true;
                if (test.TestMethodName?.Contains(entry, StringComparison.Ordinal) == true) return true;
            }
            return false;
        }

        private static async Task<int> RunDotnetAsync(string args, string workingDir, int timeoutMs = 300000)
        {
            LogStatus($"RunDotnetAsync: dotnet {args.Split(' ')[0]} (timeout={timeoutMs/1000}s)");
            var startInfo = new ProcessStartInfo("dotnet", args)
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = new Process();
            p.StartInfo = startInfo;
            p.EnableRaisingEvents = true;

            // Use event-based async reads to avoid pipe buffer deadlocks
            var errors = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(); // MSBuild prints each error twice
            void Read(object _, DataReceivedEventArgs e) { if (e.Data?.Contains(": error ") == true) errors.TryAdd(e.Data.Trim(), 0); }
            p.OutputDataReceived += Read;
            p.ErrorDataReceived += Read;

            var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            p.Exited += (_, _) => exitTcs.TrySetResult(true);

            p.Start();
            LogStatus($"RunDotnetAsync: started PID={p.Id}");
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            // Wait for exit or timeout
            using var cts = new CancellationTokenSource(timeoutMs);
            using var reg = cts.Token.Register(() => exitTcs.TrySetResult(false));
            var exited = await exitTcs.Task.ConfigureAwait(false);

            if (exited)
            {
                // WaitForExit() with no args can hang if child processes still hold
                // redirected stream handles. Use a short timed wait instead.
                p.WaitForExit(5000);
                LogStatus($"RunDotnetAsync: done PID={p.Id} exit={p.ExitCode}");
                if (p.ExitCode != 0) foreach (var e in errors.Keys.Order().Take(20)) LogStatus(e);
                return p.ExitCode;
            }
            else
            {
                LogStatus($"RunDotnetAsync: TIMEOUT after {timeoutMs / 1000}s, killing PID={p.Id}...");
                try { p.Kill(entireProcessTree: true); } catch { }
                return -1;
            }
        }
        /// <summary>
        /// Async initialization method for the ProjectRunner. This is where you can perform any setup that needs to happen before tests are enumerated, such as reading configuration files, setting up logging, etc.
        /// </summary>
        /// <returns></returns>
        // Status file for diagnosing startup hangs
        private static readonly string StatusFile = Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "init_status.log");
        private static void LogStatus(string msg)
        {
            var tid = Environment.CurrentManagedThreadId;
            var isPool = Thread.CurrentThread.IsThreadPoolThread;
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [T{tid}{(isPool ? ",pool" : "")}] {msg}";
            Console.Error.WriteLine($"[PlaywrightMultiTest] {msg}");
            try { File.AppendAllText(StatusFile, line + "\n"); } catch { }
        }

        private async Task Init()
        {
            try { File.WriteAllText(StatusFile, ""); } catch { } // clear
            LogStatus("Init() started");

            string[] args = Environment.GetCommandLineArgs();
            // Support both --filter=VALUE and --filter VALUE formats.
            // dotnet test swallows --filter before it reaches us, so also honor
            // PLAYWRIGHT_TEST_FILTER env var as the reliable way to pass a filter
            // through the dotnet test harness.
            var filter = args.LastOrDefault(o => o.StartsWith("--filter="))?.Substring(9);
            if (filter == null)
            {
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (args[i] == "--filter")
                    {
                        filter = args[i + 1];
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(filter))
            {
                var envFilter = Environment.GetEnvironmentVariable("PMT_FILTER");
                if (string.IsNullOrEmpty(envFilter)) envFilter = Environment.GetEnvironmentVariable("PLAYWRIGHT_TEST_FILTER");
                if (!string.IsNullOrEmpty(envFilter)) filter = envFilter;
            }
            if (string.IsNullOrEmpty(filter)) filter = null;
            _filter = filter;
            LogStatus($"Filter: {(filter ?? "(none - run all)")}");


            LogStatus("Discovering projects...");
            var projects = ProjectDiscovery.GetWorkspaceRoot();
            LogStatus($"Found {projects.Count()} projects");
            // add tests to _tests list based on the projects found. You can use the ProjectDetails to determine what kind of project it is and how to get the tests from it. For example, if it's a Blazor WASM project, you might want to start a Playwright instance and navigate to the app to get the tests. If it's a console app, you might want to run the exe with a specific argument to get the tests.
            // PMT_SKIP_BROWSER=1: skip the browser lane entirely (no WASM publish, no Chrome). For desktop-only
            // scoped runs while another agent holds the GPU / browser; the default run still covers every lane.
            bool skipBrowser = Environment.GetEnvironmentVariable("PMT_SKIP_BROWSER") == "1";
            if (skipBrowser) LogStatus("PMT_SKIP_BROWSER=1: browser lane skipped (no WASM publish, no Chrome).");
            foreach (var project in projects)
            {
                if (project.AppProjectType == ProjectType.BlazorWasm && skipBrowser)
                {
                    LogStatus($"Skipping {project.Name} (PMT_SKIP_BROWSER=1).");
                    continue;
                }
                if (project.AppProjectType == ProjectType.BlazorWasm)
                {
                    var testableProject = new TestableBlazorWasm
                    {
                        ProjectDetails = project,
                    };
                    TestableProjects.Add(testableProject);

                    var buildTest = new ProjectTest(testableProject, $"Build {project.Name}");
                    testableProject.Tests.Add(buildTest);

                    var indexPath = Path.Combine(testableProject.ProjectDetails.WwwRoot, "index.html");

                    // build a publish version of the app for testing
                    LogStatus($"Publishing {project.Name}...");
                    var pubResult = await RunDotnetAsync($"publish \"{project.CsprojPath}\" -c Release", project.Directory).ConfigureAwait(false);
                    LogStatus($"Publish {project.Name}: exit={pubResult}");
                    if (pubResult != 0 || !File.Exists(indexPath))
                    {
                        // build failed
                        buildTest.SetError();
                        continue;
                    }

                    try
                    {
                        LogStatus("Installing Playwright browsers...");
                        var exitCode = Microsoft.Playwright.Program.Main(new[] { "install" });

                        if (exitCode != 0)
                        {
                            throw new Exception($"Playwright browser installation failed with exit code {exitCode}");
                        }

                        // start a static file server to serve the published output
                        // Fixed port so IndexedDB persists across runs (same origin = same IDB)
                        var _port = 5570;
                        var baseUrl = $"https://localhost:{_port}/";
                        testableProject.Server = new StaticFileServer(testableProject.ProjectDetails.WwwRoot, baseUrl);
                        // start https server to serve the Blazor WASM app
                        testableProject.Server.Start();

                        // create a playwright browser, navigate to the app, and enumerate the tests
                        LogStatus("Creating Playwright instance...");
                        testableProject.Playwright = await Playwright.CreateAsync().ConfigureAwait(false);
                        // launch browser
                        // Use persistent context so IndexedDB, localStorage, and
                        // File System Access permissions survive across test runs.
                        // This enables ShaderDebugService's debug folder persistence.
                        var userDataDir = Path.Combine(Path.GetTempPath(), "SpawnDev.RTC.PlaywrightProfile");
                        Directory.CreateDirectory(userDataDir);
                        // The profile's HTTP cache goes before every run (same step as the Codecs / VoxelEngine / ILGPU
                        // runners). A run publishes fresh files, so the cache holds nothing it needs; site storage stays.
                        // MEASURED here 2026-11-29: the page booted dotnet.js and assemblies cached from a publish hours
                        // earlier (they no longer existed in the publish folder being served), so browser tests ran OLD
                        // code and a test that unconditionally threw was reported as passing.
                        foreach (var cacheDir in new[] { "Cache", "Code Cache" })
                        {
                            var cachePath = Path.Combine(userDataDir, "Default", cacheDir);
                            try { if (Directory.Exists(cachePath)) Directory.Delete(cachePath, true); }
                            catch (Exception ex) { LogStatus($"Could not clear the profile's {cacheDir} ({ex.Message}); stale cached boot files would make the browser run old code"); }
                        }
                        LogStatus($"Launching Chromium (persistent profile: {userDataDir})...");
                        testableProject.BrowserContext = await testableProject.Playwright.Chromium.LaunchPersistentContextAsync(
                            userDataDir,
                            new BrowserTypeLaunchPersistentContextOptions
                            {
                                Headless = false,
                                // Installed Chrome, not Playwright's bundled Chromium: the bundled build exposes
                                // a SOFTWARE WebGPU adapter (swiftshader) and is not what users run (same as the
                                // ILGPU / ML / WebTorrent harnesses). PMT_BROWSER_CHANNEL overrides; "bundled"
                                // selects the bundled Chromium on purpose.
                                Channel = Environment.GetEnvironmentVariable("PMT_BROWSER_CHANNEL") switch
                                {
                                    "bundled" => null,
                                    string s => s,
                                    null => "chrome",
                                },
                                Args = new[]
                                {
                                    // No test here needs a GPU, so Chrome leaves it alone: a run disturbs nobody's measurement, and it works while the
                                    // graphics driver hangs (12-25: a browser that loaded it could not even be ended).
                                    "--disable-gpu",
                                    "--disable-software-rasterizer", // SwiftShader comes in through the Vulkan loader, which loads the driver too
                                    "--disable-gpu-process-for-dx12-info-collection",
                                    "--enable-features=FileSystemAccessPersistentPermission",
                                    "--no-sandbox",
                                    // Auto-grant file system write permission (no prompt)
                                    "--disable-features=FileSystemAccessPermissionPrompt",
                                    "--allow-file-access-from-files",
                                    // WebRTC: fake media devices for testing (no real camera/mic needed)
                                    "--use-fake-device-for-media-stream",
                                    "--use-fake-ui-for-media-stream",
                                    // Trust exactly the test server's certificate, by its public key, so the lane does not
                                    // depend on the machine trusting it (GATEGAMER does not: ERR_CERT_AUTHORITY_INVALID,
                                    // 2026-11-29). Chrome honours this only with a user data dir, which this profile is.
                                    $"--ignore-certificate-errors-spki-list={testableProject.Server.CertSpkiSha256Base64}",
                                }
                            }).ConfigureAwait(false);
                        testableProject.Browser = testableProject.BrowserContext.Browser;
                        // Grant all available permissions to avoid prompts
                        await testableProject.BrowserContext.GrantPermissionsAsync(
                            new[] { "clipboard-read", "clipboard-write", "camera", "microphone" }).ConfigureAwait(false);
                        // new page
                        testableProject.Page = await testableProject.BrowserContext.NewPageAsync().ConfigureAwait(false);

                        // Temporary: capture browser console output containing WGSL dumps to a log file
                        var wgslDumpDir = Path.Combine(project.Directory, "..", "PlaywrightMultiTest", "WGSLDumps");
                        Directory.CreateDirectory(wgslDumpDir);
                        var consoleLogPath = Path.Combine(wgslDumpDir, "browser_console.log");
                        File.WriteAllText(consoleLogPath, ""); // clear previous log
                        var wasmDumpChunks = new System.Collections.Generic.List<string>();
                        testableProject.Page.Console += (_, msg) =>
                        {
                            var text = msg.Text;
                            // Capture Wasm binary dumps: collect base64 chunks and write to disk
                            if (text.StartsWith("[Wasm_DUMP]"))
                            {
                                wasmDumpChunks.Add(text.Substring("[Wasm_DUMP]".Length));
                            }
                            else if (text.StartsWith("[Wasm_DUMP_END]") && wasmDumpChunks.Count > 0)
                            {
                                try
                                {
                                    var b64 = string.Join("", wasmDumpChunks);
                                    var bytes = Convert.FromBase64String(b64);
                                    var wasmPath = Path.Combine(wgslDumpDir, $"wasm_dump_{DateTime.Now:HHmmss}.wasm");
                                    File.WriteAllBytes(wasmPath, bytes);
                                    LogStatus($"Wasm binary dumped: {wasmPath} ({bytes.Length} bytes)");
                                }
                                catch (Exception ex) { LogStatus($"Wasm dump failed: {ex.Message}"); }
                                wasmDumpChunks.Clear();
                            }
                            else if (text.StartsWith("[Wasm_DUMP_START]"))
                            {
                                wasmDumpChunks.Clear();
                            }
                            // Only log messages related to WGSL dumps, Wasm worker traces, or errors
                            if (text.Contains("WGSL") || text.Contains("@compute") || text.Contains("@workgroup_size") || text.Contains("WGSL_DUMP") || text.Contains("GLSL_DUMP") || text.Contains("[WasmWorker]") || text.Contains("[Wasm") || text.Contains("CONV2D_TRACE") || text.Contains("TEX_UNIT") || text.Contains("PREPROCESS_TRACE") || text.Contains("LAYER_TRACE") || text.Contains("LOGITS_TRACE") || text.Contains("CPU_LOGITS") || text.Contains("DISP_TRACE") || text.Contains("TF_OFFSET") || msg.Type == "error")
                            {
                                try
                                {
                                    File.AppendAllText(consoleLogPath, $"[{msg.Type}] {text}\n---END_MSG---\n");
                                }
                                catch { }
                            }
                        };

                        // go to the app's unit tests page.
                        var testPageUrl = new Uri(new Uri(baseUrl), testableProject.TestPage).ToString();
                        LogStatus($"Navigating to {testPageUrl}...");
                        await testableProject.Page.GotoAsync(testPageUrl).ConfigureAwait(false);
                        LogStatus("Page loaded, waiting for test table...");

                        // wait for tests to load
                        await testableProject.Page.WaitForSelectorAsync("table.unit-test-ready", new() { Timeout = 30000 }).ConfigureAwait(false);
                        LogStatus("Test table ready");

                        // Enumerate test rows via a single Page.EvaluateAsync round-trip
                        // instead of one IPC per cell. With ~1000+ rows the per-row
                        // approach took 2-5 minutes of dead time after page render;
                        // batch scrape collapses that to sub-second. Per Tuvok's
                        // 2026-04-25 PMT-enumeration-speedup DevComms.
                        var rowsJson = await testableProject.Page.EvaluateAsync<JsonElement>(@"() => {
                            const rows = document.querySelectorAll('table.unit-test-view tbody tr');
                            return Array.from(rows).map(r => ({
                                typeName: r.querySelector('.test-type-name')?.textContent ?? '',
                                methodName: r.querySelector('.test-method-name')?.textContent ?? ''
                            }));
                        }").ConfigureAwait(false);

                        int totalRows = rowsJson.GetArrayLength();
                        for (int i = 0; i < totalRows; i++)
                        {
                            var row = rowsJson[i];
                            var typeName = row.GetProperty("typeName").GetString() ?? "";
                            var methodName = row.GetProperty("methodName").GetString() ?? "";

                            var rowTest = new ProjectTest(testableProject, typeName, methodName, testPageUrl);

                            if (filter != null && !FilterMatches(filter, rowTest))
                            {
                                continue;
                            }

                            testableProject.Tests.Add(rowTest);
                            _filterSelected++;
                        }
                        LogStatus($"Browser tests enumerated: {testableProject.Tests.Count} tests");

                    }
                    catch (Exception ex)
                    {
                        LogStatus($"Error initializing {project.Name}: {ex.Message}");
                        // The whole browser lane is missing: that must FAIL the run, not just log (it reported Passed with no browser test in it,
                        // found in SpawnDev.WebTorrent 2026-12-15).
                        buildTest.SetError($"{project.Name} published, but its browser lane did not start, so NO browser test ran: {ex.Message}");
                        // A lane that cannot start must FAIL the run, never vanish from it. MEASURED on GATEGAMER 2026-11-29:
                        // the page did not load (ERR_CERT_AUTHORITY_INVALID), this catch only logged, and the run reported
                        // 190 passed / 2 failed with all ~160 browser tests silently missing.
                        var initTest = new ProjectTest(testableProject, $"Init {project.Name}");
                        initTest.SetError($"Browser lane did not start: {ex.Message}");
                        testableProject.Tests.Add(initTest);
                    }
                }
                else if (project.AppProjectType == ProjectType.Exe)
                {
                    // enumerate tests by calling the console app. by default it will return a list of the tests in the exe

                    var testableProject = new TestableConsole
                    {
                        ProjectDetails = project,
                    };
                    TestableProjects.Add(testableProject);

                    var buildTest = new ProjectTest(testableProject, $"Build {project.Name}");
                    testableProject.Tests.Add(buildTest);

                    // build a publish version of the app for testing
                    LogStatus($"Publishing {project.Name}...");
                    var pubResult = await RunDotnetAsync($"publish \"{project.CsprojPath}\" -c Release", project.Directory).ConfigureAwait(false);
                    LogStatus($"Publish {project.Name}: exit={pubResult}");
                    var publishedBinary = project.ExistingPublishBinary;
                    if (pubResult != 0 || string.IsNullOrEmpty(publishedBinary))
                    {
                        // build failed
                        buildTest.SetError();
                        continue;
                    }

                    // get list of tests by running the exe with a specific argument
                    LogStatus($"Enumerating tests from {Path.GetFileName(publishedBinary)}...");
                    var result = await ProcessRunner.Run(publishedBinary).ConfigureAwait(false);
                    LogStatus($"Enumeration done: exit={result.ExitCode}, lines={result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length}");
                    var testList = result.Text.Split(new[] { '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    foreach (var test in testList)
                    {
                        // get test type name
                        var typeName = test.Split(".")[0];

                        // get test method name
                        var methodName = test.Split(".")[1];

                        var rowTest = new ProjectTest(testableProject, typeName!, methodName!);
                        if (filter != null && !FilterMatches(filter, rowTest))
                        {
                            continue;
                        }
                        testableProject.Tests.Add(rowTest);
                        _filterSelected++;

                        rowTest.TestFunc = async (page) =>
                        {
                            var result = await ProcessRunner.Run(publishedBinary, rowTest.Name, timeout: 120_000).ConfigureAwait(false);
                            var resultLines = result.Text.Split(new[] { '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                            var testResltTest = resultLines.LastOrDefault(o => o.StartsWith("TEST: "))?.Substring(6);
                            var unitTest = testResltTest != null ? JsonSerializer.Deserialize<UnitTest>(testResltTest) : null;
                            if (unitTest == null)
                            {
                                throw new Exception("Test run failed");
                            }
                            var stateMessage = unitTest.ResultText;
                            rowTest.Result = unitTest.Result;

                            if (rowTest.Result == TestResult.Unsupported)
                            {
                                if (string.IsNullOrWhiteSpace(stateMessage))
                                {
                                    stateMessage = "Skipped";
                                }
                            }
                            else if (rowTest.Result == TestResult.Error)
                            {
                                // Use the actual error details from the test runner, not just
                                // the result enum name ("Error"). unitTest.Error contains the
                                // real exception message and stack trace.
                                var errorDetail = !string.IsNullOrWhiteSpace(unitTest.Error)
                                    ? unitTest.Error
                                    : stateMessage;
                                if (string.IsNullOrWhiteSpace(errorDetail))
                                {
                                    errorDetail = "Failed";
                                }
                                rowTest.ResultMessage = errorDetail;
                                throw new Exception(errorDetail);
                            }
                            else
                            {
                                if (string.IsNullOrWhiteSpace(stateMessage))
                                {
                                    stateMessage = "Success";
                                }
                            }

                            rowTest.ResultMessage = stateMessage;
                            rowTest.Result = unitTest.Result;
                            var nmtt = true;
                        };
                    }

                    var nmt11 = true;
                }
            }
            LogStatus($"Init() complete. Total projects={TestableProjects.Count}, " +
                $"total tests={TestableProjects.Sum(p => p.Tests.Count)}");
            var nmt = true;
        }
        IEnumerable<TestCaseData>? _TestCases;
        public IEnumerable<TestCaseData> TestCases => _TestCases ??= GetPlaywrightTasks();

        /// <summary>
        /// Returns all the tests that are found. This is called before StartUp, so you should not rely on any services or infrastructure being available when this is called. You can return any tests you want to run here, and they will be run by the test runner.
        /// </summary>
        /// <returns></returns>
        /// <summary>One harness-level test, or none when the run's filter does not select it.</summary>
        private static IEnumerable<TestCaseData> Synthetic(TestableProject owner, string typeName, string methodName, Func<IPage, Task> testFunc)
        {
            var test = new ProjectTest(owner, typeName, methodName) { TestFunc = testFunc };
            if (_filter != null && !FilterMatches(_filter, test)) yield break;
            _filterSelected++;
            yield return new TestCaseData(test).SetName($"{typeName}.{methodName}").SetCategory(typeName);
        }

        public IEnumerable<TestCaseData> GetPlaywrightTasks()
        {
            Debug.WriteLine("GetPlaywrightTasks()");
            foreach (var testableProject in TestableProjects)
            {
                foreach (var test in testableProject.Tests)
                {
                    var testCaseData = new TestCaseData(test).SetName(test.Name).SetCategory(test.TestTypeName ?? test.Name);
                    yield return testCaseData;
                }
            }
            // Generic-signaling client tests: TrackerSignalingClient + RtcPeerConnectionRoomHandler.
            // Prove SpawnDev.RTC consumers can do serverless WebRTC signaling with zero WebTorrent
            // references. Desktop peers, no 30s UnitTestRunner limit.
            foreach (var testableProject in TestableProjects)
            {
                if (testableProject is TestableBlazorWasm blazor2)
                {
                    // Every harness-level test goes through Synthetic(), which applies the filter. Before
                    // 2026-11-29 these were yielded unconditionally, so a scoped run still ran all of them.
                    var synthetic = new List<TestCaseData>();
                    synthetic.AddRange(Synthetic(blazor2, "Signaling", "Embedded_TwoPeers", async (_) => await SignalingEmbeddedTest(blazor2)));
                    synthetic.AddRange(Synthetic(blazor2, "Signaling", "ReAnnounce_KeepsEstablishedConnection", async (_) => await SignalingReAnnounceKeepsConnectionTest(blazor2)));
                    synthetic.AddRange(Synthetic(blazor2, "Signaling", "Live_OpenWebTorrent", async (_) => await SignalingLiveTest()));
                    synthetic.AddRange(Synthetic(blazor2, "Signaling", "CrossPlatform_BrowserDesktop", async (page) => await SignalingCrossPlatformTest(page, blazor2, browserFirst: false)));
                    synthetic.AddRange(Synthetic(blazor2, "Signaling", "CrossPlatform_BrowserFirst", async (page) => await SignalingCrossPlatformTest(page, blazor2, browserFirst: true)));
                    synthetic.AddRange(Synthetic(blazor2, "Signaling", "RoomIsolation", async (_) => await SignalingRoomIsolationTest(blazor2)));
                    synthetic.AddRange(Synthetic(blazor2, "ServerApp", "SmokeTest", async (_) => await ServerAppSmokeTest()));
                    foreach (var tc in synthetic) yield return tc;

                    // Interop with real JS WebTorrent library is verified manually against
                    // hub.spawndev.com (2026-04-22): JS WebTorrent browser -> JS WebTorrent
                    // browser works, JS WebTorrent browser -> SpawnDev.WebTorrent C# client
                    // works. An automated Playwright version was attempted with two WebTorrent
                    // instances in one browser page but fails because a single browser process
                    // can't cleanly loopback-WebRTC between two in-page clients sharing the
                    // same device. A proper automated version needs two browser contexts, out
                    // of scope for this release; the tracker wire itself is already exercised
                    // by Signaling.CrossPlatform_BrowserDesktop + Signaling.Embedded_TwoPeers
                    // + Signaling.RoomIsolation + ServerApp.SmokeTest.

                    break;
                }
            }

            // A scope that selects nothing must FAIL, not pass green (same rule as the ILGPU harness).
            if (_filter != null && _filterSelected == 0)
            {
                var owner = TestableProjects.FirstOrDefault();
                if (owner != null)
                {
                    var scopeTest = new ProjectTest(owner, "Scope", "FilterSelectedNothing")
                    {
                        TestFunc = (_) => throw new Exception($"PMT_FILTER='{_filter}' selected 0 tests. The filter is a comma-separated list of substrings of the test's type or method name."),
                    };
                    yield return new TestCaseData(scopeTest).SetName("Scope.FilterSelectedNothing").SetCategory("Scope");
                }
            }
        }

        /// <summary>
        /// Launches <c>SpawnDev.RTC.ServerApp</c> as a subprocess on its default port
        /// (5590), waits for it to become healthy, and exercises the three public
        /// endpoints (<c>/</c>, <c>/health</c>, <c>/stats</c>) plus one real announce
        /// via <see cref="SpawnDev.RTC.Signaling.TrackerSignalingClient"/>. Verifies
        /// the documented JSON shapes so consumers who build monitoring dashboards or
        /// alerting against these endpoints have a contract they can rely on.
        /// </summary>
        private static async Task ServerAppSmokeTest()
        {
            var serverAppDir = FindServerAppDirectory();
            if (serverAppDir == null)
            {
                throw new Exception("SpawnDev.RTC.ServerApp project not found on disk");
            }
            const int port = 5590;
            var baseUrl = $"http://localhost:{port}";

            // A ServerApp left behind by a killed run would answer in place of this build, and nothing would fail.
            using (var probe = new HttpClient())
            {
                bool answered = false;
                try { using var r = await probe.GetAsync($"{baseUrl}/health"); answered = true; }
                catch (HttpRequestException) { }
                if (answered) throw new Exception($"Something already answers on {baseUrl} (a ServerApp left over from another run?). Stop it first: this test would run against it, not this build.");
            }

            var proc = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo("dotnet", "run -c Debug")
                {
                    WorkingDirectory = serverAppDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    Environment = { ["ASPNETCORE_URLS"] = baseUrl },
                },
                EnableRaisingEvents = true,
            };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) LogStatus($"[ServerApp] {e.Data}"); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) LogStatus($"[ServerApp-err] {e.Data}"); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            try
            {
                using var http = new HttpClient();

                // Wait for /health to be reachable. ServerApp is a trimmed host with no
                // heavy deps, so it should be up within a few seconds on a cold dotnet run
                // (first run may take longer due to JIT + publish).
                string? healthJson = null;
                for (int i = 0; i < 60; i++)
                {
                    if (proc.HasExited) throw new Exception($"ServerApp exited with code {proc.ExitCode} while starting");
                    try
                    {
                        var r = await http.GetAsync($"{baseUrl}/health");
                        if (r.IsSuccessStatusCode) { healthJson = await r.Content.ReadAsStringAsync(); break; }
                    }
                    catch { }
                    await Task.Delay(1000);
                }
                if (healthJson == null) throw new Exception($"ServerApp /health unreachable after 60s on {baseUrl}");

                var health = System.Text.Json.JsonDocument.Parse(healthJson).RootElement;
                if (!health.TryGetProperty("status", out var statusEl) || statusEl.GetString() != "ok")
                    throw new Exception($"Expected /health.status='ok', got: {healthJson}");
                if (!health.TryGetProperty("rooms", out _)) throw new Exception($"/health missing 'rooms': {healthJson}");
                if (!health.TryGetProperty("peers", out _)) throw new Exception($"/health missing 'peers': {healthJson}");

                // Root endpoint: identity + endpoints list + webtorrentCompatible flag
                var rootJson = await http.GetStringAsync(baseUrl + "/");
                var root = System.Text.Json.JsonDocument.Parse(rootJson).RootElement;
                if (!root.TryGetProperty("name", out var nameEl) || nameEl.GetString() != "SpawnDev.RTC.ServerApp")
                    throw new Exception($"Expected /.name='SpawnDev.RTC.ServerApp', got: {rootJson}");
                if (!root.TryGetProperty("webtorrentCompatible", out var compatEl) || !compatEl.GetBoolean())
                    throw new Exception($"Expected webtorrentCompatible=true, got: {rootJson}");

                // Real announce - pushes the room count on /stats up from 0
                var room = SpawnDev.RTC.Signaling.RoomKey.FromString("smoke-" + Guid.NewGuid().ToString("N")[..6]);
                var peerId = NewRandomPeerId();
                await using (var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient(
                    baseUrl.Replace("http://", "ws://") + "/announce", peerId))
                {
                    var connected = new TaskCompletionSource();
                    client.OnConnected += () => connected.TrySetResult();
                    if (await Task.WhenAny(connected.Task, Task.Delay(10_000)) != connected.Task)
                        throw new Exception("Client did not connect to ServerApp within 10s");

                    var handler = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(
                        new SpawnDev.RTC.RTCPeerConnectionConfig());
                    client.Subscribe(room, handler);
                    await client.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 1 });
                    // Allow the tracker to register the announce before we query /stats
                    await Task.Delay(500);

                    var statsJson = await http.GetStringAsync(baseUrl + "/stats");
                    var stats = System.Text.Json.JsonDocument.Parse(statsJson).RootElement;
                    if (!stats.TryGetProperty("rooms", out var roomsEl)) throw new Exception($"/stats missing 'rooms': {statsJson}");
                    if (!stats.TryGetProperty("totalPeers", out var tpEl)) throw new Exception($"/stats missing 'totalPeers': {statsJson}");
                    if (!stats.TryGetProperty("roomDetails", out var rdEl)) throw new Exception($"/stats missing 'roomDetails': {statsJson}");
                    if (roomsEl.GetInt32() < 1) throw new Exception($"Expected >= 1 room after announce, got: {statsJson}");
                    if (tpEl.GetInt32() < 1) throw new Exception($"Expected >= 1 peer after announce, got: {statsJson}");
                    if (rdEl.ValueKind != System.Text.Json.JsonValueKind.Array) throw new Exception($"Expected roomDetails array, got: {statsJson}");

                    // The key of a room is what lets a stranger join it: not in any of its forms.
                    foreach (var form in new[] { room.ToHex(), room.ToWireString(), System.Text.Json.JsonSerializer.Serialize(room.ToWireString()).Trim('"') })
                        if (statsJson.Contains(form, StringComparison.OrdinalIgnoreCase)) throw new Exception($"/stats shows the key of a room: {statsJson}");
                    if (statsJson.Contains("roomKey", StringComparison.OrdinalIgnoreCase)) throw new Exception($"/stats has a roomKey field: {statsJson}");

                    // Each roomDetails entry must carry peers / seeders / leechers counts
                    foreach (var rd in rdEl.EnumerateArray())
                    {
                        if (!rd.TryGetProperty("peers", out _)) throw new Exception($"roomDetails entry missing 'peers': {statsJson}");
                        if (!rd.TryGetProperty("seeders", out _)) throw new Exception($"roomDetails entry missing 'seeders': {statsJson}");
                        if (!rd.TryGetProperty("leechers", out _)) throw new Exception($"roomDetails entry missing 'leechers': {statsJson}");
                    }
                }

                LogStatus("[ServerApp.SmokeTest] SUCCESS - /health, /, /stats, /announce all behaved");
            }
            finally
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try { proc.Dispose(); } catch { }
            }
        }

        private static string? FindServerAppDirectory()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "SpawnDev.RTC.ServerApp", "SpawnDev.RTC.ServerApp.csproj");
                if (File.Exists(candidate)) return Path.GetDirectoryName(candidate);
                dir = dir.Parent;
            }
            return null;
        }

        /// <summary>
        /// Two raw WebSocket clients announce into two different rooms against the embedded
        /// <c>SpawnDev.RTC.Server</c> tracker. Each verifies the tracker's announce response
        /// contains only peers from its own room - peers in room A must never appear in the
        /// peer list delivered to room B's peer, and vice versa. Exercises the library's
        /// public <c>UseRtcSignaling</c> surface directly via the dogfooded embedded server.
        /// </summary>
        private static async Task SignalingRoomIsolationTest(TestableBlazorWasm blazorProj)
        {
            var trackerUrl = blazorProj.Server!.Url.TrimEnd('/').Replace("https://", "wss://") + "/announce";
            var roomA = SpawnDev.RTC.Signaling.RoomKey.FromString("iso-A-" + Guid.NewGuid().ToString("N")[..6]).ToWireString();
            var roomB = SpawnDev.RTC.Signaling.RoomKey.FromString("iso-B-" + Guid.NewGuid().ToString("N")[..6]).ToWireString();
            var peerA = "-RT0100-" + Guid.NewGuid().ToString("N")[..12];
            var peerB = "-RT0100-" + Guid.NewGuid().ToString("N")[..12];
            LogStatus($"[Signaling Isolation] Rooms A={roomA.Length} bytes, B={roomB.Length} bytes, peers A={peerA[..8]}, B={peerB[..8]}");

            using var wsA = new System.Net.WebSockets.ClientWebSocket();
            wsA.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            using var wsB = new System.Net.WebSockets.ClientWebSocket();
            wsB.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await wsA.ConnectAsync(new Uri(trackerUrl), cts.Token);
            await wsB.ConnectAsync(new Uri(trackerUrl), cts.Token);
            LogStatus("[Signaling Isolation] Both WS connected");

            await SendIsolationAnnounce(wsA, roomA, peerA, cts.Token);
            await SendIsolationAnnounce(wsB, roomB, peerB, cts.Token);

            var respA = await ReceiveOneJsonObject(wsA, cts.Token);
            var respB = await ReceiveOneJsonObject(wsB, cts.Token);
            LogStatus($"[Signaling Isolation] A response: {respA}");
            LogStatus($"[Signaling Isolation] B response: {respB}");

            var docA = System.Text.Json.JsonDocument.Parse(respA);
            var docB = System.Text.Json.JsonDocument.Parse(respB);
            var peersA = docA.RootElement.TryGetProperty("peers", out var pA) && pA.ValueKind == System.Text.Json.JsonValueKind.Array
                ? pA.EnumerateArray().Select(e => e.GetProperty("peer_id").GetString()!).ToArray()
                : Array.Empty<string>();
            var peersB = docB.RootElement.TryGetProperty("peers", out var pB) && pB.ValueKind == System.Text.Json.JsonValueKind.Array
                ? pB.EnumerateArray().Select(e => e.GetProperty("peer_id").GetString()!).ToArray()
                : Array.Empty<string>();

            if (peersA.Contains(peerB)) throw new Exception($"Room isolation broken: A saw B ({peerB}) in its peer list");
            if (peersB.Contains(peerA)) throw new Exception($"Room isolation broken: B saw A ({peerA}) in its peer list");

            // Rely on `using var` to tear down the sockets. Explicit CloseAsync here raced
            // with the server's receive loop and tripped WebSocketException on some runs.
            LogStatus("[Signaling Isolation] SUCCESS - rooms are isolated");
        }

        private static async Task SendIsolationAnnounce(System.Net.WebSockets.ClientWebSocket ws, string roomKey, string peerId, CancellationToken ct)
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                action = "announce",
                info_hash = roomKey,
                peer_id = peerId,
                uploaded = 0,
                downloaded = 0,
                left = 1,
                @event = "started",
                numwant = 10,
            }, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            var bytes = System.Text.Encoding.UTF8.GetBytes(payload);
            await ws.SendAsync(bytes, System.Net.WebSockets.WebSocketMessageType.Text, true, ct);
        }

        private static async Task<string> ReceiveOneJsonObject(System.Net.WebSockets.ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[16384];
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                    throw new Exception("WS closed before announce response arrived");
                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) break;
            }
            return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        // ============================================================
        // Signaling.* tests - exercise the new TrackerSignalingClient +
        // RtcPeerConnectionRoomHandler surface (zero WebTorrent refs).
        // ============================================================

        /// <summary>
        /// Two desktop peers using <see cref="SpawnDev.RTC.Signaling.TrackerSignalingClient"/>
        /// and <see cref="SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler"/> announce to the
        /// same <see cref="SpawnDev.RTC.Signaling.RoomKey"/> on the embedded tracker, exchange
        /// offer/answer, open a data channel, and pass messages both directions.
        /// </summary>
        /// <summary>
        /// Socket options for a desktop client of the test server's tracker: accept the server's own test certificate by its
        /// SHA-256 (pinned, not "accept anything"), so the run does not depend on the machine trusting it.
        /// </summary>
        private static Action<System.Net.WebSockets.ClientWebSocketOptions> PinTestCert(TestableBlazorWasm blazorProj)
        {
            var pin = blazorProj.Server!.CertSha256;
            return o => o.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                errors == System.Net.Security.SslPolicyErrors.None
                || (cert != null && string.Equals(cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase));
        }

        private static async Task SignalingEmbeddedTest(TestableBlazorWasm blazorProj)
        {
            var trackerUrl = blazorProj.Server!.Url.TrimEnd('/').Replace("https://", "wss://") + "/announce";
            var room = SpawnDev.RTC.Signaling.RoomKey.FromString("signaling-embedded-" + Guid.NewGuid().ToString("N")[..6]);
            LogStatus($"[Signaling Embedded] URL: {trackerUrl}, Room: {room.ToHex()[..8]}...");

            var config = new SpawnDev.RTC.RTCPeerConnectionConfig
            {
                IceServers = new[] { new SpawnDev.RTC.RTCIceServerConfig { Urls = new[] { "stun:stun.l.google.com:19302" } } }
            };

            var peerIdA = NewRandomPeerId();
            var peerIdB = NewRandomPeerId();
            LogStatus($"[Signaling Embedded] peerIdA={Convert.ToHexString(peerIdA).ToLowerInvariant()[..8]} peerIdB={Convert.ToHexString(peerIdB).ToLowerInvariant()[..8]}");

            var msgFromB = new TaskCompletionSource<string>();
            var handlerA = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(config);
            handlerA.OnPeerConnectionCreated = (pc, id) =>
            {
                LogStatus($"[Signaling Embedded] A created pc path={(id.Length == 0 ? "OUTBOUND-OFFER" : "INBOUND-OFFER:" + id[..8])}");
                return Task.CompletedTask;
            };
            handlerA.OnDataChannel += (ch, id) =>
            {
                LogStatus($"[Signaling Embedded] A got dc '{ch.Label}' state={ch.ReadyState}");
                ch.OnStringMessage += m => { LogStatus($"[Signaling Embedded] A got: {m}"); msgFromB.TrySetResult(m); };
                // Send once the channel is open (a send on a connecting channel throws, as in browsers; it was sent after a fixed 500 ms).
                void SendA() { ch.Send("from A"); LogStatus("[Signaling Embedded] A sent"); }
                ch.OnOpen += () => { LogStatus("[Signaling Embedded] A dc open"); SendA(); };
                if (ch.ReadyState == "open") SendA();
            };
            handlerA.OnPeerConnection += (_, id) => LogStatus($"[Signaling Embedded] A peer: {id[..8]}");

            var msgFromA = new TaskCompletionSource<string>();
            var handlerB = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(config);
            handlerB.OnPeerConnectionCreated = (pc, id) =>
            {
                LogStatus($"[Signaling Embedded] B created pc path={(id.Length == 0 ? "OUTBOUND-OFFER" : "INBOUND-OFFER:" + id[..8])}");
                return Task.CompletedTask;
            };
            handlerB.OnDataChannel += (ch, id) =>
            {
                LogStatus($"[Signaling Embedded] B got dc '{ch.Label}' state={ch.ReadyState}");
                ch.OnStringMessage += m => { LogStatus($"[Signaling Embedded] B got: {m}"); msgFromA.TrySetResult(m); };
                void SendB() { ch.Send("from B"); LogStatus("[Signaling Embedded] B sent"); }
                ch.OnOpen += () => { LogStatus("[Signaling Embedded] B dc open"); SendB(); };
                if (ch.ReadyState == "open") SendB();
            };
            handlerB.OnPeerConnection += (_, id) => LogStatus($"[Signaling Embedded] B peer: {id[..8]}");

            await using var clientA = new SpawnDev.RTC.Signaling.TrackerSignalingClient(trackerUrl, peerIdA, PinTestCert(blazorProj));
            await using var clientB = new SpawnDev.RTC.Signaling.TrackerSignalingClient(trackerUrl, peerIdB, PinTestCert(blazorProj));

            clientA.OnConnected += () => LogStatus("[Signaling Embedded] A connected");
            clientB.OnConnected += () => LogStatus("[Signaling Embedded] B connected");
            clientA.OnWarning += w => LogStatus($"[Signaling Embedded] A warning: {w}");
            clientB.OnWarning += w => LogStatus($"[Signaling Embedded] B warning: {w}");

            clientA.Subscribe(room, handlerA);
            clientB.Subscribe(room, handlerB);

            await clientA.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 5 });
            await Task.Delay(1000);
            await clientB.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 5 });

            var rA = await Task.WhenAny(msgFromB.Task, Task.Delay(25000));
            var rB = await Task.WhenAny(msgFromA.Task, Task.Delay(25000));

            handlerA.Dispose();
            handlerB.Dispose();

            if (rA != msgFromB.Task) throw new Exception("A did not receive from B via new signaling client");
            if (rB != msgFromA.Task) throw new Exception("B did not receive from A via new signaling client");
            LogStatus($"[Signaling Embedded] SUCCESS - A got: {await msgFromB.Task}, B got: {await msgFromA.Task}");
        }

        /// <summary>
        /// An ESTABLISHED connection survives re-announces. Two desktop peers connect through the embedded tracker, then B
        /// re-announces 12 more times, each with fresh offers that A sees. Before the fix, the glare tie-break (lowest offer id
        /// wins) also applied to a connected incumbent, so each round had ~50% odds of closing the live connection and
        /// replacing it (SpawnDev.Swarm lost sessions every ~30 s re-announce, 2026-11-29); 12 rounds pass unfixed ~1 in 4096.
        /// Asserts the original connections stay connected on both sides, no replacement is ever installed, and a message
        /// still crosses on the ORIGINAL channel afterwards.
        /// </summary>
        private static async Task SignalingReAnnounceKeepsConnectionTest(TestableBlazorWasm blazorProj)
        {
            var trackerUrl = blazorProj.Server!.Url.TrimEnd('/').Replace("https://", "wss://") + "/announce";
            var room = SpawnDev.RTC.Signaling.RoomKey.FromString("signaling-reannounce-" + Guid.NewGuid().ToString("N")[..6]);
            var config = new SpawnDev.RTC.RTCPeerConnectionConfig();
            var gate = new object();
            int installsA = 0, installsB = 0;
            SpawnDev.RTC.IRTCPeerConnection? lastA = null, lastB = null;
            var lastInstall = DateTime.UtcNow;
            var channelsA = new List<SpawnDev.RTC.IRTCDataChannel>();
            var gotOnB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handlerA = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(config);
            using var handlerB = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(config);
            // Both peers announce, so the tracker pairs them both ways (a real simultaneous dial): the glare tie-break closes
            // one connection during setup, which is correct. The test therefore waits for setup to settle and uses the
            // SURVIVING connections as its baseline (a first version grabbed the first install, which was the loser).
            handlerA.OnPeerConnection += (pc, _) => { lock (gate) { installsA++; lastA = pc; lastInstall = DateTime.UtcNow; } };
            handlerB.OnPeerConnection += (pc, _) => { lock (gate) { installsB++; lastB = pc; lastInstall = DateTime.UtcNow; } };
            handlerA.OnDataChannel += (ch, _) => { lock (gate) channelsA.Add(ch); };
            handlerB.OnDataChannel += (ch, _) => ch.OnStringMessage += m => gotOnB.TrySetResult(m);

            await using var clientA = new SpawnDev.RTC.Signaling.TrackerSignalingClient(trackerUrl, NewRandomPeerId(), PinTestCert(blazorProj));
            await using var clientB = new SpawnDev.RTC.Signaling.TrackerSignalingClient(trackerUrl, NewRandomPeerId(), PinTestCert(blazorProj));
            clientA.Subscribe(room, handlerA);
            clientB.Subscribe(room, handlerB);
            await clientA.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 5 });
            await Task.Delay(1000);
            await clientB.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 5 });

            // Settled: both current connections connected, and no install for 3 s.
            var deadline = DateTime.UtcNow.AddSeconds(45);
            SpawnDev.RTC.IRTCPeerConnection? a = null, b = null;
            while (DateTime.UtcNow < deadline)
            {
                lock (gate) { a = lastA; b = lastB; }
                bool quiet; lock (gate) quiet = DateTime.UtcNow - lastInstall > TimeSpan.FromSeconds(3);
                if (a?.ConnectionState == "connected" && b?.ConnectionState == "connected" && quiet) break;
                await Task.Delay(200);
            }
            if (a?.ConnectionState != "connected" || b?.ConnectionState != "connected") throw new Exception($"never settled: A {a?.ConnectionState}, B {b?.ConnectionState}");
            SpawnDev.RTC.IRTCDataChannel? channel;
            int baseA, baseB;
            lock (gate) { baseA = installsA; baseB = installsB; channel = channelsA.LastOrDefault(c => c.ReadyState == "open"); }
            if (channel == null) throw new Exception("no open channel on A after setup");

            for (int i = 0; i < 12; i++)
            {
                await clientB.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { NumWant = 5 });
                await Task.Delay(700);
            }
            await Task.Delay(2000);

            if (a.ConnectionState != "connected" || b.ConnectionState != "connected")
                throw new Exception($"a re-announce closed the established connection: A {a.ConnectionState}, B {b.ConnectionState}");
            lock (gate)
                if (installsA != baseA || installsB != baseB)
                    throw new Exception($"a re-announce replaced the established connection (installs A {baseA}->{installsA}, B {baseB}->{installsB})");
            channel.Send("still here");
            var got = await gotOnB.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (got != "still here") throw new Exception($"wrong message: {got}");
            LogStatus("[Signaling ReAnnounce] SUCCESS - 12 re-announces, original connection kept and still carries messages");
        }

        /// <summary>
        /// Two desktop peers using <see cref="SpawnDev.RTC.Signaling.TrackerSignalingClient"/>
        /// meet via the live <c>wss://tracker.openwebtorrent.com</c> tracker, exchange offer/answer,
        /// and pass messages both directions. Proves the new client is wire-compatible with the
        /// public tracker fleet.
        /// </summary>
        private static async Task SignalingLiveTest()
        {
            const string trackerUrl = "wss://tracker.openwebtorrent.com";
            var room = SpawnDev.RTC.Signaling.RoomKey.FromString("signaling-live-" + Guid.NewGuid().ToString("N")[..8]);
            LogStatus($"[Signaling Live] Tracker: {trackerUrl}, Room: {room.ToHex()[..8]}...");

            var config = new SpawnDev.RTC.RTCPeerConnectionConfig
            {
                IceServers = new[] { new SpawnDev.RTC.RTCIceServerConfig { Urls = new[] { "stun:stun.l.google.com:19302" } } }
            };

            var peerIdA = NewRandomPeerId();
            var peerIdB = NewRandomPeerId();

            var msgFromB = new TaskCompletionSource<string>();
            var handlerA = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(config);
            handlerA.OnDataChannel += (ch, _) =>
            {
                ch.OnStringMessage += m => { LogStatus($"[Signaling Live] A got: {m}"); msgFromB.TrySetResult(m); };
                // Send once OPEN: the answerer's channel surfaces before it opens, and a fixed 500 ms delay sometimes sent
                // into a channel that was not open yet, dropping the message (failed once on PIGEON, 2026-11-29).
                void SendA() { ch.Send("live A"); LogStatus("[Signaling Live] A sent"); }
                ch.OnOpen += () => { LogStatus("[Signaling Live] A dc open"); SendA(); };
                if (ch.ReadyState == "open") SendA();
            };
            handlerA.OnPeerConnection += (_, id) => LogStatus($"[Signaling Live] A peer: {id[..8]}");

            var msgFromA = new TaskCompletionSource<string>();
            var handlerB = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(config);
            handlerB.OnDataChannel += (ch, _) =>
            {
                ch.OnStringMessage += m => { LogStatus($"[Signaling Live] B got: {m}"); msgFromA.TrySetResult(m); };
                // Send once OPEN: the answerer's channel surfaces before it opens, and a fixed 500 ms delay sometimes sent
                // into a channel that was not open yet, dropping the message (failed once on PIGEON, 2026-11-29).
                void SendB() { ch.Send("live B"); LogStatus("[Signaling Live] B sent"); }
                ch.OnOpen += () => { LogStatus("[Signaling Live] B dc open"); SendB(); };
                if (ch.ReadyState == "open") SendB();
            };
            handlerB.OnPeerConnection += (_, id) => LogStatus($"[Signaling Live] B peer: {id[..8]}");

            await using var clientA = new SpawnDev.RTC.Signaling.TrackerSignalingClient(trackerUrl, peerIdA);
            await using var clientB = new SpawnDev.RTC.Signaling.TrackerSignalingClient(trackerUrl, peerIdB);

            clientA.OnConnected += () => LogStatus("[Signaling Live] A connected");
            clientB.OnConnected += () => LogStatus("[Signaling Live] B connected");

            clientA.Subscribe(room, handlerA);
            clientB.Subscribe(room, handlerB);

            await clientA.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 5 });
            await Task.Delay(2000);
            await clientB.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 5 });

            var rA = await Task.WhenAny(msgFromB.Task, Task.Delay(45000));
            var rB = await Task.WhenAny(msgFromA.Task, Task.Delay(45000));

            handlerA.Dispose();
            handlerB.Dispose();

            if (rA != msgFromB.Task) throw new Exception("A did not receive from B via live tracker");
            if (rB != msgFromA.Task) throw new Exception("B did not receive from A via live tracker");
            LogStatus($"[Signaling Live] SUCCESS - A got: {await msgFromB.Task}, B got: {await msgFromA.Task}");
        }

        /// <summary>
        /// Cross-platform signaling test: desktop peer uses <see cref="SpawnDev.RTC.Signaling.TrackerSignalingClient"/>;
        /// browser peer speaks the raw WebTorrent tracker wire protocol from JavaScript. Proves the new
        /// signaling client's wire format is byte-compatible with any plain JS WebTorrent peer.
        /// </summary>
        // The tracker hands the offers of whoever announces to those already there: with the desktop first the browser's offer connects the two, else the
        // desktop's does. The desktop keeps one connection per peer (the lower offer id when two cross), so the browser has to take whichever opens.
        private static async Task SignalingCrossPlatformTest(IPage browserPage, TestableBlazorWasm blazorProj, bool browserFirst)
        {
            var trackerUrl = blazorProj.Server!.Url.TrimEnd('/').Replace("https://", "wss://") + "/announce";
            var roomName = "xplat-signaling-" + Guid.NewGuid().ToString("N")[..6];
            var room = SpawnDev.RTC.Signaling.RoomKey.FromString(roomName);
            LogStatus($"[Signaling XPlat] URL: {trackerUrl}, Room: {room.ToHex()[..8]}...");

            var config = new SpawnDev.RTC.RTCPeerConnectionConfig
            {
                IceServers = new[] { new SpawnDev.RTC.RTCIceServerConfig { Urls = new[] { "stun:stun.l.google.com:19302" } } }
            };

            // Desktop peer using the new API.
            var desktopMsg = new TaskCompletionSource<string>();
            var handler = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(config);
            handler.OnDataChannel += (ch, _) =>
            {
                ch.OnStringMessage += m => { LogStatus($"[Signaling XPlat] Desktop got: {m}"); desktopMsg.TrySetResult(m); };
                void SendD() { ch.Send("from desktop"); LogStatus("[Signaling XPlat] Desktop sent"); } // on open (a send on a connecting channel throws)
                ch.OnOpen += SendD;
                if (ch.ReadyState == "open") SendD();
            };
            handler.OnPeerConnection += (_, id) => LogStatus($"[Signaling XPlat] Desktop peer: {id[..8]}");

            var desktopPeerId = NewRandomPeerId();
            await using var desktopClient = new SpawnDev.RTC.Signaling.TrackerSignalingClient(trackerUrl, desktopPeerId, PinTestCert(blazorProj));
            var desktopConnected = new TaskCompletionSource();
            desktopClient.OnConnected += () => { LogStatus("[Signaling XPlat] Desktop connected"); desktopConnected.TrySetResult(); };
            desktopClient.OnWarning += w => LogStatus($"[Signaling XPlat] Desktop warning: {w}");

            // The announce goes out once its offers have their addresses, which takes longer on a busy machine: only the tracker's answer says it is there.
            var desktopInRoom = new TaskCompletionSource();
            desktopClient.OnSwarmStats += (_, _) => desktopInRoom.TrySetResult();
            async Task DesktopJoins()
            {
                desktopClient.Subscribe(room, handler);
                await desktopClient.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 5 });
                if (await Task.WhenAny(desktopConnected.Task, Task.Delay(10_000)) != desktopConnected.Task)
                    throw new Exception("Desktop client did not report OnConnected within 10s");
                if (await Task.WhenAny(desktopInRoom.Task, Task.Delay(30_000)) != desktopInRoom.Task)
                    throw new Exception("The tracker did not answer the desktop's announce within 30s");
            }
            if (!browserFirst) await DesktopJoins();

            // Browser peer via raw JS - same wire format as plain WebTorrent tracker clients.
            // The room hash must match how RoomKey.FromString does it: SHA-1 of UTF-8 bytes of the
            // room name with NO normalization (no .trim(), no .toLowerCase()).
            var wsUrl = trackerUrl;
            var browserTask = browserPage.EvaluateAsync<string>($@"
                async () => {{
                    try {{
                        const ws = new WebSocket('{wsUrl}');
                        await new Promise((resolve, reject) => {{
                            ws.onopen = resolve;
                            ws.onerror = () => reject('ws failed');
                            setTimeout(() => reject('ws timeout'), 5000);
                        }});

                        const peerId = '-BR0100-' + Math.random().toString(36).substr(2, 12);
                        const infoHashBytes = new Uint8Array(await crypto.subtle.digest('SHA-1',
                            new TextEncoder().encode('{roomName}')));
                        const infoHash = String.fromCharCode(...infoHashBytes);

                        const pc = new RTCPeerConnection({{ iceServers: [{{ urls: 'stun:stun.l.google.com:19302' }}] }});
                        const dc = pc.createDataChannel('data');

                        let opened, got;
                        const dcOpen = new Promise(r => opened = r);
                        const msgReceived = new Promise(r => got = r);
                        const use = (channel, name) => {{
                            channel.onmessage = e => got(e.data + ' (' + name + ')');
                            const start = () => {{ channel.send('from browser'); opened(); }};
                            if (channel.readyState === 'open') start(); else channel.onopen = start;
                        }};
                        use(dc, 'browser offer');

                        pc.onicecandidate = () => {{}};

                        const offer = await pc.createOffer();
                        await pc.setLocalDescription(offer);

                        const offerId = String.fromCharCode(...crypto.getRandomValues(new Uint8Array(20)));

                        ws.send(JSON.stringify({{
                            action: 'announce',
                            info_hash: infoHash,
                            peer_id: peerId,
                            uploaded: 0, downloaded: 0, left: 1,
                            event: 'started',
                            numwant: 5,
                            offers: [{{ offer: {{ type: 'offer', sdp: offer.sdp }}, offer_id: offerId }}]
                        }}));

                        // Persistent handler loop: the WebTorrent tracker relays MANY messages per
                        // announce (desktop's NumWant=5 pushes up to 5 offers to us, plus the 1 answer
                        // to our own offer). Single-shot ws.onmessage drops everything after the first
                        // message. We loop until our DC opens or a timeout fires.
                        // Incoming offers are answered on fresh RTCPeerConnections (one per offer_id)
                        // so our original pc's state isn't disturbed. Incoming answers matching our
                        // offerId complete the handshake on pc.
                        const peerPCs = new Map();
                        ws.onmessage = async (e) => {{
                            try {{
                                const m = JSON.parse(e.data);
                                if (m.answer && m.offer_id === offerId) {{
                                    await pc.setRemoteDescription({{ type: 'answer', sdp: m.answer.sdp }});
                                }} else if (m.offer && !peerPCs.has(m.offer_id)) {{
                                    const pc2 = new RTCPeerConnection({{ iceServers: [{{ urls: 'stun:stun.l.google.com:19302' }}] }});
                                    pc2.onicecandidate = () => {{}};
                                    pc2.ondatachannel = e2 => use(e2.channel, 'desktop offer');
                                    peerPCs.set(m.offer_id, pc2);
                                    await pc2.setRemoteDescription({{ type: 'offer', sdp: m.offer.sdp }});
                                    const ans = await pc2.createAnswer();
                                    await pc2.setLocalDescription(ans);
                                    ws.send(JSON.stringify({{
                                        action: 'announce',
                                        info_hash: infoHash,
                                        peer_id: peerId,
                                        to_peer_id: m.peer_id,
                                        answer: {{ type: 'answer', sdp: ans.sdp }},
                                        offer_id: m.offer_id
                                    }}));
                                }}
                            }} catch (err) {{ console.error('ws msg loop:', err); }}
                        }};

                        await Promise.race([dcOpen, new Promise((_, r) => setTimeout(() => r('dc timeout'), 15000))]);
                        const received = await Promise.race([msgReceived, new Promise((_, r) => setTimeout(() => r('msg timeout'), 10000))]);
                        ws.close();
                        pc.close();
                        peerPCs.forEach(p => p.close());
                        return 'OK:' + received;
                    }} catch (err) {{
                        return 'ERROR:' + (err.message || err);
                    }}
                }}
            ");
            if (browserFirst)
            {
                await Task.Delay(1500); // the page announces as soon as its socket is open
                await DesktopJoins();
            }
            var browserResult = await browserTask;

            LogStatus($"[Signaling XPlat] Browser result: {browserResult}");

            var dr = await Task.WhenAny(desktopMsg.Task, Task.Delay(20000));
            var desktopResult = dr == desktopMsg.Task ? "OK:" + await desktopMsg.Task : "TIMEOUT";
            LogStatus($"[Signaling XPlat] Desktop result: {desktopResult}");

            handler.Dispose();

            if (!browserResult.StartsWith("OK:")) throw new Exception($"Browser: {browserResult}");
            if (!desktopResult.StartsWith("OK:")) throw new Exception($"Desktop: {desktopResult}");

            LogStatus("[Signaling XPlat] SUCCESS - Browser and desktop exchanged messages via new signaling client!");
        }

        private static byte[] NewRandomPeerId()
        {
            var buf = new byte[20];
            System.Security.Cryptography.RandomNumberGenerator.Fill(buf);
            return buf;
        }

        public async Task StartUp()
        {
            Debug.WriteLine("StartUp()");
        }

        /// <summary>
        /// This is called after tests have ran. You can use this to stop any services or infrastructure started in StartUp.
        /// </summary>
        /// <returns></returns>
        public async Task Shutdown()
        {
            Debug.WriteLine("Shutdown()");
            foreach (var testableProject in TestableProjects)
            {
                if (testableProject is TestableBlazorWasm blazorProj)
                {
                    try { if (blazorProj.Page != null) await blazorProj.Page.CloseAsync().ConfigureAwait(false); } catch { }
                    try { if (blazorProj.BrowserContext != null) await blazorProj.BrowserContext.CloseAsync().ConfigureAwait(false); } catch { }
                    try { if (blazorProj.Browser != null) await blazorProj.Browser.CloseAsync().ConfigureAwait(false); } catch { }
                    try { blazorProj.Playwright?.Dispose(); } catch { }
                    try { if (blazorProj.Server != null) await blazorProj.Server.Stop().ConfigureAwait(false); } catch { }
                }
                else if (testableProject is TestableConsole consoleProj)
                {
                    // do any cleanup needed for console projects
                }
            }
        }
    }
}
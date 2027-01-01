using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SIPSorcery.Net;
using SpawnDev.RTC.Server;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.RTC.Signaling;
using SpawnDev.UnitTesting;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SpawnDev.RTC.DemoConsole.UnitTests
{
    /// <summary>
    /// Integration tests for SpawnDev.RTC.Server's STUN/TURN pipeline:
    ///   - <see cref="EphemeralTurnCredentials"/> helper round-trip / expiry / tamper tests.
    ///   - <see cref="StunTurnServerHostedService"/> DI registration + start/stop lifecycle.
    ///   - <c>TurnServerConfig.ResolveHmacKey</c> per-request key resolver (our fork extension)
    ///     end-to-end against a real TurnServer, including classic long-term Allocate
    ///     sign/verify and ephemeral-credential-based Allocate sign/verify.
    ///   - Expired-credential rejection end-to-end.
    ///
    /// Desktop-only (UDP sockets, ASP.NET Core hosted service). Exercises real production
    /// code paths - no mocks. Each test picks a unique high port to avoid collision.
    /// </summary>
    public class DesktopTurnAuthTests
    {
        // --- EphemeralTurnCredentials unit tests -------------------------------

        [TestMethod]
        public Task Ephemeral_Generate_ProducesParseableUsernameAndHmacPassword()
        {
            var (username, password) = EphemeralTurnCredentials.Generate(
                "test-shared-secret-that-is-at-least-32-bytes-long", "alice", TimeSpan.FromMinutes(5));

            var colonIdx = username.IndexOf(':');
            if (colonIdx <= 0) throw new Exception($"Username missing expiry prefix: {username}");
            var expiryStr = username.Substring(0, colonIdx);
            if (!long.TryParse(expiryStr, out var expiry)) throw new Exception($"Expiry not parseable: {expiryStr}");
            var expiryDt = DateTimeOffset.FromUnixTimeSeconds(expiry);
            if (expiryDt < DateTimeOffset.UtcNow) throw new Exception("Expiry should be in the future");
            if (expiryDt > DateTimeOffset.UtcNow.AddMinutes(6)) throw new Exception("Expiry should be within the lifetime we requested");
            if (username.Substring(colonIdx + 1) != "alice") throw new Exception("userId segment not preserved");

            // Password should be Base64-SHA1 = exactly 28 chars (20 bytes -> 28 Base64).
            if (password.Length != 28) throw new Exception($"Password length {password.Length}, expected 28");
            if (!password.EndsWith("=")) throw new Exception("Base64 SHA1 should end with '='");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task Ephemeral_Validate_AcceptsFreshCredentials()
        {
            const string secret = "validate-test-shared-secret-32-bytes-ok";
            var (user, pass) = EphemeralTurnCredentials.Generate(secret, "alice", TimeSpan.FromMinutes(5));

            if (!EphemeralTurnCredentials.Validate(secret, user, pass))
                throw new Exception("Fresh credentials should validate against their issuing secret");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task Ephemeral_Validate_RejectsTamperedPassword()
        {
            const string secret = "tamper-test-shared-secret-32-bytes-ok-ok";
            var (user, pass) = EphemeralTurnCredentials.Generate(secret, "alice", TimeSpan.FromMinutes(5));

            // Flip one character of the base64 password.
            var tamperedPass = pass[0] == 'A'
                ? "B" + pass.Substring(1)
                : "A" + pass.Substring(1);

            if (EphemeralTurnCredentials.Validate(secret, user, tamperedPass))
                throw new Exception("Tampered password should not validate");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task Ephemeral_Validate_RejectsWrongSecret()
        {
            const string issuingSecret = "issuing-secret-is-32-bytes-long-here-ok";
            const string attackerSecret = "attacker-has-different-secret-also-32bt";
            var (user, pass) = EphemeralTurnCredentials.Generate(issuingSecret, "alice", TimeSpan.FromMinutes(5));

            if (EphemeralTurnCredentials.Validate(attackerSecret, user, pass))
                throw new Exception("Credential issued with one secret must not validate with another");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task Ephemeral_Validate_RejectsExpiredCredential()
        {
            const string secret = "expired-test-shared-secret-32-bytes-ok-";

            // Hand-build an already-expired credential (expiry = 1 second ago).
            var pastExpiry = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds();
            var username = $"{pastExpiry}:alice";
            // Password valid for this username/secret (would validate if not expired).
            using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(secret));
            var pass = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(username)));

            if (EphemeralTurnCredentials.Validate(secret, username, pass))
                throw new Exception("Expired credential must be rejected regardless of HMAC correctness");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task Ephemeral_ResolveLongTermKey_ReturnsSameKeyAsClientComputes()
        {
            // The server's resolver and the client's ToByteBuffer both compute
            // `MD5(username:realm:password)` - proves they compute byte-identical keys.
            const string secret = "resolve-test-shared-secret-32-bytes-ok-";
            const string realm = "spawndev-rtc-test";
            var (username, password) = EphemeralTurnCredentials.Generate(secret, "alice", TimeSpan.FromMinutes(5));

            var serverKey = EphemeralTurnCredentials.ResolveLongTermKey(secret, realm, username);
            if (serverKey == null) throw new Exception("Server resolver returned null for a fresh credential");

            var clientKey = MD5.HashData(Encoding.UTF8.GetBytes($"{username}:{realm}:{password}"));

            if (!serverKey.SequenceEqual(clientKey))
                throw new Exception($"Server-derived key {Convert.ToHexString(serverKey)} != client-derived key {Convert.ToHexString(clientKey)}");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task Ephemeral_ResolveLongTermKey_RejectsExpired()
        {
            const string secret = "resolve-expired-secret-32-bytes-padding";
            const string realm = "spawndev-rtc-test";

            var pastExpiry = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds();
            var username = $"{pastExpiry}:alice";

            var key = EphemeralTurnCredentials.ResolveLongTermKey(secret, realm, username);
            if (key != null) throw new Exception("Resolver should return null for expired username");

            return Task.CompletedTask;
        }

        // --- Period-rotating secret resolver -----------------------------------

        [TestMethod]
        public Task PeriodRotating_GenerateAndResolve_RoundTrip()
        {
            const string master = "master-secret-for-period-rotation-padding";
            const string realm = "spawndev-rtc-test";
            const int periodSeconds = 3600;

            var (user, pass) = EphemeralTurnCredentials.GeneratePeriodic(
                master, "alice", TimeSpan.FromMinutes(5), periodSeconds);

            var resolver = EphemeralTurnCredentials.PeriodRotatingResolver(master, realm, periodSeconds);
            var serverKey = resolver(user);
            if (serverKey == null) throw new Exception("Period-rotating resolver returned null for fresh credential");

            // Client computes the same key from username+realm+password.
            var clientKey = MD5.HashData(Encoding.UTF8.GetBytes($"{user}:{realm}:{pass}"));
            if (!serverKey.SequenceEqual(clientKey))
                throw new Exception($"server={Convert.ToHexString(serverKey)} != client={Convert.ToHexString(clientKey)} (period-rotating keys diverged)");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task PeriodRotating_RejectsExpired()
        {
            const string master = "master-secret-for-expired-period-pad-pad";
            const string realm = "spawndev-rtc-test";
            const int periodSeconds = 3600;

            // Hand-craft a credential with past expiry, using the correct sub-secret it would have had.
            var pastExpiry = DateTimeOffset.UtcNow.AddSeconds(-30).ToUnixTimeSeconds();
            var username = $"{pastExpiry}:alice";

            var resolver = EphemeralTurnCredentials.PeriodRotatingResolver(master, realm, periodSeconds);
            var key = resolver(username);
            if (key != null) throw new Exception("Period-rotating resolver must reject expired credentials");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task PeriodRotating_RejectsWrongMasterSecret()
        {
            const string issuingMaster = "issuing-master-secret-for-period-pad-ok";
            const string attackerMaster = "attacker-master-secret-different-pad-ok";
            const string realm = "spawndev-rtc-test";
            const int periodSeconds = 3600;

            var (user, pass) = EphemeralTurnCredentials.GeneratePeriodic(
                issuingMaster, "alice", TimeSpan.FromMinutes(5), periodSeconds);

            var resolver = EphemeralTurnCredentials.PeriodRotatingResolver(attackerMaster, realm, periodSeconds);
            var serverKey = resolver(user);
            if (serverKey == null)
            {
                // Good path: server derived a different sub-secret and reported null... but
                // actually the resolver returns null only on malformed/expired. For wrong
                // master it returns a key that just doesn't match MESSAGE-INTEGRITY. So
                // the proof is: client-computed key differs from server-computed key.
                return Task.CompletedTask;
            }

            var clientKey = MD5.HashData(Encoding.UTF8.GetBytes($"{user}:{realm}:{pass}"));
            if (serverKey.SequenceEqual(clientKey))
                throw new Exception("Credential issued with one master secret must not produce a matching key under another master secret");

            return Task.CompletedTask;
        }

        // --- Tracker-gated resolver --------------------------------------------

        [TestMethod]
        public Task TrackerGated_Resolver_RejectsWhenPeerNotConnected()
        {
            const string secret = "tracker-gated-secret-32-bytes-padding-ok";
            const string realm = "spawndev-rtc-test";
            var tracker = new TrackerSignalingServer();
            var resolver = EphemeralTurnCredentials.TrackerGatedResolver(secret, realm, tracker);

            // Generate a fresh ephemeral credential for "alice". The tracker has no peers,
            // so the resolver should return null even though the HMAC itself is valid.
            var (user, _) = EphemeralTurnCredentials.Generate(secret, "alice", TimeSpan.FromMinutes(5));
            var key = resolver(user);
            if (key != null) throw new Exception("Tracker-gated resolver must reject when userId is not announced to the tracker");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task TrackerGated_Resolver_RejectsMalformedUsername()
        {
            const string secret = "tracker-gated-malformed-test-padding-byt";
            const string realm = "spawndev-rtc-test";
            var tracker = new TrackerSignalingServer();
            var resolver = EphemeralTurnCredentials.TrackerGatedResolver(secret, realm, tracker);

            foreach (var bad in new[] { "", "no-colon", ":no-userid-before-colon", "no-expiry-after-colon:", ":" })
            {
                if (resolver(bad) != null)
                    throw new Exception($"Tracker-gated resolver must reject malformed username: '{bad}'");
            }
            return Task.CompletedTask;
        }

        [TestMethod]
        public Task TrackerGated_IsPeerConnected_EmptyTracker_ReturnsFalse()
        {
            var tracker = new TrackerSignalingServer();
            if (tracker.IsPeerConnected("any-peer-id"))
                throw new Exception("Empty tracker should report no peers connected");
            if (tracker.ConnectedPeerIds.Count != 0)
                throw new Exception("Empty tracker should have empty ConnectedPeerIds");
            return Task.CompletedTask;
        }

        // --- Origin allowlist (unit) -------------------------------------------

        [TestMethod]
        public Task OriginAllowlist_ExactMatch_AcceptsAndRejects()
        {
            var list = new[] { "https://app.example.com", "https://hub.spawndev.com" };

            // Accepted.
            if (!TrackerSignalingServer.IsOriginAllowed("https://app.example.com", list))
                throw new Exception("Exact match should be accepted");
            if (!TrackerSignalingServer.IsOriginAllowed("HTTPS://APP.EXAMPLE.COM", list))
                throw new Exception("Exact match should be case-insensitive");

            // Rejected.
            if (TrackerSignalingServer.IsOriginAllowed("https://evil.com", list))
                throw new Exception("Non-matching origin should be rejected");
            if (TrackerSignalingServer.IsOriginAllowed("http://app.example.com", list))
                throw new Exception("Different scheme should be rejected");
            if (TrackerSignalingServer.IsOriginAllowed("", list))
                throw new Exception("Empty origin should be rejected");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task OriginAllowlist_WildcardSubdomain_MatchesAllSubdomainsButNotBare()
        {
            var list = new[] { "https://*.spawndev.com" };

            if (!TrackerSignalingServer.IsOriginAllowed("https://hub.spawndev.com", list))
                throw new Exception("Subdomain should match wildcard");
            if (!TrackerSignalingServer.IsOriginAllowed("https://deep.sub.spawndev.com", list))
                throw new Exception("Deep subdomain should match wildcard");

            if (TrackerSignalingServer.IsOriginAllowed("https://spawndev.com", list))
                throw new Exception("Wildcard should NOT match bare domain");
            if (TrackerSignalingServer.IsOriginAllowed("https://spawndevzcom.com", list))
                throw new Exception("Wildcard must not false-match on coincidental suffix");

            return Task.CompletedTask;
        }

        [TestMethod]
        public Task OriginAllowlist_EmptyList_IsPurelyAllowlistSemantic()
        {
            // Empty list means "nothing allowed" - it does NOT mean "anything allowed".
            // The "anything allowed" behavior is keyed on AllowedOrigins==null/empty at
            // the call site, which skips the check entirely. Once the list is populated,
            // every origin must match something.
            if (TrackerSignalingServer.IsOriginAllowed("https://anything.example.com", Array.Empty<string>()))
                throw new Exception("IsOriginAllowed must reject with an empty allowlist");
            return Task.CompletedTask;
        }

        // --- StunTurnServerHostedService DI lifecycle --------------------------

        [TestMethod]
        public async Task HostedService_DisabledByDefault_DoesNotOpenListener()
        {
            var port = GetFreeUdpPort();
            using var host = BuildHost(opts =>
            {
                // Don't set Enabled => default false. Port is irrelevant, but set
                // it anyway so if the listener accidentally binds we'd see it
                // bound to our sentinel port.
                opts.Port = port;
                opts.ListenAddress = IPAddress.Loopback;
            });

            await host.StartAsync();
            try
            {
                // Port should be free even though the hosted service is running.
                using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
                probe.Close();
            }
            finally
            {
                await host.StopAsync();
            }
        }

        [TestMethod]
        public async Task HostedService_Enabled_BindingRequest_GetsSuccessResponse()
        {
            var port = GetFreeUdpPort();
            using var host = BuildHost(opts =>
            {
                opts.Enabled = true;
                opts.Port = port;
                opts.ListenAddress = IPAddress.Loopback;
                opts.EnableUdp = true;
                opts.EnableTcp = false;
                opts.RelayAddress = IPAddress.Loopback;
                opts.Username = "test-user";
                opts.Password = "test-pass";
                opts.Realm = "spawndev-rtc-test";
            });

            await host.StartAsync();
            try
            {
                await Task.Delay(150); // listener bind settle

                var mapped = await SendBindingRequestAsync(IPAddress.Loopback, port, TimeSpan.FromSeconds(3));
                if (mapped == null)
                    throw new Exception("No STUN binding response from hosted service within 3s");
                if (!mapped.Address.Equals(IPAddress.Loopback))
                    throw new Exception($"Expected mapped address to be loopback, got {mapped.Address}");
            }
            finally
            {
                await host.StopAsync();
            }
        }

        // --- TURN Allocate round-trip: classic long-term credentials -----------

        [TestMethod]
        public async Task HostedService_LongTermAuth_AllocateReturnsRelayAddress()
        {
            var port = GetFreeUdpPort();
            const string username = "alice";
            const string password = "s3cret";
            const string realm = "spawndev-rtc-test";

            using var host = BuildHost(opts =>
            {
                opts.Enabled = true;
                opts.Port = port;
                opts.ListenAddress = IPAddress.Loopback;
                opts.EnableUdp = true;
                opts.EnableTcp = false;
                opts.RelayAddress = IPAddress.Loopback;
                opts.Username = username;
                opts.Password = password;
                opts.Realm = realm;
            });

            await host.StartAsync();
            try
            {
                await Task.Delay(150);
                var relay = await DoTurnAllocateAsync(IPAddress.Loopback, port, username, realm, password);
                if (relay == null) throw new Exception("TURN Allocate did not complete with long-term credentials");
                if (relay.Port <= 0) throw new Exception($"Relay port {relay.Port} invalid");
            }
            finally
            {
                await host.StopAsync();
            }
        }

        // --- TURN Allocate round-trip: ephemeral credentials via ResolveHmacKey -

        [TestMethod]
        public async Task HostedService_EphemeralAuth_AllocateSucceedsWithGeneratedCreds()
        {
            var port = GetFreeUdpPort();
            const string sharedSecret = "ephemeral-e2e-secret-32-bytes-padding-ok";
            const string realm = "spawndev-rtc-test";

            using var host = BuildHost(opts =>
            {
                opts.Enabled = true;
                opts.Port = port;
                opts.ListenAddress = IPAddress.Loopback;
                opts.EnableUdp = true;
                opts.EnableTcp = false;
                opts.RelayAddress = IPAddress.Loopback;
                opts.Realm = realm;
                opts.EphemeralCredentialSharedSecret = sharedSecret;
            });

            await host.StartAsync();
            try
            {
                await Task.Delay(150);

                var (ephemeralUser, ephemeralPass) = EphemeralTurnCredentials.Generate(
                    sharedSecret, "alice", TimeSpan.FromMinutes(5));
                var relay = await DoTurnAllocateAsync(IPAddress.Loopback, port, ephemeralUser, realm, ephemeralPass);
                if (relay == null) throw new Exception("TURN Allocate did not complete with ephemeral credentials");
                if (relay.Port <= 0) throw new Exception($"Relay port {relay.Port} invalid");
            }
            finally
            {
                await host.StopAsync();
            }
        }

        [TestMethod]
        public async Task HostedService_EphemeralAuth_AllocateRejectsExpiredCreds()
        {
            var port = GetFreeUdpPort();
            const string sharedSecret = "ephemeral-expired-secret-32-bytes-paddin";
            const string realm = "spawndev-rtc-test";

            using var host = BuildHost(opts =>
            {
                opts.Enabled = true;
                opts.Port = port;
                opts.ListenAddress = IPAddress.Loopback;
                opts.EnableUdp = true;
                opts.EnableTcp = false;
                opts.RelayAddress = IPAddress.Loopback;
                opts.Realm = realm;
                opts.EphemeralCredentialSharedSecret = sharedSecret;
            });

            await host.StartAsync();
            try
            {
                await Task.Delay(150);

                // Hand-build an expired credential (expiry = 1 second ago) with a valid HMAC,
                // then confirm the server rejects it.
                var pastExpiry = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds();
                var expiredUser = $"{pastExpiry}:alice";
                using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(sharedSecret));
                var expiredPass = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(expiredUser)));

                var relay = await DoTurnAllocateAsync(IPAddress.Loopback, port, expiredUser, realm, expiredPass);
                if (relay != null)
                    throw new Exception("Expired credential should have been rejected, but Allocate returned a relay address");
            }
            finally
            {
                await host.StopAsync();
            }
        }

        // --- Origin allowlist end-to-end via real WebSocket upgrade ------------

        [TestMethod]
        public async Task OriginAllowlist_E2E_AcceptsListedRejectsOthers()
        {
            // Real ASP.NET Core host, real WebSocket client, real Origin header.
            // Proves the allowlist short-circuits upgrade with HTTP 403 before
            // reaching HandleWebSocketAsync.
            var httpPort = GetFreeTcpPort();
            TrackerSignalingServer? tracker = null;
            using var app = BuildSignalingApp(httpPort,
                new[] { "https://app.example.com", "https://*.spawndev.com" },
                t => tracker = t);
            await app.StartAsync();
            try
            {
                // Allowed exact origin.
                using (var ws = new System.Net.WebSockets.ClientWebSocket())
                {
                    ws.Options.SetRequestHeader("Origin", "https://app.example.com");
                    await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/announce"), default);
                    if (ws.State != System.Net.WebSockets.WebSocketState.Open)
                        throw new Exception($"Expected Open for allowed Origin, got {ws.State}");
                    await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", default);
                }

                // Allowed wildcard subdomain.
                using (var ws = new System.Net.WebSockets.ClientWebSocket())
                {
                    ws.Options.SetRequestHeader("Origin", "https://hub.spawndev.com");
                    await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/announce"), default);
                    if (ws.State != System.Net.WebSockets.WebSocketState.Open)
                        throw new Exception($"Expected Open for wildcard-matched Origin, got {ws.State}");
                    await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", default);
                }

                // Disallowed origin - expect handshake exception.
                using (var ws = new System.Net.WebSockets.ClientWebSocket())
                {
                    ws.Options.SetRequestHeader("Origin", "https://evil.example.org");
                    var threw = false;
                    try
                    {
                        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/announce"), default);
                    }
                    catch (System.Net.WebSockets.WebSocketException) { threw = true; }
                    if (!threw)
                        throw new Exception("Disallowed Origin should have been rejected by 403 before upgrade");
                }
            }
            finally
            {
                await app.StopAsync();
            }
        }

        [TestMethod]
        public async Task OriginAllowlist_E2E_MissingOriginBypassesList()
        {
            // Non-browser clients (desktop C# ClientWebSocket, Node.js ws without
            // Origin override, curl, etc.) don't send an Origin header - the
            // allowlist is browser-origin abuse protection per its XML doc, so a
            // missing header must NOT be rejected. Regression test for a bug
            // caught via SpawnDev.WebTorrent PlaywrightMultiTest: 5 desktop tests
            // failed with 403 on wss://hub.spawndev.com:44365 after the hub
            // enabled RTC__AllowedOrigins, even though no C# desktop client
            // sends an Origin header.
            var httpPort = GetFreeTcpPort();
            using var app = BuildSignalingApp(httpPort,
                new[] { "https://app.example.com", "https://*.spawndev.com" },
                _ => { });
            await app.StartAsync();
            try
            {
                using var ws = new System.Net.WebSockets.ClientWebSocket();
                // Deliberately do NOT SetRequestHeader("Origin", ...) - matches
                // what ClientWebSocket ships by default from a .NET desktop app.
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/announce"), default);
                if (ws.State != System.Net.WebSockets.WebSocketState.Open)
                    throw new Exception($"Expected Open for missing-Origin (non-browser) client, got {ws.State}");
                await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", default);
            }
            finally
            {
                await app.StopAsync();
            }
        }

        // --- Tracker-gated TURN Allocate end-to-end ----------------------------

        [TestMethod]
        public async Task TrackerGated_E2E_AllocateRequiresActiveTrackerSession()
        {
            // Real tracker + real TURN server on the same host. A peer must
            // announce via WebSocket before its ephemeral TURN credential is
            // accepted. Disconnecting the WebSocket flips the gate shut.
            var httpPort = GetFreeTcpPort();
            var turnPort = GetFreeUdpPort();
            const string sharedSecret = "tracker-gated-e2e-secret-32-bytes-ok-oko";
            const string realm = "spawndev-rtc-test";
            const string peerId = "alice-peer-id-32-bytes-wirehex-padded!";

            TrackerSignalingServer tracker = null!;
            using var app = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker = t);
            await app.StartAsync();

            // Start the TURN server with a tracker-gated resolver.
            var turnCfg = new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback,
                Port = turnPort,
                EnableUdp = true,
                EnableTcp = false,
                RelayAddress = IPAddress.Loopback,
                Realm = realm,
                ResolveHmacKey = EphemeralTurnCredentials.TrackerGatedResolver(sharedSecret, realm, tracker),
            };
            using var turn = new TurnServer(turnCfg);
            turn.Start();

            try
            {
                await Task.Delay(150);

                // Step 1: Allocate BEFORE announcing - tracker gate is closed, resolver
                // returns null, server responds 401 to the authed message. Our helper
                // returns null on rejected Allocate.
                var (user1, pass1) = EphemeralTurnCredentials.Generate(sharedSecret, peerId, TimeSpan.FromMinutes(5));
                var relayBefore = await DoTurnAllocateAsync(IPAddress.Loopback, turnPort, user1, realm, pass1);
                if (relayBefore != null)
                    throw new Exception("TURN Allocate must be rejected when peer has not announced to the tracker");

                // Step 2: Connect WebSocket + announce.
                using var ws = new System.Net.WebSockets.ClientWebSocket();
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/announce"), default);
                // Announce message - room/info_hash can be anything; the tracker learns the peerId on announce.
                var announce = "{\"action\":\"announce\",\"info_hash\":\"xxxxxxxxxxxxxxxxxxxx\",\"peer_id\":\"" + peerId + "\",\"numwant\":0}";
                var buf = Encoding.UTF8.GetBytes(announce);
                await ws.SendAsync(buf, System.Net.WebSockets.WebSocketMessageType.Text, true, default);

                // Wait for the tracker to process + register the peer.
                for (int i = 0; i < 50; i++)
                {
                    if (tracker.IsPeerConnected(peerId)) break;
                    await Task.Delay(20);
                }
                if (!tracker.IsPeerConnected(peerId))
                    throw new Exception("Tracker never registered the announced peer");

                // Step 3: Allocate WHILE announced - should succeed.
                var (user2, pass2) = EphemeralTurnCredentials.Generate(sharedSecret, peerId, TimeSpan.FromMinutes(5));
                var relayWhile = await DoTurnAllocateAsync(IPAddress.Loopback, turnPort, user2, realm, pass2);
                if (relayWhile == null)
                    throw new Exception("TURN Allocate must succeed while peer is announced to the tracker");

                // Step 4: Disconnect the WebSocket; tracker cleans up; gate re-closes.
                await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", default);
                ws.Dispose();
                for (int i = 0; i < 50; i++)
                {
                    if (!tracker.IsPeerConnected(peerId)) break;
                    await Task.Delay(20);
                }
                if (tracker.IsPeerConnected(peerId))
                    throw new Exception("Tracker should have dropped the peer after WebSocket close");

                // Step 5: Allocate AFTER disconnect - should be rejected again.
                var (user3, pass3) = EphemeralTurnCredentials.Generate(sharedSecret, peerId, TimeSpan.FromMinutes(5));
                var relayAfter = await DoTurnAllocateAsync(IPAddress.Loopback, turnPort, user3, realm, pass3);
                if (relayAfter != null)
                    throw new Exception("TURN Allocate must be rejected after peer disconnects from the tracker");
            }
            finally
            {
                turn.Stop();
                await app.StopAsync();
            }
        }

        // --- TURN credentials issued by the tracker (hub: Geordi / Lore / Tuvok, 2026-12-01) ---------------

        [TestMethod(Timeout = 60000)]
        public async Task TrackerIssuedTurnCredentials_E2E_RequestAllocateRefreshAndGate()
        {
            // The tracker mints TURN credentials for the asking socket's own peer id; a TURN server gated on the same tracker
            // accepts them while that peer is announced. The client (TrackerSignalingClient) asks over its announce socket and,
            // with keepFresh, asks again before they expire.
            var httpPort = GetFreeTcpPort();
            var turnPort = GetFreeUdpPort();
            const string sharedSecret = "tracker-issued-creds-secret-32-bytes-ok!";
            const string realm = "spawndev-rtc-test";
            var turnUrl = $"turn:127.0.0.1:{turnPort}?transport=udp";
            var issuer = EphemeralTurnCredentials.Issuer(sharedSecret, new[] { turnUrl }, TimeSpan.FromSeconds(12));

            TrackerSignalingServer tracker = null!;
            using var app = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker = t, issuer);
            await app.StartAsync();
            var turnCfg = new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false, RelayAddress = IPAddress.Loopback,
                Realm = realm, ResolveHmacKey = EphemeralTurnCredentials.TrackerGatedResolver(sharedSecret, realm, tracker),
            };
            using var turn = new TurnServer(turnCfg);
            turn.Start();

            // A real client peer id with ':' and a non-ASCII byte: a raw id could not be a username's userId.
            var peerId = RandomNumberGenerator.GetBytes(20);
            peerId[0] = (byte)':'; peerId[1] = 0xE9;
            var peerWire = Encoding.Latin1.GetString(peerId);
            var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", peerId);
            var issued = new List<SpawnDev.RTC.Signaling.TrackerTurnCredentials>();
            client.OnTurnCredentials += c => { lock (issued) issued.Add(c); };
            try
            {
                for (int i = 0; i < 100 && !client.IsConnected; i++) await Task.Delay(50);
                if (!client.IsConnected) throw new Exception("the tracker client never connected");

                // 1. Not announced yet: refused.
                Exception? early = null;
                try { await client.RequestTurnCredentialsAsync(); } catch (Exception ex) { early = ex; }
                if (early is not InvalidOperationException) throw new Exception($"credentials before announcing were not refused ({early?.GetType().Name ?? "issued"})");

                // 2. Announce, then ask (keep fresh).
                var room = SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20));
                await client.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 0 });
                for (int i = 0; i < 100 && !tracker.IsPeerConnected(peerWire); i++) await Task.Delay(20);
                if (!tracker.IsPeerConnected(peerWire)) throw new Exception("the tracker never registered the client's announce");
                var creds = await client.RequestTurnCredentialsAsync(keepFresh: true);
                if (creds.Urls.Count != 1 || creds.Urls[0] != turnUrl || creds.TtlSeconds != 12 || !creds.Username.EndsWith(":" + Convert.ToHexString(peerId).ToLowerInvariant()))
                    throw new Exception($"unexpected credentials: urls [{string.Join(",", creds.Urls)}], ttl {creds.TtlSeconds}, username {creds.Username}");

                // 3. They allocate on the gated TURN server.
                var relay = await DoTurnAllocateAsync(IPAddress.Loopback, turnPort, creds.Username, realm, creds.Credential);
                if (relay == null) throw new Exception("the tracker-issued credentials were refused by the tracker-gated TURN server");

                // 4. Refreshed before they expire (3/4 of 12 s = 9 s), with a later expiry, and the new set allocates too.
                SpawnDev.RTC.Signaling.TrackerTurnCredentials? fresh = null;
                for (int i = 0; i < 120 && fresh == null; i++) { lock (issued) fresh = issued.FirstOrDefault(c => c.ExpiresAt > creds.ExpiresAt.AddSeconds(1)); await Task.Delay(100); }
                if (fresh == null) throw new Exception($"no refreshed credentials within 12 s (got {issued.Count})");
                if (await DoTurnAllocateAsync(IPAddress.Loopback, turnPort, fresh.Username, realm, fresh.Credential) == null)
                    throw new Exception("the refreshed credentials were refused");

                // 5. Once the client leaves the tracker, its credentials stop working.
                await client.DisposeAsync();
                for (int i = 0; i < 100 && tracker.IsPeerConnected(peerWire); i++) await Task.Delay(20);
                if (await DoTurnAllocateAsync(IPAddress.Loopback, turnPort, fresh.Username, realm, fresh.Credential) != null)
                    throw new Exception("the credentials still allocated after the client left the tracker");
            }
            finally
            {
                await client.DisposeAsync();
                turn.Stop();
                await app.StopAsync();
            }
        }

        // --- Two allocations on the same server reach each other without hairpinning (Geordi, live hub, 2026-12-01) ---
        // RelayAddress is 203.0.113.1 (TEST-NET-3, never routed): this machine cannot send to it, exactly like a hub behind a NAT
        // without UDP hairpinning sending to its own public IP. Data between two of its allocations must be delivered inside the
        // server. Before SIPSorcery 10.0.17 it was sent to the relay address and lost.

        private static readonly IPAddress UnreachableRelayAddress = IPAddress.Parse("203.0.113.1");

        [TestMethod(Timeout = 30000)]
        public async Task TurnRelay_E2E_TwoAllocationsOnSameServer_ReachEachOther()
        {
            const string realm = "spawndev-rtc-test", user = "hairpin-user", pass = "hairpin-pass";
            var turnPort = GetFreeUdpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false,
                RelayAddress = UnreachableRelayAddress, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();
            var turnEp = new IPEndPoint(IPAddress.Loopback, turnPort);
            try
            {
                using var udpA = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                using var udpB = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var a = await AllocateRelayAsync(udpA, turnEp, user, realm, pass);
                var b = await AllocateRelayAsync(udpB, turnEp, user, realm, pass);
                if (!a.Relay.Address.Equals(UnreachableRelayAddress) || !b.Relay.Address.Equals(UnreachableRelayAddress))
                    throw new Exception($"unexpected relayed addresses {a.Relay} / {b.Relay}");
                var authA = (user, realm, pass, a.Nonce, a.RealmBytes);
                var authB = (user, realm, pass, b.Nonce, b.RealmBytes);
                Expect(await TurnRequestAsync(udpA, turnEp, STUNMessageTypesEnum.CreatePermission, authA, PeerAttr(b.Relay)), STUNMessageTypesEnum.CreatePermissionSuccessResponse, null, "A's CreatePermission");
                Expect(await TurnRequestAsync(udpB, turnEp, STUNMessageTypesEnum.CreatePermission, authB, PeerAttr(a.Relay)), STUNMessageTypesEnum.CreatePermissionSuccessResponse, null, "B's CreatePermission");

                // 1. A Send indication to B's relayed address arrives at B as a Data indication from A's relayed address.
                var p1 = Encoding.UTF8.GetBytes("send-indication-from-A");
                await SendIndicationAsync(udpA, turnEp, b.Relay, p1);
                var got1 = await ReceiveRelayedAsync(udpB);
                if (got1 is not { Channel: null } || !got1.Value.Payload.SequenceEqual(p1) || !a.Relay.Equals(got1.Value.From))
                    throw new Exception($"B did not get A's Send indication as a Data indication from {a.Relay} (got {Describe(got1)})");

                // 2. Once B binds a channel to A's relayed address, the same arrives as ChannelData on that channel.
                Expect(await TurnRequestAsync(udpB, turnEp, STUNMessageTypesEnum.ChannelBind, authB, ChannelAttr(0x4000), PeerAttr(a.Relay)), STUNMessageTypesEnum.ChannelBindSuccessResponse, null, "B's ChannelBind");
                var p2 = Encoding.UTF8.GetBytes("send-indication-after-bind");
                await SendIndicationAsync(udpA, turnEp, b.Relay, p2);
                var got2 = await ReceiveRelayedAsync(udpB);
                if (got2 is not { Channel: 0x4000 } || !got2.Value.Payload.SequenceEqual(p2))
                    throw new Exception($"B did not get A's data on channel 0x4000 (got {Describe(got2)})");

                // 3. A's own ChannelData (A bound 0x4001 to B's relayed address) is delivered too, the other relay path.
                Expect(await TurnRequestAsync(udpA, turnEp, STUNMessageTypesEnum.ChannelBind, authA, ChannelAttr(0x4001), PeerAttr(b.Relay)), STUNMessageTypesEnum.ChannelBindSuccessResponse, null, "A's ChannelBind");
                var p3 = Encoding.UTF8.GetBytes("channel-data-from-A!");
                var frame = new byte[4 + p3.Length];
                frame[0] = 0x40; frame[1] = 0x01; frame[2] = (byte)(p3.Length >> 8); frame[3] = (byte)p3.Length;
                Buffer.BlockCopy(p3, 0, frame, 4, p3.Length);
                await udpA.SendAsync(frame, frame.Length, turnEp);
                var got3 = await ReceiveRelayedAsync(udpB);
                if (got3 is not { Channel: 0x4000 } || !got3.Value.Payload.SequenceEqual(p3))
                    throw new Exception($"B did not get A's ChannelData (got {Describe(got3)})");
            }
            finally { turn.Stop(); }
        }

        [TestMethod(Timeout = 60000)]
        public async Task TurnRelay_E2E_RelayOnlyPeers_SameServer_DataChannelOpens()
        {
            // Geordi's live hub case end to end: two desktop peer connections, iceTransportPolicy "relay", one TURN server whose
            // relayed address this machine cannot reach. ICE, DTLS, SCTP and the data channel all run through internal delivery.
            const string realm = "spawndev-rtc-test", user = "relay-only-user", pass = "relay-only-pass";
            var turnPort = GetFreeUdpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false,
                RelayAddress = UnreachableRelayAddress, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();
            var config = new SpawnDev.RTC.RTCPeerConnectionConfig
            {
                IceServers = new[] { new SpawnDev.RTC.RTCIceServerConfig { Urls = new[] { $"turn:127.0.0.1:{turnPort}?transport=udp" }, Username = user, Credential = pass } },
                IceTransportPolicy = "relay",
            };
            using var pc1 = SpawnDev.RTC.RTCPeerConnectionFactory.Create(config);
            using var pc2 = SpawnDev.RTC.RTCPeerConnectionFactory.Create(config);
            string Diag() => $"pc1 {pc1.ConnectionState}/{pc1.IceConnectionState} [{((SpawnDev.RTC.Desktop.DesktopRTCPeerConnection)pc1).GetIceDiagnostics()}] pc2 {pc2.ConnectionState}/{pc2.IceConnectionState} [{((SpawnDev.RTC.Desktop.DesktopRTCPeerConnection)pc2).GetIceDiagnostics()}]";
            try
            {
                pc1.OnIceCandidate += c => { if (c != null) _ = pc2.AddIceCandidate(c); };
                pc2.OnIceCandidate += c => { if (c != null) _ = pc1.AddIceCandidate(c); };
                var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pc2.OnDataChannel += ch => ch.OnStringMessage += m => received.TrySetResult(m);
                var dc1 = pc1.CreateDataChannel("relay-only");
                var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dc1.OnOpen += () => open.TrySetResult();
                var offer = await pc1.CreateOffer();
                await pc1.SetLocalDescription(offer);
                await pc2.SetRemoteDescription(offer);
                var answer = await pc2.CreateAnswer();
                await pc2.SetLocalDescription(answer);
                await pc1.SetRemoteDescription(answer);
                if (dc1.ReadyState == "open") open.TrySetResult();
                if (await Task.WhenAny(open.Task, Task.Delay(30000)) != open.Task)
                    throw new Exception($"the relay-only data channel did not open within 30 s: {Diag()}");
                dc1.Send("through-the-relay");
                if (await Task.WhenAny(received.Task, Task.Delay(10000)) != received.Task || await received.Task != "through-the-relay")
                    throw new Exception($"the message did not arrive over the relay-only channel: {Diag()}");
                var d = ((SpawnDev.RTC.Desktop.DesktopRTCPeerConnection)pc1).GetIceDiagnostics();
                if (!d.Contains("203.0.113.1")) throw new Exception($"the connection did not use the relay candidates: {d}");
            }
            finally { pc1.Close(); pc2.Close(); turn.Stop(); }
        }

        /// <summary>
        /// A TURN server over TCP that ends its connections while clients use them, as at a restart: the clients live on, and one that is
        /// connected directly keeps its connection. Before SpawnDev.SIPSorcery 10.0.25 this ended the whole process with a stack overflow.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task TurnOverTcp_ServerEndsTheConnection_TheConnectionLivesOn()
        {
            const string realm = "spawndev-rtc-test", user = "tcp-user", pass = "tcp-pass";
            var turnPort = GetFreeTcpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = false, EnableTcp = true,
                RelayAddress = IPAddress.Loopback, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();

            // The way to the server, so that the test ends the connections as a server that closes does: with an end, not with an error.
            using var way = new TcpListener(IPAddress.Loopback, 0);
            way.Start();
            var ends = new System.Collections.Concurrent.ConcurrentBag<(TcpClient Near, TcpClient Far)>();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var near = await way.AcceptTcpClientAsync();
                        var far = new TcpClient();
                        await far.ConnectAsync(IPAddress.Loopback, turnPort);
                        ends.Add((near, far));
                        _ = PumpAsync(near, far); _ = PumpAsync(far, near);
                    }
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            });
            static async Task PumpAsync(TcpClient from, TcpClient to)
            {
                try { await from.GetStream().CopyToAsync(to.GetStream()); } catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            }

            var config = new SpawnDev.RTC.RTCPeerConnectionConfig
            {
                IceServers = new[] { new SpawnDev.RTC.RTCIceServerConfig { Urls = new[] { $"turn:127.0.0.1:{((IPEndPoint)way.LocalEndpoint).Port}?transport=tcp" }, Username = user, Credential = pass } },
            };
            using var pc1 = SpawnDev.RTC.RTCPeerConnectionFactory.Create(config);
            using var pc2 = SpawnDev.RTC.RTCPeerConnectionFactory.Create(config);
            try
            {
                pc1.OnIceCandidate += c => { if (c != null) _ = pc2.AddIceCandidate(c); };
                pc2.OnIceCandidate += c => { if (c != null) _ = pc1.AddIceCandidate(c); };
                var received = System.Threading.Channels.Channel.CreateUnbounded<string>();
                pc2.OnDataChannel += ch => ch.OnStringMessage += m => received.Writer.TryWrite(m);
                var dc1 = pc1.CreateDataChannel("beside-the-relay");
                var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dc1.OnOpen += () => open.TrySetResult();
                var offer = await pc1.CreateOffer();
                await pc1.SetLocalDescription(offer);
                await pc2.SetRemoteDescription(offer);
                var answer = await pc2.CreateAnswer();
                await pc2.SetLocalDescription(answer);
                await pc1.SetRemoteDescription(answer);
                if (dc1.ReadyState == "open") open.TrySetResult();
                await open.Task.WaitAsync(TimeSpan.FromSeconds(20));
                for (var i = 0; i < 100 && turn.Allocations.Count == 0; i++) await Task.Delay(50);
                if (turn.Allocations.Count == 0) throw new Exception("no connection has a place on the server, so the test would show nothing");

                foreach (var (near, _) in ends) near.Client.Shutdown(SocketShutdown.Both);
                await Task.Delay(1500);

                dc1.Send("still here");
                var got = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                if (got != "still here") throw new Exception("got: " + got);
            }
            finally
            {
                pc1.Close(); pc2.Close(); way.Stop(); turn.Stop();
                foreach (var (near, far) in ends) { near.Dispose(); far.Dispose(); }
            }
        }

        /// <summary>
        /// RtcPeerConnectionRoomHandler.ConfigProvider supplies each new connection's config (Swarm's tracker TURN credentials,
        /// which refresh): an offer made through a handler whose fixed config is null, with a provider returning a relay-only
        /// config with a TURN server, carries that server's relay candidate; the provider is asked once per connection.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_ConfigProvider_UsedForEachNewConnection()
        {
            const string realm = "spawndev-rtc-test", user = "provider-user", pass = "provider-pass";
            var turnPort = GetFreeUdpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false,
                RelayAddress = UnreachableRelayAddress, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();
            var asked = 0;
            using var handler = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(null)
            {
                ConfigProvider = () =>
                {
                    Interlocked.Increment(ref asked);
                    return new SpawnDev.RTC.RTCPeerConnectionConfig
                    {
                        IceServers = new[] { new SpawnDev.RTC.RTCIceServerConfig { Urls = new[] { $"turn:127.0.0.1:{turnPort}?transport=udp" }, Username = user, Credential = pass } },
                        IceTransportPolicy = "relay",
                    };
                },
            };
            try
            {
                var offers = await handler.CreateOffersAsync(2, CancellationToken.None);
                Expect(offers.Count == 2, $"expected 2 offers, got {offers.Count}");
                Expect(asked == 2, $"the provider was asked {asked} times for 2 connections");
                foreach (var o in offers)
                    Expect(o.OfferSdp.Contains("typ relay") && o.OfferSdp.Contains(UnreachableRelayAddress.ToString()), $"an offer has no relay candidate from the provider's TURN server: {o.OfferSdp.Replace("\r\n", " | ")}");
            }
            finally { turn.Stop(); }
        }

        /// <summary>
        /// The desktop LocalDescription includes candidates gathered after CreateOffer, as a browser's does: with a TURN server
        /// configured, the SDP read once gathering completes carries the relay candidate as well as the host ones, each once.
        /// (Tracker signaling sends one full SDP and cannot trickle; before this a desktop peer never advertised its relay.)
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task Desktop_LocalDescription_IncludesGatheredRelayCandidates()
        {
            const string realm = "spawndev-rtc-test", user = "sdp-user", pass = "sdp-pass";
            var turnPort = GetFreeUdpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false,
                RelayAddress = UnreachableRelayAddress, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();
            using var pc = SpawnDev.RTC.RTCPeerConnectionFactory.Create(new SpawnDev.RTC.RTCPeerConnectionConfig
            {
                IceServers = new[] { new SpawnDev.RTC.RTCIceServerConfig { Urls = new[] { $"turn:127.0.0.1:{turnPort}?transport=udp" }, Username = user, Credential = pass } },
            });
            try
            {
                pc.CreateDataChannel("sdp");
                var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                pc.OnIceGatheringStateChange += s => { if (s == "complete") complete.TrySetResult(); };
                var offer = await pc.CreateOffer();
                await pc.SetLocalDescription(offer);
                if (pc.IceGatheringState == "complete") complete.TrySetResult();
                await Task.WhenAny(complete.Task, Task.Delay(10000));
                var lines = (pc.LocalDescription?.Sdp ?? "").Split("\r\n").Where(l => l.StartsWith("a=candidate:")).ToList();
                Expect(lines.Any(l => l.Contains(" typ relay") && l.Contains(UnreachableRelayAddress.ToString())), $"no relay candidate in the local description: {string.Join(" | ", lines)}");
                Expect(lines.Any(l => l.Contains(" typ host")), $"no host candidate in the local description: {string.Join(" | ", lines)}");
                var keys = lines.Select(l => { var t = l.Substring("a=candidate:".Length).Split(' '); return $"{t[2]}|{t[4]}|{t[5]}|{t[7]}".ToLowerInvariant(); }).ToList();
                Expect(keys.Count == keys.Distinct().Count(), $"a candidate appears twice: {string.Join(" | ", lines)}");
            }
            finally { pc.Close(); turn.Stop(); }
        }

        /// <summary>
        /// The TURN server keeps serving after a client goes away. Client A allocates, permits a peer, and closes its socket; the
        /// peer then sends to A's relay, so the server sends a Data indication to A's closed port. On Windows the ICMP "port
        /// unreachable" surfaces as ConnectionReset on the server's next receive, which used to END the UDP receive loop: from then
        /// on nobody could allocate (seen when Chrome closed its connections in Swarm's tracker-TURN tests). Client B must still
        /// allocate afterwards.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task TurnServer_KeepsServing_AfterAClientGoesAway()
        {
            const string realm = "spawndev-rtc-test", user = "gone-user", pass = "gone-pass";
            var turnPort = GetFreeUdpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false,
                RelayAddress = IPAddress.Loopback, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();
            var turnEp = new IPEndPoint(IPAddress.Loopback, turnPort);
            try
            {
                using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var peerEp = (IPEndPoint)peer.Client.LocalEndPoint!;
                var a = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var allocA = await AllocateRelayAsync(a, turnEp, user, realm, pass);
                Expect(await TurnRequestAsync(a, turnEp, STUNMessageTypesEnum.CreatePermission, (user, realm, pass, allocA.Nonce, allocA.RealmBytes), PeerAttr(peerEp))
                    is { } cp && cp.Header.MessageType == STUNMessageTypesEnum.CreatePermissionSuccessResponse, "A's CreatePermission failed");
                a.Dispose(); // A goes away without deallocating
                var relayA = new IPEndPoint(IPAddress.Loopback, allocA.Relay.Port);
                for (int i = 0; i < 5; i++) { await peer.SendAsync(new byte[] { 1, 2, 3 }, 3, relayA); await Task.Delay(100); }
                await Task.Delay(300);

                using var b = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var allocB = await AllocateRelayAsync(b, turnEp, user, realm, pass);
                Expect(allocB.Relay.Port > 0, "B could not allocate after A went away");
            }
            finally { turn.Stop(); }
        }

        /// <summary>
        /// One malformed datagram (an XOR-PEER-ADDRESS claiming IPv6 with no address bytes) must not stop the TURN server:
        /// it used to be processed inside the receive loop's only try, so an exception ended the loop for every client.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task TurnServer_TellsAClientItsOwnAddress()
        {
            // The relay's public address is another one, as behind a router. Until 2.5.27 the clients got that one, with the server's port, for their own:
            // two of them behind different routers could not connect without the relay.
            const string realm = "spawndev-rtc-test", user = "own-user", pass = "own-pass";
            var port = GetFreeUdpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = port, EnableUdp = true, EnableTcp = true,
                RelayAddress = UnreachableRelayAddress, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();
            var server = new IPEndPoint(IPAddress.Loopback, port);
            try
            {
                using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                using var tcp = new TcpClient(AddressFamily.InterNetwork);
                await tcp.ConnectAsync(server);
                async Task<byte[]> Ask(bool overTcp, byte[] request)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    if (!overTcp) { await udp.SendAsync(request, request.Length, server); return (await udp.ReceiveAsync(cts.Token)).Buffer; }
                    await tcp.GetStream().WriteAsync(request, cts.Token);
                    var head = new byte[20]; await tcp.GetStream().ReadExactlyAsync(head, cts.Token);
                    var rest = new byte[(head[2] << 8) | head[3]]; await tcp.GetStream().ReadExactlyAsync(rest, cts.Token);
                    return head.Concat(rest).ToArray();
                }
                foreach (var overTcp in new[] { false, true })
                {
                    var own = (IPEndPoint)(overTcp ? tcp.Client : udp.Client).LocalEndPoint!; var how = overTcp ? "TCP" : "UDP";
                    var binding = new STUNMessage(STUNMessageTypesEnum.BindingRequest);
                    var told = ParseXorMappedAddress(await Ask(overTcp, binding.ToByteBuffer(null, false)));
                    Expect(own.Equals(told), $"binding over {how}: the client at {own} was told {told}");

                    var first = await Ask(overTcp, new STUNMessage(STUNMessageTypesEnum.Allocate).ToByteBuffer(null, false));
                    var challenge = STUNMessage.ParseSTUNMessage(first, first.Length);
                    var allocate = new STUNMessage(STUNMessageTypesEnum.Allocate);
                    allocate.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Username, Encoding.UTF8.GetBytes(user)));
                    foreach (var t in new[] { STUNAttributeTypesEnum.Realm, STUNAttributeTypesEnum.Nonce }) allocate.Attributes.Add(new STUNAttribute(t, challenge.Attributes.First(x => x.AttributeType == t).Value));
                    var second = await Ask(overTcp, allocate.ToByteBuffer(MD5.HashData(Encoding.UTF8.GetBytes($"{user}:{realm}:{pass}")), true));
                    var answer = STUNMessage.ParseSTUNMessage(second, second.Length);
                    Expect(answer.Header.MessageType == STUNMessageTypesEnum.AllocateSuccessResponse, $"allocate over {how}: {answer.Header.MessageType}");
                    IPEndPoint Address(STUNAttributeTypesEnum t) { var x = new STUNXORAddressAttribute(t, answer.Attributes.First(a => a.AttributeType == t).Value, answer.Header.TransactionId); return new IPEndPoint(x.Address, x.Port); }
                    Expect(own.Equals(Address(STUNAttributeTypesEnum.XORMappedAddress)), $"allocate over {how}: the client at {own} was told {Address(STUNAttributeTypesEnum.XORMappedAddress)}");
                    Expect(UnreachableRelayAddress.Equals(Address(STUNAttributeTypesEnum.XORRelayedAddress).Address), $"allocate over {how}: relay at {Address(STUNAttributeTypesEnum.XORRelayedAddress)}");
                }
            }
            finally { turn.Stop(); }
        }

        /// <summary>A client in the server's own network is told the public address they share, every other one the address it came from.</summary>
        [TestMethod]
        public Task TurnServer_ClientInTheServersNetwork_IsToldThePublicAddress()
        {
            foreach (var (client, relay, told) in new[]
            {
                ("198.51.100.7", "203.0.113.1", "198.51.100.7"), ("192.168.1.1", "203.0.113.1", "203.0.113.1"), ("10.2.3.4", "203.0.113.1", "203.0.113.1"),
                ("172.31.0.9", "203.0.113.1", "203.0.113.1"), ("172.32.0.9", "203.0.113.1", "172.32.0.9"), ("::ffff:192.168.1.1", "203.0.113.1", "203.0.113.1"),
                ("192.168.1.20", "192.168.1.5", "192.168.1.20"), ("192.168.1.20", "0.0.0.0", "192.168.1.20"), ("127.0.0.1", "203.0.113.1", "127.0.0.1"),
            })
            {
                var got = TurnServer.ClientAddress(new IPEndPoint(IPAddress.Parse(client), 50123), IPAddress.Parse(relay));
                Expect(got.Equals(new IPEndPoint(IPAddress.Parse(told), 50123)), $"{client} at a relay on {relay} was told {got}, not {told}");
            }
            return Task.CompletedTask;
        }

        /// <summary>A TCP connection without an allocation is closed after a while, one with an allocation is not. Phones that had left kept theirs for hours.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task TurnServer_ClosesIdleTcpConnections()
        {
            const string realm = "spawndev-rtc-test", user = "idle-user", pass = "idle-pass";
            var port = GetFreeUdpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = port, EnableUdp = false, EnableTcp = true, TcpIdleTimeoutSeconds = 2,
                RelayAddress = IPAddress.Loopback, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();
            try
            {
                using var idle = new TcpClient(); await idle.ConnectAsync(IPAddress.Loopback, port);
                using var used = new TcpClient(); await used.ConnectAsync(IPAddress.Loopback, port);
                async Task<STUNMessage> Ask(STUNMessage m, byte[]? key)
                {
                    await used.GetStream().WriteAsync(m.ToByteBuffer(key, key != null));
                    var head = new byte[20]; await used.GetStream().ReadExactlyAsync(head);
                    var all = head.Concat(new byte[(head[2] << 8) | head[3]]).ToArray(); await used.GetStream().ReadExactlyAsync(all.AsMemory(20));
                    return STUNMessage.ParseSTUNMessage(all, all.Length);
                }
                var challenge = await Ask(new STUNMessage(STUNMessageTypesEnum.Allocate), null);
                STUNMessage Signed(STUNMessageTypesEnum type)
                {
                    var m = new STUNMessage(type);
                    m.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Username, Encoding.UTF8.GetBytes(user)));
                    foreach (var t in new[] { STUNAttributeTypesEnum.Realm, STUNAttributeTypesEnum.Nonce }) m.Attributes.Add(new STUNAttribute(t, challenge.Attributes.First(x => x.AttributeType == t).Value));
                    return m;
                }
                var key = MD5.HashData(Encoding.UTF8.GetBytes($"{user}:{realm}:{pass}"));
                var made = await Ask(Signed(STUNMessageTypesEnum.Allocate), key);
                Expect(made.Header.MessageType == STUNMessageTypesEnum.AllocateSuccessResponse, $"fixture: {made.Header.MessageType}");

                var closed = idle.GetStream().ReadAsync(new byte[1]).AsTask();
                Expect(await Task.WhenAny(closed, Task.Delay(15000)) == closed, "a connection without an allocation is still open after 15 s, with a limit of 2 s");
                try { Expect(await closed == 0, "the server sent something"); } catch (IOException) { }
                await Task.Delay(3000); // longer than the limit
                var refreshed = await Ask(Signed(STUNMessageTypesEnum.Refresh), key);
                Expect(refreshed.Header.MessageType == STUNMessageTypesEnum.RefreshSuccessResponse, $"the connection with an allocation: {refreshed.Header.MessageType}");
            }
            finally { turn.Stop(); }
        }

        [TestMethod(Timeout = 60000)]
        public async Task TurnServer_KeepsServing_AfterAMalformedDatagram()
        {
            const string realm = "spawndev-rtc-test", user = "bad-user", pass = "bad-pass";
            var turnPort = GetFreeUdpPort();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false,
                RelayAddress = IPAddress.Loopback, Username = user, Password = pass, Realm = realm,
            });
            turn.Start();
            var turnEp = new IPEndPoint(IPAddress.Loopback, turnPort);
            try
            {
                using var attacker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var bad = new byte[] {
                    0x00, 0x03, 0x00, 0x08,             // Allocate, attributes 8 bytes
                    0x21, 0x12, 0xA4, 0x42,             // magic cookie
                    1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, // transaction id
                    0x00, 0x12, 0x00, 0x04,             // XOR-PEER-ADDRESS, 4 bytes
                    0x00, 0x02, 0x12, 0x34 };           // ...claiming IPv6 (family 2) with no address bytes
                for (int i = 0; i < 3; i++) await attacker.SendAsync(bad, bad.Length, turnEp);
                await Task.Delay(300);
                using var good = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var alloc = await AllocateRelayAsync(good, turnEp, user, realm, pass);
                Expect(alloc.Relay.Port > 0, "a client could not allocate after a malformed datagram");
            }
            finally { turn.Stop(); }
        }

        /// <summary>
        /// After a reconnect, a keepFresh client asks for TURN credentials at once: the tracker came back with a NEW secret (a
        /// rotation usually lands with a restart), so the credentials it held are already refused. Before, it waited for its
        /// scheduled refresh at 3/4 of the lifetime (18 h on the hub).
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task TrackerIssuedTurnCredentials_Reconnect_ReissuedUnderTheNewSecret()
        {
            var httpPort = GetFreeTcpPort();
            var urls = new[] { "turn:127.0.0.1:3478?transport=udp" };
            var lifetime = TimeSpan.FromMinutes(10);   // no scheduled refresh within the test
            var app1 = BuildSignalingApp(httpPort, allowedOrigins: null, _ => { }, EphemeralTurnCredentials.Issuer("old-secret-32-bytes-padding-for-the-test!", urls, lifetime));
            await app1.StartAsync();
            var peerId = RandomNumberGenerator.GetBytes(20);
            var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", peerId) { ReconnectDelayOverride = TimeSpan.FromSeconds(1) };
            Microsoft.AspNetCore.Builder.WebApplication? app2 = null;
            try
            {
                var room = SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20));
                await client.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 0 });
                var first = await client.RequestTurnCredentialsAsync(keepFresh: true);
                using (var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3))) { try { await app1.StopAsync(stopCts.Token); } catch (OperationCanceledException) { } }
                await app1.DisposeAsync();
                for (int i = 0; i < 200 && client.IsConnected; i++) await Task.Delay(25);
                app2 = BuildSignalingApp(httpPort, allowedOrigins: null, _ => { }, EphemeralTurnCredentials.Issuer("new-secret-32-bytes-padding-for-the-test!", urls, lifetime));
                await app2.StartAsync();
                for (int i = 0; i < 200 && client.TurnCredentials!.Credential == first.Credential; i++) await Task.Delay(50);
                Expect(client.TurnCredentials!.Credential != first.Credential, "after the reconnect the client still held the credentials issued under the old secret");
            }
            finally
            {
                await client.DisposeAsync();
                if (app2 != null) { await app2.StopAsync(); await app2.DisposeAsync(); }
            }
        }

        /// <summary>
        /// A dropped tracker socket comes back within seconds, and a tracker that was away for some minutes has its clients back within 20 s. The JS backoff
        /// (up to 5 min of spread) left two of two phones without the hub for minutes after it had been away for 40 s (2026-12-29).
        /// </summary>
        [TestMethod(Timeout = 90000)]
        public async Task TrackerSignalingClient_DroppedSocket_ReconnectsWithinSeconds()
        {
            for (int i = 0; i < 200; i++)
            {
                static int Delay(int attempt, bool known) => SpawnDev.RTC.Signaling.TrackerSignalingClient.ReconnectDelayMs(attempt, known);
                foreach (var known in new[] { true, false })
                {
                    Expect(Delay(1, known) is >= 1_000 and <= 5_000 && Delay(2, known) is >= 5_000 and <= 10_000 && Delay(3, known) is >= 10_000 and <= 20_000, "the first three attempts come within 35 s");
                    for (int n = 4; n <= (known ? 30 : 8); n++)
                    {
                        var (ms, most) = (Delay(n, known), n <= 15 ? 20_000 : 40_000);
                        Expect(ms >= most / 2 && ms <= most, $"attempt {n} (known {known}) comes after {ms} ms");
                    }
                }
                Expect(Delay(1000, true) is >= 300_000 and <= 450_000, "a tracker that worked before is asked every 5 to 7.5 min at least");
                Expect(Delay(9, false) is >= 60_000 and <= 90_000 && Delay(1000, false) is >= 3_600_000 and <= 5_400_000, "one that never worked is left alone more and more");
            }

            var httpPort = GetFreeTcpPort();
            var app1 = BuildSignalingApp(httpPort, allowedOrigins: null, _ => { });
            await app1.StartAsync();
            var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", RandomNumberGenerator.GetBytes(20));
            Microsoft.AspNetCore.Builder.WebApplication? app2 = null;
            try
            {
                await client.AnnounceAsync(SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20)), new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 0 });
                for (int i = 0; i < 200 && !client.IsConnected; i++) await Task.Delay(25);
                Expect(client.IsConnected, "fixture: the client did not connect");
                using (var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200))) { try { await app1.StopAsync(stopCts.Token); } catch (OperationCanceledException) { } }
                await app1.DisposeAsync();
                for (int i = 0; i < 200 && client.IsConnected; i++) await Task.Delay(25);
                Expect(!client.IsConnected, "fixture: the client did not notice the drop");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                app2 = BuildSignalingApp(httpPort, allowedOrigins: null, _ => { });
                await app2.StartAsync();
                while (!client.IsConnected && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(50);
                Expect(client.IsConnected, "not reconnected 30 s after the tracker came back");   // two quick attempts fit: 5 s + 20 s
                Console.WriteLine($"reconnected after {sw.Elapsed.TotalSeconds:0.0} s");
            }
            finally
            {
                await client.DisposeAsync();
                if (app2 != null) { await app2.StopAsync(); await app2.DisposeAsync(); }
            }
        }

        /// <summary>
        /// Two devices that start while the tracker is away find each other when it is there. The announce with their offers used to be dropped, because the
        /// client was reconnecting: it then announced without offers for ever (2026-12-29: a phone that joined while the hub restarted never got into its hive).
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task TrackerSignalingClient_StartedWithoutTheTracker_ConnectsWhenItIsThere()
        {
            var httpPort = GetFreeTcpPort();
            var room = SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20));
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clients = new List<(SpawnDev.RTC.Signaling.TrackerSignalingClient Client, SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler Handler)>();
            Microsoft.AspNetCore.Builder.WebApplication? app = null;
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    var handler = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler();
                    handler.OnDataChannel += (channel, _) => { channel.OnOpen += () => open.TrySetResult(); if (channel.ReadyState == "open") open.TrySetResult(); };
                    var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", RandomNumberGenerator.GetBytes(20)) { ReconnectDelayOverride = TimeSpan.FromMilliseconds(300) };
                    clients.Add((client, handler));
                    client.Subscribe(room, handler);
                }
                // As SwarmConnector starts. The first attempts fail meanwhile.
                Expect((await Task.WhenAll(clients.Select(c => c.Client.PrepareTurnAsync(room, TimeSpan.FromSeconds(4))))).All(c => c == null), "fixture: credentials without a tracker");
                Expect(clients.All(c => c.Client.Reconnecting), "fixture: the clients are not reconnecting");
                await Task.WhenAll(clients.Select(c => c.Client.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { NumWant = 2 })));
                app = BuildSignalingApp(httpPort, allowedOrigins: null, _ => { }, EphemeralTurnCredentials.Issuer("secret-32-bytes-padding-for-the-test!!!!", new[] { "turn:127.0.0.1:9" }, TimeSpan.FromHours(1)));
                await app.StartAsync();
                Expect(await Task.WhenAny(open.Task, Task.Delay(25_000)) == open.Task, "the two never connected after the tracker was there");
                Expect(clients.All(c => c.Client.TurnCredentials != null), "no TURN credentials after the tracker was there");
            }
            finally
            {
                foreach (var (client, handler) in clients) { await client.DisposeAsync(); handler.Dispose(); }
                if (app != null) { await app.StopAsync(); await app.DisposeAsync(); }
            }
        }

        /// <summary>
        /// Windows refuses a socket now and then while many are made (error 10055), and gives one a moment later. The connection that needed it was given up: of
        /// five devices that started at once two never met, once in 60 starts (2026-12-29).
        /// </summary>
        [TestMethod(Timeout = 30000)]
        public async Task PeerConnection_SocketRefusedForAMoment_IsMadeAllTheSame()
        {
            var hook = typeof(SIPSorcery.Sys.NetServices).GetField("BeforeBind", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Expect(hook != null, "the test hook is gone");
            var refused = 0;
            hook!.SetValue(null, (Action<int>)(attempt => { if (attempt < 3) { refused++; throw new SocketException((int)SocketError.NoBufferSpaceAvailable); } }));
            try
            {
                using var pc = SpawnDev.RTC.RTCPeerConnectionFactory.Create(null);
                pc.CreateDataChannel("x");
                var offer = await pc.CreateOffer();
                Expect(refused == 3 && offer.Sdp.Contains("a=ice-ufrag"), $"refused {refused} times, offer {offer.Sdp?.Length}");
            }
            finally { hook.SetValue(null, null); }
        }

        /// <summary>
        /// An offer on a PC whose pool threads are all taken. It waited for one of them to gather its addresses, and blocked another one meanwhile: several devices or
        /// connections in one program kept each other waiting for seconds (2026-12-29).
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public Task PeerConnection_OfferNeedsNoPoolThread()
        {
            System.Threading.ThreadPool.GetMinThreads(out var threads, out _);
            using var release = new System.Threading.ManualResetEventSlim();
            using var ended = new System.Threading.CountdownEvent(threads + 100);
            for (var i = 0; i < threads + 100; i++) System.Threading.ThreadPool.UnsafeQueueUserWorkItem(_ => { release.Wait(20000); ended.Signal(); }, null);
            string? sdp = null; Exception? wrong = null;
            var making = new System.Threading.Thread(() =>
            {
                try
                {
                    using var pc = SpawnDev.RTC.RTCPeerConnectionFactory.Create(null);
                    pc.CreateDataChannel("x");
                    sdp = pc.CreateOffer().GetAwaiter().GetResult().Sdp;
                }
                catch (Exception ex) { wrong = ex; }
            }) { IsBackground = true };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            making.Start();
            var inTime = making.Join(5000);
            var took = watch.ElapsedMilliseconds;
            release.Set();
            making.Join(20000);
            ended.Wait(20000);
            Expect(wrong == null, "the offer failed: " + wrong);
            Expect(inTime, "the offer waited for a thread of the pool");
            Expect(sdp!.Contains("a=candidate"), "the offer has no address");
            Console.WriteLine($"offer after {took} ms with every pool thread taken");
            return Task.CompletedTask;
        }

        /// <summary>
        /// Connections made at the same time ask the system for its network adapters once, not each of them twice: on a busy PC every question took seconds and
        /// held a thread (Worf's thread stacks, 2026-12-29). And each of them still has its addresses.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task PeerConnection_ManyAtOnce_AskForTheAdaptersOnce()
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var reads = typeof(SIPSorcery.Sys.NetServices).GetField("AdapterReads", Hidden);
            var known = typeof(SIPSorcery.Sys.NetServices).GetField("_adapters", Hidden);
            var lookup = typeof(SIPSorcery.Net.RtpIceChannel).GetField("_dnsLookupClient", Hidden);
            Expect(reads != null && known != null && lookup != null, "a test hook is gone");
            known!.SetValue(null, null);
            lookup!.SetValue(null, null);
            var before = (int)reads!.GetValue(null)!;
            var candidates = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                using var pc = SpawnDev.RTC.RTCPeerConnectionFactory.Create(null);
                pc.CreateDataChannel("x");
                return (await pc.CreateOffer()).Sdp.Split("a=candidate").Length - 1;
            })));
            var asked = (int)reads.GetValue(null)! - before;
            Expect(candidates.All(c => c > 0 && c == candidates[0]), "addresses in the offers: " + string.Join(", ", candidates));
            Expect(asked == 1, $"8 connections have asked for the adapters {asked} times");
            Expect(lookup.GetValue(null) == null, "a client for name lookups was made, and there was no name");
        }

        /// <summary>A room left while the tracker is away stays left: the reconnect used to announce this peer there again.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task TrackerSignalingClient_RoomLeftWithoutTheTracker_StaysLeft()
        {
            var httpPort = GetFreeTcpPort();
            var (left, kept) = (SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20)), SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20)));
            await using var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", RandomNumberGenerator.GetBytes(20)) { ReconnectDelayOverride = TimeSpan.FromMilliseconds(300) };
            foreach (var room in new[] { left, kept }) await client.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 0 });
            for (int i = 0; i < 400 && !client.Reconnecting; i++) await Task.Delay(25);
            Expect(client.Reconnecting, "fixture: the client is not reconnecting");
            await client.AnnounceAsync(left, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "stopped" });
            TrackerSignalingServer? tracker = null;
            await using var app = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker = t);
            await app.StartAsync();
            for (int i = 0; i < 400 && tracker!.Rooms.Count == 0; i++) await Task.Delay(25);
            await Task.Delay(500);
            Expect(tracker!.Rooms.Count == 1, $"{tracker.Rooms.Count} rooms at the tracker, one was left");
        }

        /// <summary>
        /// A server that stops closes its clients' sockets at once. The host used to wait 30 s for them with each update of the hub, and they met each other
        /// through a server whose TURN was gone already.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task TrackerServer_Stops_WithoutWaitingForItsClients()
        {
            var httpPort = GetFreeTcpPort();
            await using var app = BuildSignalingApp(httpPort, allowedOrigins: null, _ => { });
            await app.StartAsync();
            var url = $"ws://127.0.0.1:{httpPort}/announce";
            await using var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient(url, RandomNumberGenerator.GetBytes(20));
            await client.AnnounceAsync(SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20)), new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 0 });
            for (int i = 0; i < 200 && !client.IsConnected; i++) await Task.Delay(25);
            Expect(client.IsConnected, "fixture: the client did not connect");
            using var silent = new System.Net.WebSockets.ClientWebSocket();   // never reads, so it never answers the close
            await silent.ConnectAsync(new Uri(url), CancellationToken.None);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await app.StopAsync();
            Expect(sw.Elapsed < TimeSpan.FromSeconds(5), $"the server took {sw.Elapsed.TotalSeconds:0.0} s to stop");
            for (int i = 0; i < 80 && client.IsConnected; i++) await Task.Delay(25);
            Expect(!client.IsConnected, "the client did not notice that the server stopped");
            Console.WriteLine($"stopped after {sw.Elapsed.TotalSeconds:0.0} s");
        }

        /// <summary>
        /// A client disposed while its socket is still connecting stays disposed. The failed attempt used to start the reconnect timer, and
        /// the client then came back to life with a connection nobody owned.
        /// </summary>
        [TestMethod(Timeout = 30000)]
        public async Task TrackerSignalingClient_DisposedWhileConnecting_StaysDisposed()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);   // accepts, and never answers the upgrade
            listener.Start();
            try
            {
                var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/announce", RandomNumberGenerator.GetBytes(20))
                    { ReconnectDelayOverride = TimeSpan.FromMilliseconds(300) };
                using var first = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Expect(!client.IsConnected, "fixture: connected without an answer");
                var stream = first.GetStream();
                var buffer = new byte[4096];
                Expect(await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) > 0, "fixture: no upgrade request");
                await client.DisposeAsync();
                int more = 1;
                try { more = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (IOException) { more = 0; }        // a reset ends it too
                catch (TimeoutException) { }
                Expect(more == 0, "the connect goes on after the client was disposed");
                await Task.Delay(2000);
                Expect(client.Destroyed, "the disposed client is alive again");
                Expect(!listener.Pending(), "the disposed client connected again");
            }
            finally { listener.Stop(); }
        }

        private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }

        /// <summary>Unauthenticated Allocate (401 challenge), then an authenticated one; returns the relayed address and the auth state.</summary>
        private static async Task<(IPEndPoint Relay, byte[] Nonce, byte[] RealmBytes)> AllocateRelayAsync(UdpClient udp, IPEndPoint turn, string user, string realm, string pass)
        {
            var transport = (Func<byte[], STUNAttribute>)(_ => new STUNAttribute(STUNAttributeTypesEnum.RequestedTransport, new byte[] { 17, 0, 0, 0 }));
            var challenge = await TurnRequestAsync(udp, turn, STUNMessageTypesEnum.Allocate, null, transport) ?? throw new Exception("no Allocate challenge");
            var nonce = challenge.Attributes.First(x => x.AttributeType == STUNAttributeTypesEnum.Nonce).Value;
            var realmBytes = challenge.Attributes.First(x => x.AttributeType == STUNAttributeTypesEnum.Realm).Value;
            var ok = await TurnRequestAsync(udp, turn, STUNMessageTypesEnum.Allocate, (user, realm, pass, nonce, realmBytes), transport);
            Expect(ok, STUNMessageTypesEnum.AllocateSuccessResponse, null, "the authenticated Allocate");
            var relayed = ok!.Attributes.OfType<STUNXORAddressAttribute>().First(x => x.AttributeType == STUNAttributeTypesEnum.XORRelayedAddress);
            return (new IPEndPoint(relayed.Address, relayed.Port), nonce, realmBytes);
        }

        private static async Task SendIndicationAsync(UdpClient udp, IPEndPoint turn, IPEndPoint peer, byte[] payload)
        {
            var tx = RandomNumberGenerator.GetBytes(12);
            var msg = new STUNMessage(STUNMessageTypesEnum.SendIndication);
            msg.Header.TransactionId = tx;
            msg.Attributes.Add(new STUNXORAddressAttribute(STUNAttributeTypesEnum.XORPeerAddress, peer.Port, peer.Address, tx));
            msg.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Data, payload));
            var bytes = msg.ToByteBuffer(null, false);
            await udp.SendAsync(bytes, bytes.Length, turn);
        }

        /// <summary>The next relayed delivery on <paramref name="udp"/>: a Data indication (Channel null, From set) or ChannelData (Channel set); null on timeout.</summary>
        private static async Task<(ushort? Channel, IPEndPoint? From, byte[] Payload)?> ReceiveRelayedAsync(UdpClient udp)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    var buf = r.Buffer;
                    if (buf.Length >= 4 && (buf[0] & 0xC0) == 0x40)
                    {
                        var len = (buf[2] << 8) | buf[3];
                        return ((ushort)((buf[0] << 8) | buf[1]), null, buf.AsSpan(4, len).ToArray());
                    }
                    var msg = STUNMessage.ParseSTUNMessage(buf, buf.Length);
                    if (msg?.Header.MessageType != STUNMessageTypesEnum.DataIndication) continue;
                    var from = msg.Attributes.OfType<STUNXORAddressAttribute>().First(x => x.AttributeType == STUNAttributeTypesEnum.XORPeerAddress);
                    var data = msg.Attributes.First(x => x.AttributeType == STUNAttributeTypesEnum.Data).Value;
                    return (null, new IPEndPoint(from.Address, from.Port), data);
                }
            }
            catch (OperationCanceledException) { return null; }
        }

        private static string Describe((ushort? Channel, IPEndPoint? From, byte[] Payload)? r) =>
            r is not { } v ? "nothing within 3 s" : $"{(v.Channel is { } c ? $"ChannelData 0x{c:X4}" : $"Data indication from {v.From}")} '{Encoding.UTF8.GetString(v.Payload)}'";

        // --- TURN credentials on a socket that is still connecting, or reconnecting (Geordi, 2026-12-01) ---------------

        [TestMethod(Timeout = 30000)]
        public async Task TrackerIssuedTurnCredentials_FreshClient_AnnounceThenRequestWithoutWaiting()
        {
            // The documented flow on a brand-new client: announce, then ask, without waiting for the socket. RTC 2.5.6 threw
            // "The tracker socket is not connected." here, while the announce was quietly queued.
            var httpPort = GetFreeTcpPort();
            var issuer = EphemeralTurnCredentials.Issuer("fresh-client-secret-32-bytes-padding-ok!", new[] { "turn:127.0.0.1:3478?transport=udp" }, TimeSpan.FromMinutes(5));
            TrackerSignalingServer tracker = null!;
            using var app = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker = t, issuer);
            await app.StartAsync();
            var peerId = RandomNumberGenerator.GetBytes(20);
            var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", peerId);
            try
            {
                var room = SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20));
                await client.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 0 });
                var creds = await client.RequestTurnCredentialsAsync();
                if (!creds.Username.EndsWith(":" + Convert.ToHexString(peerId).ToLowerInvariant()))
                    throw new Exception($"unexpected username {creds.Username}");
            }
            finally
            {
                await client.DisposeAsync();
                await app.StopAsync();
            }
        }

        [TestMethod(Timeout = 60000)]
        public async Task TrackerIssuedTurnCredentials_Reconnect_ReannouncesAndRequestWaits()
        {
            // The tracker restarts under a connected client. A request made while the socket is down waits for the reconnect,
            // and the client re-announces its rooms on reconnect (as the JS client does), so the new tracker knows the peer and
            // issues credentials. Before: the request threw, and nothing re-announced until the next interval.
            var httpPort = GetFreeTcpPort();
            const string secret = "reconnect-secret-32-bytes-padding-okay!!";
            var issuer = EphemeralTurnCredentials.Issuer(secret, new[] { "turn:127.0.0.1:3478?transport=udp" }, TimeSpan.FromMinutes(5));
            TrackerSignalingServer tracker1 = null!, tracker2 = null!;
            var app1 = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker1 = t, issuer);
            await app1.StartAsync();
            var peerId = RandomNumberGenerator.GetBytes(20);
            var peerWire = Encoding.Latin1.GetString(peerId);
            var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", peerId) { ReconnectDelayOverride = TimeSpan.FromSeconds(1) };
            Microsoft.AspNetCore.Builder.WebApplication? app2 = null;
            try
            {
                var room = SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20));
                await client.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 0 });
                await client.RequestTurnCredentialsAsync();
                if (!tracker1.IsPeerConnected(peerWire)) throw new Exception("the first tracker does not know the peer");

                // Drop the tracker; the client sees its socket close.
                using (var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3))) { try { await app1.StopAsync(stopCts.Token); } catch (OperationCanceledException) { } }
                await app1.DisposeAsync();
                for (int i = 0; i < 200 && client.IsConnected; i++) await Task.Delay(25);
                if (client.IsConnected) throw new Exception("the client never noticed the tracker going away");

                // Ask while disconnected, then bring a NEW tracker up on the same port.
                var pending = client.RequestTurnCredentialsAsync(timeout: TimeSpan.FromSeconds(30));
                app2 = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker2 = t, issuer);
                await app2.StartAsync();
                var creds = await pending;
                if (!creds.Username.EndsWith(":" + Convert.ToHexString(peerId).ToLowerInvariant())) throw new Exception($"unexpected username {creds.Username}");
                if (!tracker2.IsPeerConnected(peerWire)) throw new Exception("the new tracker does not know the peer after the reconnect");
            }
            finally
            {
                await client.DisposeAsync();
                if (app2 != null) { await app2.StopAsync(); await app2.DisposeAsync(); }
            }
        }

        /// <summary>
        /// A client that connects again introduces itself to the tracker and has its TURN credentials before it builds offers. A TURN server gated on the tracker
        /// refuses a peer that the tracker does not know: offers built too early had no relay candidate, and never connected over the internet.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public Task TrackerIssuedTurnCredentials_Reconnect_OffersHaveTheRelay() => ReconnectOffersAsync(turnAfterwards: true);

        /// <summary>A tracker that issues no credentials any more: the offers come all the same.</summary>
        [TestMethod(Timeout = 60000)]
        public Task TrackerIssuedTurnCredentials_Reconnect_RefusedCredentials_OffersCome() => ReconnectOffersAsync(turnAfterwards: false);

        private static async Task ReconnectOffersAsync(bool turnAfterwards)
        {
            const string secret = "reconnect-offers-secret-32-bytes-okay!!", realm = "spawndev-rtc-test";
            int httpPort = GetFreeTcpPort(), turnPort = GetFreeUdpPort();
            var issuer = EphemeralTurnCredentials.Issuer(secret, new[] { $"turn:127.0.0.1:{turnPort}?transport=udp" }, TimeSpan.FromMinutes(5));
            TrackerSignalingServer tracker = null!;
            var app = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker = t, issuer);
            await app.StartAsync();
            using var turn = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false, RelayAddress = UnreachableRelayAddress,
                Realm = realm, ResolveHmacKey = name => EphemeralTurnCredentials.TrackerGatedResolver(secret, realm, tracker)(name),
            });
            turn.Start();
            var client = new SpawnDev.RTC.Signaling.TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", RandomNumberGenerator.GetBytes(20)) { ReconnectDelayOverride = TimeSpan.FromMilliseconds(300) };
            using var inner = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(new SpawnDev.RTC.RTCPeerConnectionConfig());
            inner.ConfigProvider = () => client.TurnCredentials is { } creds ? new SpawnDev.RTC.RTCPeerConnectionConfig().WithTurn(creds) : null;
            var handler = new OfferLog(inner);
            try
            {
                var room = SpawnDev.RTC.Signaling.RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20));
                client.Subscribe(room, handler);
                Expect(await client.PrepareTurnAsync(room) != null, "fixture: no credentials");
                await client.AnnounceAsync(room, new SpawnDev.RTC.Signaling.AnnounceOptions { NumWant = 1 });
                var first = await handler.NextAsync();
                Expect(first.Contains(" typ relay"), "fixture: the first offer has no relay candidate");

                using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3))) { try { await app.StopAsync(stop.Token); } catch (OperationCanceledException) { } }
                await app.DisposeAsync();
                for (int i = 0; i < 200 && client.IsConnected; i++) await Task.Delay(25);
                Expect(!client.IsConnected, "fixture: the client did not notice that the tracker went away");
                app = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker = t, turnAfterwards ? issuer : null);
                await app.StartAsync();

                var next = await handler.NextAsync();
                if (turnAfterwards) Expect(next.Contains(" typ relay"), "the first offer after the reconnect has no relay candidate");
                await Task.Delay(1000);
                Expect(handler.Count == 0, "the client announced with offers twice after one reconnect");
            }
            finally
            {
                await client.DisposeAsync();
                turn.Stop();
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        private sealed class OfferLog(SpawnDev.RTC.Signaling.ISignalingRoomHandler inner) : SpawnDev.RTC.Signaling.ISignalingRoomHandler
        {
            private readonly System.Threading.Channels.Channel<string> _offers = System.Threading.Channels.Channel.CreateUnbounded<string>();
            public int Count => _offers.Reader.Count;
            public async Task<string> NextAsync() => await _offers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            public async Task<IReadOnlyList<SpawnDev.RTC.Signaling.SignalingOffer>> CreateOffersAsync(int count, CancellationToken ct)
            {
                var offers = await inner.CreateOffersAsync(count, ct);
                foreach (var offer in offers) _offers.Writer.TryWrite(offer.OfferSdp);
                return offers;
            }
            public Task<string?> HandleOfferAsync(byte[] remotePeerId, byte[] offerId, string offerSdp, CancellationToken ct) => inner.HandleOfferAsync(remotePeerId, offerId, offerSdp, ct);
            public Task HandleAnswerAsync(byte[] remotePeerId, byte[] offerId, string answerSdp, CancellationToken ct) => inner.HandleAnswerAsync(remotePeerId, offerId, answerSdp, ct);
        }

        // --- Requests on an existing allocation are authenticated (Geordi's review, 2026-12-01) ---------------

        [TestMethod(Timeout = 60000)]
        public async Task TrackerGated_E2E_RefreshPermissionChannelBindAreAuthenticatedAndLifetimeCapped()
        {
            // Before SIPSorcery 10.0.16 only Allocate checked credentials: Refresh, CreatePermission and ChannelBind were
            // answered with success whatever they carried, and Refresh took any LIFETIME. A peer that allocated once could
            // keep the relay forever after its credentials expired or it left the tracker.
            var httpPort = GetFreeTcpPort();
            var turnPort = GetFreeUdpPort();
            const string sharedSecret = "refresh-auth-e2e-secret-32-bytes-padded!";
            const string realm = "spawndev-rtc-test";
            const string peerId = "bob-peer-id-for-the-refresh-auth-test";

            TrackerSignalingServer tracker = null!;
            using var app = BuildSignalingApp(httpPort, allowedOrigins: null, t => tracker = t);
            await app.StartAsync();
            var turnCfg = new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback, Port = turnPort, EnableUdp = true, EnableTcp = false, RelayAddress = IPAddress.Loopback,
                Realm = realm, ResolveHmacKey = EphemeralTurnCredentials.TrackerGatedResolver(sharedSecret, realm, tracker),
            };
            using var turn = new TurnServer(turnCfg);
            turn.Start();
            var turnEp = new IPEndPoint(IPAddress.Loopback, turnPort);
            var peerEp = new IPEndPoint(IPAddress.Loopback, 40001);
            try
            {
                using var ws = new System.Net.WebSockets.ClientWebSocket();
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/announce"), default);
                var announce = Encoding.UTF8.GetBytes("{\"action\":\"announce\",\"info_hash\":\"yyyyyyyyyyyyyyyyyyyy\",\"peer_id\":\"" + peerId + "\",\"numwant\":0}");
                await ws.SendAsync(announce, System.Net.WebSockets.WebSocketMessageType.Text, true, default);
                for (int i = 0; i < 100 && !tracker.IsPeerConnected(peerId); i++) await Task.Delay(20);
                if (!tracker.IsPeerConnected(peerId)) throw new Exception("the tracker never registered the announce");

                var (user, pass) = EphemeralTurnCredentials.Generate(sharedSecret, peerId, TimeSpan.FromMinutes(5));
                using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var auth = await AllocateAndCaptureAuthState(udp, turnEp, user, realm, pass)
                    ?? throw new Exception("the authenticated Allocate failed");

                // 1. Refresh without MESSAGE-INTEGRITY: 401 with a fresh REALM + NONCE challenge.
                var unsigned = await TurnRequestAsync(udp, turnEp, STUNMessageTypesEnum.Refresh, null, LifetimeAttr(600));
                Expect(unsigned, STUNMessageTypesEnum.RefreshErrorResponse, 401, "an unsigned Refresh");
                if (!unsigned!.Attributes.Any(a => a.AttributeType == STUNAttributeTypesEnum.Nonce)) throw new Exception("the 401 to an unsigned Refresh carried no NONCE");

                // 2. A signed Refresh asking for 0xFFFFFFFF s is capped at MaxLifetimeSeconds (3600).
                var capped = await TurnRequestAsync(udp, turnEp, STUNMessageTypesEnum.Refresh, (user, realm, pass, auth.Nonce, auth.RealmBytes), LifetimeAttr(uint.MaxValue));
                Expect(capped, STUNMessageTypesEnum.RefreshSuccessResponse, null, "a signed Refresh");
                var lt = capped!.Attributes.First(a => a.AttributeType == STUNAttributeTypesEnum.Lifetime).Value;
                var granted = (uint)((lt[0] << 24) | (lt[1] << 16) | (lt[2] << 8) | lt[3]);
                if (granted != 3600) throw new Exception($"Refresh asking for 0xFFFFFFFF s was granted {granted} s, not the 3600 s maximum");

                // 3. Valid credentials, but not the ones the allocation was made with: 441 Wrong Credentials.
                var (otherUser, otherPass) = EphemeralTurnCredentials.Generate(sharedSecret, peerId, TimeSpan.FromMinutes(7));
                var other = await TurnRequestAsync(udp, turnEp, STUNMessageTypesEnum.Refresh, (otherUser, realm, otherPass, auth.Nonce, auth.RealmBytes), LifetimeAttr(600));
                Expect(other, STUNMessageTypesEnum.RefreshErrorResponse, 441, "a Refresh with another username");

                // 4. While announced, signed CreatePermission and ChannelBind succeed.
                Expect(await TurnRequestAsync(udp, turnEp, STUNMessageTypesEnum.CreatePermission, (user, realm, pass, auth.Nonce, auth.RealmBytes), PeerAttr(peerEp)),
                    STUNMessageTypesEnum.CreatePermissionSuccessResponse, null, "a signed CreatePermission while announced");
                Expect(await TurnRequestAsync(udp, turnEp, STUNMessageTypesEnum.ChannelBind, (user, realm, pass, auth.Nonce, auth.RealmBytes), ChannelAttr(0x4000), PeerAttr(peerEp)),
                    STUNMessageTypesEnum.ChannelBindSuccessResponse, null, "a signed ChannelBind while announced");

                // 5. The peer leaves the tracker: the same, still unexpired credentials no longer keep the relay alive.
                await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", default);
                for (int i = 0; i < 100 && tracker.IsPeerConnected(peerId); i++) await Task.Delay(20);
                if (tracker.IsPeerConnected(peerId)) throw new Exception("the tracker kept the peer after its socket closed");
                Expect(await TurnRequestAsync(udp, turnEp, STUNMessageTypesEnum.Refresh, (user, realm, pass, auth.Nonce, auth.RealmBytes), LifetimeAttr(600)),
                    STUNMessageTypesEnum.RefreshErrorResponse, 401, "a Refresh after leaving the tracker");
                Expect(await TurnRequestAsync(udp, turnEp, STUNMessageTypesEnum.CreatePermission, (user, realm, pass, auth.Nonce, auth.RealmBytes), PeerAttr(peerEp)),
                    STUNMessageTypesEnum.CreatePermissionErrorResponse, 401, "a CreatePermission after leaving the tracker");
                Expect(await TurnRequestAsync(udp, turnEp, STUNMessageTypesEnum.ChannelBind, (user, realm, pass, auth.Nonce, auth.RealmBytes), ChannelAttr(0x4001), PeerAttr(peerEp)),
                    STUNMessageTypesEnum.ChannelBindErrorResponse, 401, "a ChannelBind after leaving the tracker");
            }
            finally
            {
                turn.Stop();
                await app.StopAsync();
            }
        }

        private static Func<byte[], STUNAttribute> LifetimeAttr(uint seconds) => _ => new STUNAttribute(STUNAttributeTypesEnum.Lifetime, seconds);
        private static Func<byte[], STUNAttribute> ChannelAttr(ushort channel) => _ => new STUNAttribute(STUNAttributeTypesEnum.ChannelNumber, new byte[] { (byte)(channel >> 8), (byte)channel, 0, 0 });
        private static Func<byte[], STUNAttribute> PeerAttr(IPEndPoint ep) => tx => new STUNXORAddressAttribute(STUNAttributeTypesEnum.XORPeerAddress, ep.Port, ep.Address, tx);

        /// <summary>Sends one TURN request on <paramref name="udp"/>, signed when <paramref name="auth"/> is given, and returns the parsed reply (null on timeout).</summary>
        private static async Task<STUNMessage?> TurnRequestAsync(UdpClient udp, IPEndPoint turn, STUNMessageTypesEnum type,
            (string User, string Realm, string Pass, byte[] Nonce, byte[] RealmBytes)? auth, params Func<byte[], STUNAttribute>[] attrs)
        {
            var tx = new byte[12];
            RandomNumberGenerator.Fill(tx);
            var req = new STUNMessage(type);
            req.Header.TransactionId = tx;
            foreach (var a in attrs) req.Attributes.Add(a(tx));
            byte[] bytes;
            if (auth is { } c)
            {
                req.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Username, Encoding.UTF8.GetBytes(c.User)));
                req.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Realm, c.RealmBytes));
                req.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Nonce, c.Nonce));
                bytes = req.ToByteBuffer(MD5.HashData(Encoding.UTF8.GetBytes($"{c.User}:{c.Realm}:{c.Pass}")), false);
            }
            else bytes = req.ToByteBuffer(null, false);
            await udp.SendAsync(bytes, bytes.Length, turn);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    var msg = STUNMessage.ParseSTUNMessage(r.Buffer, r.Buffer.Length);
                    if (msg != null && msg.Header.TransactionId.AsSpan().SequenceEqual(tx)) return msg;
                }
            }
            catch (OperationCanceledException) { return null; }
        }

        private static void Expect(STUNMessage? msg, STUNMessageTypesEnum type, int? errorCode, string what)
        {
            if (msg == null) throw new Exception($"{what}: no reply");
            var code = msg.Attributes.OfType<STUNErrorCodeAttribute>().FirstOrDefault()?.ErrorCode;
            if (msg.Header.MessageType != type || (errorCode != null && code != errorCode))
                throw new Exception($"{what}: expected {type}{(errorCode != null ? " " + errorCode : "")}, got {msg.Header.MessageType}{(code != null ? " " + code : "")}");
        }

        // --- TURN end-to-end relay forwarding ----------------------------------

        [TestMethod(Timeout = 15000)]
        public async Task TurnRelay_E2E_SendIndicationForwardsDataToRawPeer()
        {
            // Full RFC 5766 §10 round-trip through the TURN server:
            //   1. Client A allocates a relay on the TURN server (gets relay endpoint).
            //   2. Client A creates permission for raw peer B's address.
            //   3. Client A sends a SendIndication containing XORPeerAddress=B + Data=payload.
            //   4. TURN server's HandleSendIndication forwards the payload from A's
            //      relay-socket to B's real UDP endpoint (the actual wire relay).
            //   5. Raw peer B (not a TURN client - just a UdpClient) receives the payload.
            //
            // Proves the relay-forward path works end-to-end, not just Allocate.
            // Closes the Plans/PLAN-Full-WebRTC-Coverage.md "TURN relay E2E test" gap.

            var controlPort = GetFreeUdpPort();
            const string realm = "spawndev-rtc-test";
            const string user = "alice";
            const string pass = "s3cret";

            var turnCfg = new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback,
                Port = controlPort,
                EnableUdp = true,
                EnableTcp = false,
                RelayAddress = IPAddress.Loopback,
                Username = user,
                Password = pass,
                Realm = realm,
            };

            using var turn = new TurnServer(turnCfg);
            turn.Start();
            try
            {
                await Task.Delay(150);

                // Raw peer B: bare UdpClient, NOT a TURN client. Listens for the relayed bytes.
                using var peerB = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var peerBEndpoint = (IPEndPoint)peerB.Client.LocalEndPoint!;

                // Client A: a real TURN client with its own allocation.
                using var clientA = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var turnEp = new IPEndPoint(IPAddress.Loopback, controlPort);

                // --- Step 1: Allocate via standard 401-challenge-then-authed sequence ---
                var allocateAuthState = await AllocateAndCaptureAuthState(clientA, turnEp, user, realm, pass);
                if (allocateAuthState == null)
                    throw new Exception("TURN Allocate did not complete");

                // --- Step 2: CreatePermission for peerB's endpoint ---
                var cpOk = await CreatePermissionAsync(clientA, turnEp, user, realm, pass,
                    allocateAuthState.Value.Nonce, allocateAuthState.Value.RealmBytes, peerBEndpoint);
                if (!cpOk) throw new Exception("CreatePermission request failed");

                // --- Step 3: SendIndication with payload targeted at peerB ---
                var payload = Encoding.UTF8.GetBytes("turn-e2e-test-payload-" + Guid.NewGuid().ToString("N"));
                await SendSendIndicationAsync(clientA, turnEp, peerBEndpoint, payload);

                // --- Step 4: Raw peerB should receive the payload via the TURN relay socket ---
                using var recvCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var result = await peerB.ReceiveAsync(recvCts.Token);
                if (!result.Buffer.AsSpan().SequenceEqual(payload))
                    throw new Exception(
                        $"Payload mismatch: sent {payload.Length} bytes, received {result.Buffer.Length} bytes. " +
                        "The TURN relay-forward path did not forward the exact bytes we sent.");
            }
            finally
            {
                turn.Stop();
            }
        }

        /// <summary>
        /// Allocate round-trip + capture the NONCE + REALM bytes the server gave us.
        /// Subsequent requests (CreatePermission, SendIndication if MESSAGE-INTEGRITY'd)
        /// need to echo the same realm + nonce back.
        /// </summary>
        private static async Task<(byte[] Nonce, byte[] RealmBytes)?> AllocateAndCaptureAuthState(
            UdpClient udp, IPEndPoint turn, string username, string realm, string password)
        {
            // Unauth Allocate -> expect 401 with REALM + NONCE
            var txId = new byte[12];
            RandomNumberGenerator.Fill(txId);
            var req = new SIPSorcery.Net.STUNMessage(SIPSorcery.Net.STUNMessageTypesEnum.Allocate);
            req.Header.TransactionId = txId;
            req.Attributes.Add(new SIPSorcery.Net.STUNAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.RequestedTransport, new byte[] { 17, 0, 0, 0 }));
            var bytes = req.ToByteBuffer(null, false);
            await udp.SendAsync(bytes, bytes.Length, turn);

            using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var challenge = await udp.ReceiveAsync(cts1.Token);
            var challengeMsg = SIPSorcery.Net.STUNMessage.ParseSTUNMessage(challenge.Buffer, challenge.Buffer.Length);
            if (challengeMsg == null) return null;

            var realmAttr = challengeMsg.Attributes.FirstOrDefault(a => a.AttributeType == SIPSorcery.Net.STUNAttributeTypesEnum.Realm);
            var nonceAttr = challengeMsg.Attributes.FirstOrDefault(a => a.AttributeType == SIPSorcery.Net.STUNAttributeTypesEnum.Nonce);
            if (realmAttr?.Value == null || nonceAttr?.Value == null) return null;

            // Authed Allocate
            var txId2 = new byte[12];
            RandomNumberGenerator.Fill(txId2);
            var req2 = new SIPSorcery.Net.STUNMessage(SIPSorcery.Net.STUNMessageTypesEnum.Allocate);
            req2.Header.TransactionId = txId2;
            req2.Attributes.Add(new SIPSorcery.Net.STUNAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.RequestedTransport, new byte[] { 17, 0, 0, 0 }));
            req2.Attributes.Add(new SIPSorcery.Net.STUNAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.Username, Encoding.UTF8.GetBytes(username)));
            req2.Attributes.Add(new SIPSorcery.Net.STUNAttribute(SIPSorcery.Net.STUNAttributeTypesEnum.Realm, realmAttr.Value));
            req2.Attributes.Add(new SIPSorcery.Net.STUNAttribute(SIPSorcery.Net.STUNAttributeTypesEnum.Nonce, nonceAttr.Value));

            var key = MD5.HashData(Encoding.UTF8.GetBytes($"{username}:{realm}:{password}"));
            var authBytes = req2.ToByteBuffer(key, false);
            await udp.SendAsync(authBytes, authBytes.Length, turn);

            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var success = await udp.ReceiveAsync(cts2.Token);
            var successMsg = SIPSorcery.Net.STUNMessage.ParseSTUNMessage(success.Buffer, success.Buffer.Length);
            if (successMsg == null) return null;
            if (successMsg.Header.MessageType != SIPSorcery.Net.STUNMessageTypesEnum.AllocateSuccessResponse) return null;

            return (nonceAttr.Value, realmAttr.Value);
        }

        /// <summary>CreatePermission for a specific peer endpoint.</summary>
        private static async Task<bool> CreatePermissionAsync(
            UdpClient udp, IPEndPoint turn, string username, string realm, string password,
            byte[] nonce, byte[] realmBytes, IPEndPoint peerEp)
        {
            var txId = new byte[12];
            RandomNumberGenerator.Fill(txId);
            var req = new SIPSorcery.Net.STUNMessage(SIPSorcery.Net.STUNMessageTypesEnum.CreatePermission);
            req.Header.TransactionId = txId;
            req.Attributes.Add(new SIPSorcery.Net.STUNXORAddressAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.XORPeerAddress,
                peerEp.Port, peerEp.Address, txId));
            req.Attributes.Add(new SIPSorcery.Net.STUNAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.Username, Encoding.UTF8.GetBytes(username)));
            req.Attributes.Add(new SIPSorcery.Net.STUNAttribute(SIPSorcery.Net.STUNAttributeTypesEnum.Realm, realmBytes));
            req.Attributes.Add(new SIPSorcery.Net.STUNAttribute(SIPSorcery.Net.STUNAttributeTypesEnum.Nonce, nonce));

            var key = MD5.HashData(Encoding.UTF8.GetBytes($"{username}:{realm}:{password}"));
            var bytes = req.ToByteBuffer(key, false);
            await udp.SendAsync(bytes, bytes.Length, turn);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var resp = await udp.ReceiveAsync(cts.Token);
            var msg = SIPSorcery.Net.STUNMessage.ParseSTUNMessage(resp.Buffer, resp.Buffer.Length);
            return msg?.Header.MessageType == SIPSorcery.Net.STUNMessageTypesEnum.CreatePermissionSuccessResponse;
        }

        [TestMethod(Timeout = 15000)]
        public async Task TurnRelay_E2E_DataIndicationDeliversPeerPayloadToClient()
        {
            // Reverse direction of the forward relay test:
            //   1. Client A allocates a relay on the TURN server (gets XOR-RELAYED-ADDRESS).
            //   2. Client A CreatePermission for raw peer B's address (so the TURN server
            //      will accept inbound UDP from B).
            //   3. Raw peer B (a bare UdpClient) sends payload UDP -> A's relay endpoint.
            //   4. TURN server's RelayUdpToClientAsync receives on A's relay socket and
            //      wraps the payload in a DataIndication.
            //   5. Client A receives the DataIndication and extracts the original bytes.
            //
            // Proves the incoming-relay path works end-to-end (peer -> TURN server -> client).
            // Together with TurnRelay_E2E_SendIndicationForwardsDataToRawPeer this covers
            // the full bidirectional RFC 5766 §10 data path.

            var controlPort = GetFreeUdpPort();
            const string realm = "spawndev-rtc-test";
            const string user = "alice";
            const string pass = "s3cret";

            var turnCfg = new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback,
                Port = controlPort,
                EnableUdp = true,
                EnableTcp = false,
                RelayAddress = IPAddress.Loopback,
                Username = user,
                Password = pass,
                Realm = realm,
            };

            using var turn = new TurnServer(turnCfg);
            turn.Start();
            try
            {
                await Task.Delay(150);

                using var peerB = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var peerBEndpoint = (IPEndPoint)peerB.Client.LocalEndPoint!;

                using var clientA = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var turnEp = new IPEndPoint(IPAddress.Loopback, controlPort);

                // Allocate + capture relayed-address so peerB knows where to send.
                var (authState, relayEp) = await AllocateAndGetRelayAddressAsync(clientA, turnEp, user, realm, pass);
                if (authState == null || relayEp == null)
                    throw new Exception("TURN Allocate did not return a relay endpoint");

                // CreatePermission for peerB so the TURN server will accept + forward
                // UDP arriving from that address.
                var cpOk = await CreatePermissionAsync(clientA, turnEp, user, realm, pass,
                    authState.Value.Nonce, authState.Value.RealmBytes, peerBEndpoint);
                if (!cpOk) throw new Exception("CreatePermission request failed");

                // Peer B sends a raw UDP packet directly to A's relay address.
                var payload = Encoding.UTF8.GetBytes("turn-reverse-test-" + Guid.NewGuid().ToString("N"));
                await peerB.SendAsync(payload, payload.Length, relayEp);

                // Client A should now receive a DataIndication wrapping that payload.
                using var recvCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (true)
                {
                    var result = await clientA.ReceiveAsync(recvCts.Token);
                    var msg = SIPSorcery.Net.STUNMessage.ParseSTUNMessage(result.Buffer, result.Buffer.Length);
                    if (msg == null) continue;
                    if (msg.Header.MessageType != SIPSorcery.Net.STUNMessageTypesEnum.DataIndication) continue;

                    var dataAttr = msg.Attributes.FirstOrDefault(a => a.AttributeType == SIPSorcery.Net.STUNAttributeTypesEnum.Data);
                    if (dataAttr?.Value == null)
                        throw new Exception("DataIndication arrived but had no Data attribute");
                    if (!dataAttr.Value.AsSpan().SequenceEqual(payload))
                        throw new Exception(
                            $"Payload mismatch: peerB sent {payload.Length} bytes, A received {dataAttr.Value.Length} bytes via DataIndication. " +
                            "The TURN peer-to-client relay path corrupted or replaced the payload.");
                    return; // success
                }
            }
            finally
            {
                turn.Stop();
            }
        }

        /// <summary>
        /// Allocate variant that also returns the XOR-RELAYED-ADDRESS endpoint from
        /// the success response - needed for the reverse-direction relay test
        /// where a peer sends data TO the client's relay endpoint.
        /// </summary>
        private static async Task<((byte[] Nonce, byte[] RealmBytes)? Auth, IPEndPoint? Relay)> AllocateAndGetRelayAddressAsync(
            UdpClient udp, IPEndPoint turn, string username, string realm, string password)
        {
            var txId = new byte[12];
            RandomNumberGenerator.Fill(txId);
            var req = new SIPSorcery.Net.STUNMessage(SIPSorcery.Net.STUNMessageTypesEnum.Allocate);
            req.Header.TransactionId = txId;
            req.Attributes.Add(new SIPSorcery.Net.STUNAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.RequestedTransport, new byte[] { 17, 0, 0, 0 }));
            var bytes = req.ToByteBuffer(null, false);
            await udp.SendAsync(bytes, bytes.Length, turn);

            using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var challenge = await udp.ReceiveAsync(cts1.Token);
            var challengeMsg = SIPSorcery.Net.STUNMessage.ParseSTUNMessage(challenge.Buffer, challenge.Buffer.Length);
            if (challengeMsg == null) return (null, null);

            var realmAttr = challengeMsg.Attributes.FirstOrDefault(a => a.AttributeType == SIPSorcery.Net.STUNAttributeTypesEnum.Realm);
            var nonceAttr = challengeMsg.Attributes.FirstOrDefault(a => a.AttributeType == SIPSorcery.Net.STUNAttributeTypesEnum.Nonce);
            if (realmAttr?.Value == null || nonceAttr?.Value == null) return (null, null);

            var txId2 = new byte[12];
            RandomNumberGenerator.Fill(txId2);
            var req2 = new SIPSorcery.Net.STUNMessage(SIPSorcery.Net.STUNMessageTypesEnum.Allocate);
            req2.Header.TransactionId = txId2;
            req2.Attributes.Add(new SIPSorcery.Net.STUNAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.RequestedTransport, new byte[] { 17, 0, 0, 0 }));
            req2.Attributes.Add(new SIPSorcery.Net.STUNAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.Username, Encoding.UTF8.GetBytes(username)));
            req2.Attributes.Add(new SIPSorcery.Net.STUNAttribute(SIPSorcery.Net.STUNAttributeTypesEnum.Realm, realmAttr.Value));
            req2.Attributes.Add(new SIPSorcery.Net.STUNAttribute(SIPSorcery.Net.STUNAttributeTypesEnum.Nonce, nonceAttr.Value));

            var key = MD5.HashData(Encoding.UTF8.GetBytes($"{username}:{realm}:{password}"));
            var authBytes = req2.ToByteBuffer(key, false);
            await udp.SendAsync(authBytes, authBytes.Length, turn);

            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var success = await udp.ReceiveAsync(cts2.Token);
            var successMsg = SIPSorcery.Net.STUNMessage.ParseSTUNMessage(success.Buffer, success.Buffer.Length);
            if (successMsg?.Header.MessageType != SIPSorcery.Net.STUNMessageTypesEnum.AllocateSuccessResponse)
                return (null, null);

            IPEndPoint? relayEp = null;
            foreach (var attr in successMsg.Attributes)
            {
                if (attr.AttributeType != SIPSorcery.Net.STUNAttributeTypesEnum.XORRelayedAddress) continue;
                if (attr.Value == null || attr.Value.Length < 8) continue;
                int xorPort = ((attr.Value[2] << 8) | attr.Value[3]) ^ 0x2112;
                int a0 = attr.Value[4] ^ 0x21;
                int a1 = attr.Value[5] ^ 0x12;
                int a2 = attr.Value[6] ^ 0xA4;
                int a3 = attr.Value[7] ^ 0x42;
                relayEp = new IPEndPoint(new IPAddress(new[] { (byte)a0, (byte)a1, (byte)a2, (byte)a3 }), xorPort);
                break;
            }

            return ((nonceAttr.Value, realmAttr.Value), relayEp);
        }

        /// <summary>
        /// SendIndication: tell the TURN server to forward a payload to the peer.
        /// Indications are unauth per RFC 5766 §10 (MESSAGE-INTEGRITY is not required).
        /// </summary>
        private static async Task SendSendIndicationAsync(
            UdpClient udp, IPEndPoint turn, IPEndPoint peerEp, byte[] payload)
        {
            var txId = new byte[12];
            RandomNumberGenerator.Fill(txId);
            var msg = new SIPSorcery.Net.STUNMessage(SIPSorcery.Net.STUNMessageTypesEnum.SendIndication);
            msg.Header.TransactionId = txId;
            msg.Attributes.Add(new SIPSorcery.Net.STUNXORAddressAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.XORPeerAddress,
                peerEp.Port, peerEp.Address, txId));
            msg.Attributes.Add(new SIPSorcery.Net.STUNAttribute(
                SIPSorcery.Net.STUNAttributeTypesEnum.Data, payload));

            var bytes = msg.ToByteBuffer(null, false);
            await udp.SendAsync(bytes, bytes.Length, turn);
        }

        // --- Relay port range (NAT port-forwarding support) --------------------

        [TestMethod]
        public async Task RelayPortRange_Allocate_BindsWithinRange()
        {
            // Pick a small, unlikely-to-be-in-use relay range and do a real
            // Allocate - the returned XOR-RELAYED-ADDRESS port must fall inside.
            var controlPort = GetFreeUdpPort();
            var rangeStart = GetFreeUdpPort();
            var rangeEnd = rangeStart + 10;
            const string realm = "spawndev-rtc-test";

            var turnCfg = new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback,
                Port = controlPort,
                EnableUdp = true,
                EnableTcp = false,
                RelayAddress = IPAddress.Loopback,
                Username = "alice",
                Password = "s3cret",
                Realm = realm,
                RelayPortRangeStart = rangeStart,
                RelayPortRangeEnd = rangeEnd,
            };

            using var turn = new TurnServer(turnCfg);
            turn.Start();
            try
            {
                await Task.Delay(150);
                var relay = await DoTurnAllocateAsync(IPAddress.Loopback, controlPort, "alice", realm, "s3cret");
                if (relay == null) throw new Exception("TURN Allocate failed");
                if (relay.Port < rangeStart || relay.Port > rangeEnd)
                    throw new Exception($"Relay port {relay.Port} is outside the configured range {rangeStart}-{rangeEnd}");
            }
            finally
            {
                turn.Stop();
            }
        }

        // --- Periodic re-announce (tracker-interval-driven) ------------------------

        /// <summary>
        /// The tracker-given announce interval must drive periodic re-announces, not just a single
        /// announce-on-connect. Regression guard for the previously-empty announce-interval timer in
        /// <see cref="TrackerSignalingClient"/>: the JS bittorrent-tracker reference re-announces every
        /// interval to keep pairing newly-arrived peers (so a thin cold-start swarm can grow). The
        /// duplicate-PC SCTP cascade that the empty timer was avoiding is held off by the Layers 1-3
        /// offer/answer dedup, verified separately (Docs/protocol-reference/08-offer-pairing-and-dedup.md).
        ///
        /// Spins an in-process tracker with a 1-second announce interval and asserts the client
        /// re-announces (CreateOffersAsync invoked) several times within a few intervals - the old
        /// behavior left CreateOffersAsync at exactly 1 (announce-once). Exercises the real
        /// TrackerSignalingClient + TrackerSignalingServer over a real WebSocket; no mocks.
        /// </summary>
        [TestMethod]
        public async Task TrackerSignaling_ReAnnounce_FiresAtTrackerInterval()
        {
            int httpPort = GetFreeTcpPort();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, httpPort));
            var app = builder.Build();
            app.UseWebSockets();
            app.UseRtcSignaling("/announce", new TrackerServerOptions { AnnounceIntervalSeconds = 1 });
            await app.StartAsync();
            try
            {
                var handler = new CountingRoomHandler();
                var peerId = new byte[20];
                RandomNumberGenerator.Fill(peerId);
                await using var client = new TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", peerId);
                var room = RoomKey.Random();
                client.Subscribe(room, handler);
                await client.AnnounceAsync(room, new AnnounceOptions { Event = "started", NumWant = 3 });

                // ~5 intervals at 1s. Expect the initial announce + several re-announces. The old
                // (empty-timer) behavior would leave this at exactly 1 for the whole session.
                await Task.Delay(5500);

                int calls = handler.CreateOffersCalls;
                if (calls < 3)
                    throw new Exception(
                        $"Periodic re-announce did not fire at the tracker interval: CreateOffersAsync was called " +
                        $"{calls} time(s) in ~5.5s at a 1s server interval (expected >= 3). The announce-interval " +
                        $"timer is not re-announcing.");
            }
            finally
            {
                await app.StopAsync();
            }
        }

        /// <summary>
        /// The tracker tells the peers that asked for it when another one's connection ends, also when the page is only being left (the browser keeps it, and
        /// its socket, in memory). Nobody else gets the message, and a peer that is back with a new connection before its old one ends is not gone.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task TrackerSignaling_TellsWhenAPeerIsGone()
        {
            int httpPort = GetFreeTcpPort();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, httpPort));
            var app = builder.Build();
            app.UseWebSockets();
            app.UseRtcSignaling("/announce", new TrackerServerOptions { AnnounceIntervalSeconds = 120 });
            await app.StartAsync();
            var clients = new List<TrackerSignalingClient>();
            try
            {
                var room = RoomKey.Random();
                async Task<(TrackerSignalingClient Client, CountingRoomHandler Handler, string Id)> JoinAsync(bool listens, byte[]? id = null, int offers = 0)
                {
                    id ??= RandomNumberGenerator.GetBytes(20);
                    var handler = new CountingRoomHandler { Listens = listens };
                    var client = new TrackerSignalingClient($"ws://127.0.0.1:{httpPort}/announce", id) { ReconnectDelayOverride = TimeSpan.FromMinutes(10) };
                    clients.Add(client);
                    client.Subscribe(room, handler);
                    var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    client.OnSwarmStats += (_, _) => answered.TrySetResult();
                    await client.AnnounceAsync(room, new AnnounceOptions { Event = "started", NumWant = offers });
                    await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    return (client, handler, Convert.ToHexString(id));
                }
                static async Task UntilAsync(Func<bool> done, string what)
                {
                    for (var end = Environment.TickCount64 + 5000; !done(); await Task.Delay(20)) if (Environment.TickCount64 > end) throw new Exception("not within 5 s: " + what);
                }
                var listener = await JoinAsync(true);
                // An answer and another room, both without the wish, do not take it back (an answer did, 2027-01-01).
                var first = await JoinAsync(true, offers: 1);
                await UntilAsync(() => first.Handler.Answers == 1, "the listener's answer");
                var otherRoom = RoomKey.Random();
                listener.Client.Subscribe(otherRoom, new CountingRoomHandler());
                await listener.Client.AnnounceAsync(otherRoom, new AnnounceOptions { Event = "started", NumWant = 0 });
                var deaf = await JoinAsync(false);
                await Task.Delay(200);
                await first.Client.DisposeAsync();
                await UntilAsync(() => listener.Handler.Gone.Contains(first.Id), "the word that a client that was disposed is gone");

                var again = await JoinAsync(true);
                var back = await JoinAsync(true, Convert.FromHexString(again.Id));
                await again.Client.DisposeAsync();
                await Task.Delay(1000);
                if (listener.Handler.Gone.Contains(again.Id)) throw new Exception("a peer that is back with a new connection was called gone");

                NetworkWatch.RaiseLeaving();   // all clients of this process: who is left to hear it depends on the order, the tracker's list does not
                await UntilAsync(() => clients.All(c => !c.IsConnected), "all sockets closed when the page is left");
                var late = await JoinAsync(true);
                NetworkWatch.Raise();
                await UntilAsync(() => listener.Client.IsConnected && deaf.Client.IsConnected && back.Client.IsConnected, "the page is shown again, and its clients connect at once");
                if (deaf.Handler.Gone.Count != 0) throw new Exception("a client that did not ask was told");
                if (listener.Handler.Gone.Contains(listener.Id)) throw new Exception("a client was told that it is gone itself");
            }
            finally
            {
                foreach (var client in clients) await client.DisposeAsync();
                await app.StopAsync();
            }
        }

        /// <summary>
        /// The tracker passes an offer on only to a peer that is there, so a client that knows how many there are makes no more (at least two). In Safari
        /// five offers took 2.7 s, and the one that was needed waited for the others (iPhone 17, 2027-01-01).
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task TrackerSignaling_MakesNoMoreOffersThanPeers()
        {
            int httpPort = GetFreeTcpPort();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, httpPort));
            var app = builder.Build();
            app.UseWebSockets();
            app.UseRtcSignaling("/announce", new TrackerServerOptions { AnnounceIntervalSeconds = 120 });
            await app.StartAsync();
            var others = new List<TrackerSignalingClient>();
            try
            {
                var room = RoomKey.Random();
                TrackerSignalingClient Client() => new($"ws://127.0.0.1:{httpPort}/announce", RandomNumberGenerator.GetBytes(20));
                async Task<int> AnnounceAsync(TrackerSignalingClient client, string? what, int offers)
                {
                    var answered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Got(RoomKey _, SignalingSwarmStats s) => answered.TrySetResult(s.Complete + s.Incomplete);
                    client.OnSwarmStats += Got;
                    await client.AnnounceAsync(room, new AnnounceOptions { Event = what, NumWant = offers });
                    var peers = await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    client.OnSwarmStats -= Got;
                    return peers;
                }
                var handler = new CountingRoomHandler();
                await using var client = Client();
                client.Subscribe(room, handler);

                await AnnounceAsync(client, "started", 5);
                if (handler.LastCount != 5) throw new Exception($"{handler.LastCount} offers, not 5, before the tracker said how many peers there are");
                await AnnounceAsync(client, null, 5);
                if (handler.LastCount != 2) throw new Exception($"{handler.LastCount} offers, not 2, for an empty room");

                for (int i = 0; i < 4; i++) { others.Add(Client()); await AnnounceAsync(others[i], "started", 0); }
                var peers = await AnnounceAsync(client, null, 5);
                if (peers != 5) throw new Exception($"fixture: the tracker counts {peers} peers, not 5");
                await AnnounceAsync(client, null, 5);
                if (handler.LastCount != 4) throw new Exception($"{handler.LastCount} offers, not 4, for four others");
                await AnnounceAsync(client, null, 3);
                if (handler.LastCount != 3) throw new Exception($"{handler.LastCount} offers, where 3 were wanted");
            }
            finally
            {
                foreach (var other in others) await other.DisposeAsync();
                await app.StopAsync();
            }
        }

        /// <summary>Counting <see cref="ISignalingRoomHandler"/>: tallies CreateOffersAsync calls (one per
        /// announce) so a test can detect periodic re-announces. Produces valid-shaped offers (20-byte id +
        /// non-empty SDP) so the client actually transmits them to the tracker.</summary>
        private sealed class CountingRoomHandler : ISignalingRoomHandler
        {
            private int _createOffersCalls;
            public int CreateOffersCalls => Volatile.Read(ref _createOffersCalls);
            public volatile int LastCount;
            public bool Listens;
            public bool WantsPeerGone => Listens;
            public readonly System.Collections.Concurrent.ConcurrentBag<string> Gone = new();
            public void PeerGone(byte[] remotePeerId) => Gone.Add(Convert.ToHexString(remotePeerId));

            public Task<IReadOnlyList<SignalingOffer>> CreateOffersAsync(int count, CancellationToken ct)
            {
                LastCount = count;
                Interlocked.Increment(ref _createOffersCalls);
                var list = new List<SignalingOffer>(count);
                for (int i = 0; i < count; i++)
                {
                    var id = new byte[20];
                    RandomNumberGenerator.Fill(id);
                    list.Add(new SignalingOffer(id, "v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n"));
                }
                return Task.FromResult<IReadOnlyList<SignalingOffer>>(list);
            }

            public Task<string?> HandleOfferAsync(byte[] remotePeerId, byte[] offerId, string offerSdp, CancellationToken ct)
                => Task.FromResult(Listens ? "v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n" : null);

            public volatile int Answers;
            public Task HandleAnswerAsync(byte[] remotePeerId, byte[] offerId, string answerSdp, CancellationToken ct) { Interlocked.Increment(ref Answers); return Task.CompletedTask; }
        }

        // --- Helpers ---------------------------------------------------------------

        /// <summary>
        /// Build a minimal ASP.NET Core app hosting <see cref="TrackerSignalingServer"/>
        /// on <paramref name="httpPort"/>. Captures the created server instance via
        /// <paramref name="capture"/> so tests can probe its state.
        /// </summary>
        private static Microsoft.AspNetCore.Builder.WebApplication BuildSignalingApp(
            int httpPort,
            IReadOnlyList<string>? allowedOrigins,
            Action<TrackerSignalingServer> capture,
            Func<string, TurnCredentialGrant?>? turnCredentials = null)
        {
            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o =>
            {
                o.Listen(IPAddress.Loopback, httpPort);
            });
            var app = builder.Build();
            app.UseWebSockets();
            var tracker = app.UseRtcSignaling("/announce", new TrackerServerOptions
            {
                AllowedOrigins = allowedOrigins,
                TurnCredentials = turnCredentials,
            });
            capture(tracker);
            return app;
        }

        private static int GetFreeTcpPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }


        private static IHost BuildHost(Action<StunTurnServerOptions> configure)
        {
            return Host.CreateDefaultBuilder()
                .ConfigureLogging(lb => lb.ClearProviders())
                .ConfigureServices(services =>
                {
                    services.AddRtcStunTurn(configure);
                })
                .Build();
        }

        private static int GetFreeUdpPort()
        {
            // Let the kernel pick a free ephemeral port, then immediately release
            // it so the TurnServer can bind. Race window is tiny on loopback.
            using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
        }

        /// <summary>
        /// Send a minimal STUN Binding Request (RFC 5389, unauthenticated) and return
        /// the XOR-MAPPED-ADDRESS from the response, or null on timeout.
        /// </summary>
        private static async Task<IPEndPoint?> SendBindingRequestAsync(IPAddress host, int port, TimeSpan timeout)
        {
            using var udp = new UdpClient(0, AddressFamily.InterNetwork);
            var targetEp = new IPEndPoint(host, port);

            var req = new byte[20];
            req[0] = 0x00; req[1] = 0x01;               // Binding Request
            req[2] = 0x00; req[3] = 0x00;               // length = 0 (no attrs)
            req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42; // magic cookie
            RandomNumberGenerator.Fill(req.AsSpan(8, 12)); // transaction ID

            await udp.SendAsync(req, req.Length, targetEp);

            using var cts = new CancellationTokenSource(timeout);
            try
            {
                var result = await udp.ReceiveAsync(cts.Token);
                return ParseXorMappedAddress(result.Buffer);
            }
            catch (OperationCanceledException) { return null; }
        }

        private static IPEndPoint? ParseXorMappedAddress(byte[] resp)
        {
            if (resp.Length < 20) return null;
            if (resp[0] != 0x01 || resp[1] != 0x01) return null;

            int attrStart = 20;
            int msgLen = (resp[2] << 8) | resp[3];
            int end = Math.Min(attrStart + msgLen, resp.Length);
            int i = attrStart;
            while (i + 4 <= end)
            {
                int attrType = (resp[i] << 8) | resp[i + 1];
                int attrLen = (resp[i + 2] << 8) | resp[i + 3];
                int dataStart = i + 4;
                if (dataStart + attrLen > end) break;

                if (attrType == 0x0020 && attrLen >= 8)
                {
                    int xorPort = ((resp[dataStart + 2] << 8) | resp[dataStart + 3]) ^ 0x2112;
                    int a0 = resp[dataStart + 4] ^ 0x21;
                    int a1 = resp[dataStart + 5] ^ 0x12;
                    int a2 = resp[dataStart + 6] ^ 0xA4;
                    int a3 = resp[dataStart + 7] ^ 0x42;
                    return new IPEndPoint(new IPAddress(new[] { (byte)a0, (byte)a1, (byte)a2, (byte)a3 }), xorPort);
                }

                i = dataStart + ((attrLen + 3) & ~3);
            }
            return null;
        }

        /// <summary>
        /// Full TURN Allocate round-trip (RFC 5766 §6):
        /// 1. Send Allocate request with no auth, expect 401 + REALM + NONCE.
        /// 2. Resend with USERNAME + REALM + NONCE + MESSAGE-INTEGRITY signed with
        ///    <c>MD5(username:realm:password)</c>.
        /// 3. On success, parse XOR-RELAYED-ADDRESS.
        /// Returns the relay endpoint on success, null on any failure path.
        /// </summary>
        private static async Task<IPEndPoint?> DoTurnAllocateAsync(
            IPAddress host, int port, string username, string realm, string password)
        {
            using var udp = new UdpClient(0, AddressFamily.InterNetwork);
            var targetEp = new IPEndPoint(host, port);

            // --- Step 1: unauthenticated Allocate, expect 401 challenge ---
            var initialTxId = new byte[12];
            RandomNumberGenerator.Fill(initialTxId);
            var reqMsg = new STUNMessage(STUNMessageTypesEnum.Allocate);
            reqMsg.Header.TransactionId = initialTxId;
            // REQUESTED-TRANSPORT = UDP (17) - mandatory per RFC 5766 §6.1
            reqMsg.Attributes.Add(new STUNAttribute(
                STUNAttributeTypesEnum.RequestedTransport,
                new byte[] { 17, 0, 0, 0 }));
            var initialBytes = reqMsg.ToByteBuffer(null, false);

            await udp.SendAsync(initialBytes, initialBytes.Length, targetEp);

            using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            byte[] challengeBuf;
            try
            {
                var r = await udp.ReceiveAsync(cts1.Token);
                challengeBuf = r.Buffer;
            }
            catch (OperationCanceledException) { return null; }

            var challenge = STUNMessage.ParseSTUNMessage(challengeBuf, challengeBuf.Length);
            if (challenge == null) return null;
            // Expect 401 Unauthorized with REALM + NONCE.
            var realmAttr = challenge.Attributes.FirstOrDefault(a => a.AttributeType == STUNAttributeTypesEnum.Realm);
            var nonceAttr = challenge.Attributes.FirstOrDefault(a => a.AttributeType == STUNAttributeTypesEnum.Nonce);
            if (realmAttr?.Value == null || nonceAttr?.Value == null) return null;

            // --- Step 2: authenticated Allocate ---
            var authTxId = new byte[12];
            RandomNumberGenerator.Fill(authTxId);
            var authMsg = new STUNMessage(STUNMessageTypesEnum.Allocate);
            authMsg.Header.TransactionId = authTxId;
            authMsg.Attributes.Add(new STUNAttribute(
                STUNAttributeTypesEnum.RequestedTransport,
                new byte[] { 17, 0, 0, 0 }));
            authMsg.Attributes.Add(new STUNAttribute(
                STUNAttributeTypesEnum.Username, Encoding.UTF8.GetBytes(username)));
            authMsg.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Realm, realmAttr.Value));
            authMsg.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Nonce, nonceAttr.Value));

            // MESSAGE-INTEGRITY key = MD5(username:realm:password).
            var key = MD5.HashData(Encoding.UTF8.GetBytes($"{username}:{realm}:{password}"));
            var authBytes = authMsg.ToByteBuffer(key, false);

            await udp.SendAsync(authBytes, authBytes.Length, targetEp);

            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            byte[] finalBuf;
            try
            {
                var r = await udp.ReceiveAsync(cts2.Token);
                finalBuf = r.Buffer;
            }
            catch (OperationCanceledException) { return null; }

            var finalMsg = STUNMessage.ParseSTUNMessage(finalBuf, finalBuf.Length);
            if (finalMsg == null) return null;
            if (finalMsg.Header.MessageType != STUNMessageTypesEnum.AllocateSuccessResponse) return null;

            // Find XOR-RELAYED-ADDRESS (0x0016) and decode.
            foreach (var attr in finalMsg.Attributes)
            {
                if (attr.AttributeType != STUNAttributeTypesEnum.XORRelayedAddress) continue;
                if (attr.Value == null || attr.Value.Length < 8) continue;
                // Family byte[1], port[2..3] XOR cookie, address[4..7] XOR cookie.
                int xorPort = ((attr.Value[2] << 8) | attr.Value[3]) ^ 0x2112;
                int a0 = attr.Value[4] ^ 0x21;
                int a1 = attr.Value[5] ^ 0x12;
                int a2 = attr.Value[6] ^ 0xA4;
                int a3 = attr.Value[7] ^ 0x42;
                return new IPEndPoint(new IPAddress(new[] { (byte)a0, (byte)a1, (byte)a2, (byte)a3 }), xorPort);
            }
            return null;
        }
    }
}

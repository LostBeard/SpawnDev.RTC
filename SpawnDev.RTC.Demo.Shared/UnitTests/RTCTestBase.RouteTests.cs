using SpawnDev.RTC.Signaling;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    /// <summary>
    /// <see cref="IRTCPeerConnection.GetSelectedRouteAsync"/>: whether a connection is direct or goes through TURN, and the
    /// tracker-TURN helpers (<see cref="TrackerSignalingClient.PrepareTurnAsync"/>, <see cref="RTCPeerConnectionConfig.WithTurn"/>).
    /// </summary>
    public abstract partial class RTCTestBase
    {
        private static async Task<(IRTCPeerConnection pc1, IRTCPeerConnection pc2)> ConnectPairAsync(RTCPeerConnectionConfig? config, int timeoutMs)
        {
            var pc1 = RTCPeerConnectionFactory.Create(config);
            var pc2 = RTCPeerConnectionFactory.Create(config);
            pc1.OnIceCandidate += c => { if (c != null) _ = pc2.AddIceCandidate(c); };
            pc2.OnIceCandidate += c => { if (c != null) _ = pc1.AddIceCandidate(c); };
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pc2.OnDataChannel += ch => ch.OnStringMessage += m => received.TrySetResult(m);
            var dc1 = pc1.CreateDataChannel("route");
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dc1.OnOpen += () => open.TrySetResult();
            var offer = await pc1.CreateOffer();
            await pc1.SetLocalDescription(offer);
            await pc2.SetRemoteDescription(offer);
            var answer = await pc2.CreateAnswer();
            await pc2.SetLocalDescription(answer);
            await pc1.SetRemoteDescription(answer);
            if (dc1.ReadyState == "open") open.TrySetResult();
            if (await Task.WhenAny(open.Task, Task.Delay(timeoutMs)) != open.Task)
                throw new Exception($"the data channel did not open within {timeoutMs} ms: pc1 {pc1.ConnectionState}/{pc1.IceConnectionState}, pc2 {pc2.ConnectionState}/{pc2.IceConnectionState}");
            dc1.Send("over-the-route");
            if (await Task.WhenAny(received.Task, Task.Delay(10000)) != received.Task || await received.Task != "over-the-route")
                throw new Exception("the message did not arrive");
            return (pc1, pc2);
        }

        /// <summary>A route is read only once a pair is in use (polled: a browser fills in the selection just after "open").</summary>
        private static async Task<RTCSelectedRoute> WaitForRouteAsync(IRTCPeerConnection pc, string which)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                var route = await pc.GetSelectedRouteAsync();
                if (route != null) return route;
                if (DateTime.UtcNow > until) throw new Exception($"{which}: GetSelectedRouteAsync is still null 10 s after the data channel opened");
                await Task.Delay(100);
            }
        }

        [TestMethod(Timeout = 60000)]
        public async Task Route_LocalPair_IsDirect_AndNullBeforeConnecting()
        {
            using (var fresh = RTCPeerConnectionFactory.Create())
            {
                var none = await fresh.GetSelectedRouteAsync();
                if (none != null) throw new Exception($"a connection that never connected reports a route: {none}");
            }
            var (pc1, pc2) = await ConnectPairAsync(null, 20000);
            try
            {
                foreach (var (pc, name) in new[] { (pc1, "pc1"), (pc2, "pc2") })
                {
                    var route = await WaitForRouteAsync(pc, name);
                    if (route.IsRelayed) throw new Exception($"{name}: a pair with no TURN server reports a relayed route: {route}");
                    var known = new[] { "host", "srflx", "prflx" };
                    if (!known.Contains(route.LocalType) || !known.Contains(route.RemoteType))
                        throw new Exception($"{name}: unexpected candidate types in {route}");
                    if (!route.ToString().StartsWith("direct")) throw new Exception($"{name}: ToString() is '{route}'");
                }
            }
            finally { pc1.Close(); pc2.Close(); pc1.Dispose(); pc2.Dispose(); }
        }

        /// <summary>
        /// The live hub issues TURN credentials to a peer that announced (<see cref="TrackerSignalingClient.PrepareTurnAsync"/>);
        /// a relay-only pair built with <see cref="RTCPeerConnectionConfig.WithTurn"/> connects through its TURN server, and
        /// <see cref="IRTCPeerConnection.GetSelectedRouteAsync"/> reports the route as relayed on both sides.
        /// </summary>
        [TestMethod(Timeout = 90000)]
        public async Task Route_HubTurn_RelayOnlyPair_IsRelayed()
        {
            var peerId = new byte[20];
            System.Security.Cryptography.RandomNumberGenerator.Fill(peerId);
            var tracker = new TrackerSignalingClient("wss://hub.spawndev.com:44365/announce", peerId);
            var room = RoomKey.FromString($"rtc-route-relay-{Guid.NewGuid():N}");
            IRTCPeerConnection? pc1 = null, pc2 = null;
            try
            {
                var creds = await tracker.PrepareTurnAsync(room, TimeSpan.FromSeconds(15));
                if (creds == null) throw new Exception("the hub issued no TURN credentials to a peer that had announced");
                if (tracker.TurnCredentials == null) throw new Exception("TurnCredentials is not set after PrepareTurnAsync returned credentials");

                var baseConfig = new RTCPeerConnectionConfig { IceTransportPolicy = "relay" };
                var config = baseConfig.WithTurn(creds);
                if (baseConfig.IceServers is { Length: > 0 }) throw new Exception("WithTurn changed the config it was called on");
                if (config.IceServers is not { Length: 1 } || config.IceServers[0].Username != creds.Username) throw new Exception("WithTurn did not add the TURN server");
                if (!ReferenceEquals(baseConfig.WithTurn(null), baseConfig)) throw new Exception("WithTurn(null) must return the config unchanged");

                (pc1, pc2) = await ConnectPairAsync(config, 45000);
                foreach (var (pc, name) in new[] { (pc1, "pc1"), (pc2, "pc2") })
                {
                    var route = await WaitForRouteAsync(pc, name);
                    if (!route.IsRelayed || route.LocalType != "relay") throw new Exception($"{name}: a relay-only pair reports {route}");
                }
            }
            finally
            {
                pc1?.Close(); pc2?.Close(); pc1?.Dispose(); pc2?.Dispose();
                try { await tracker.AnnounceAsync(room, new AnnounceOptions { Event = "stopped", NumWant = 0 }); } catch { }
                await tracker.DisposeAsync();
            }
        }
    }
}

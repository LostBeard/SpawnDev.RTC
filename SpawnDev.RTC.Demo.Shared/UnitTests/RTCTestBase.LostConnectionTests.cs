using SpawnDev.RTC.Signaling;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    public abstract partial class RTCTestBase
    {
        /// <summary>A tracker that tells its clients to come back every 30 s, or null where there is none.</summary>
        protected abstract Task<(string Url, IAsyncDisposable? Server)?> StartTrackerAsync();

        /// <summary>
        /// Two peers whose first connection never comes about are connected within seconds. They met again with the tracker's next regular announce only, after 30 s and more
        /// (found 2026-12-31: a chat that took 34 s).
        /// </summary>
        [TestMethod(Timeout = 90000)]
        public async Task<string> RoomHandler_FirstConnectionLost_IsMadeUpForSoon()
        {
            if (await StartTrackerAsync() is not { } tracker) throw new UnsupportedTestException("no tracker here");
            try
            {
                var room = RoomKey.FromString($"rtc-lost-{Guid.NewGuid():N}");
                using var a = new LosesTheFirst(); using var b = new LosesTheFirst();
                await using var clientA = new TrackerSignalingClient(tracker.Url, Id()); await using var clientB = new TrackerSignalingClient(tracker.Url, Id());
                TaskCompletionSource openA = new(TaskCreationOptions.RunContinuationsAsynchronously), openB = new(TaskCreationOptions.RunContinuationsAsynchronously);
                a.OnDataChannel += (c, _) => { c.OnOpen += () => openA.TrySetResult(); if (c.ReadyState == "open") openA.TrySetResult(); };
                b.OnDataChannel += (c, _) => { c.OnOpen += () => openB.TrySetResult(); if (c.ReadyState == "open") openB.TrySetResult(); };
                TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
                clientA.OnSwarmStats += (_, _) => first.TrySetResult();
                clientA.Subscribe(room, a); clientB.Subscribe(room, b);
                await clientA.AnnounceAsync(room, new AnnounceOptions { Event = "started", NumWant = 1 });
                await first.Task.WaitAsync(TimeSpan.FromSeconds(15));
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await clientB.AnnounceAsync(room, new AnnounceOptions { Event = "started", NumWant = 1 });
                try { await Task.WhenAll(openA.Task, openB.Task).WaitAsync(TimeSpan.FromSeconds(60)); }
                catch (TimeoutException) { throw new Exception($"not connected after 60 s (descriptions: {a.Seen} and {b.Seen})"); }
                var took = clock.Elapsed.TotalSeconds;
                if (!a.Lost || !b.Lost) throw new Exception("the first connection was not lost, so this tests nothing");
                if (took > 24) throw new Exception($"connected only after {took:F1} s");
                return $"connected after {took:F1} s, with the first connection lost";
            }
            finally { if (tracker.Server != null) await tracker.Server.DisposeAsync(); }
            static byte[] Id() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(20);
        }

        // Spoils the password in the first description it is given, so that no check of that connection is ever accepted.
        private sealed class LosesTheFirst : RtcPeerConnectionRoomHandler
        {
            public int Seen; public bool Lost;
            private string Spoil(string sdp)
            {
                if (Interlocked.Increment(ref Seen) > 1) return sdp;
                var spoilt = System.Text.RegularExpressions.Regex.Replace(sdp, "a=ice-pwd:[^\r\n]+", "a=ice-pwd:" + new string('x', 24));
                Lost = spoilt != sdp;
                return spoilt;
            }
            public override Task<string?> HandleOfferAsync(byte[] remotePeerId, byte[] offerId, string offerSdp, CancellationToken ct) => base.HandleOfferAsync(remotePeerId, offerId, Spoil(offerSdp), ct);
            public override Task HandleAnswerAsync(byte[] remotePeerId, byte[] offerId, string answerSdp, CancellationToken ct) => base.HandleAnswerAsync(remotePeerId, offerId, Spoil(answerSdp), ct);
        }
    }
}

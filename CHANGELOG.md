# Changelog

## SpawnDev.RTC.Server 2.5.33, not released

- **Fix: the UDP tracker lost requests when many came at once while the processor was busy.**
- **Fix: with every port of `RelayPortRangeStart`-`RelayPortRangeEnd` in use, a client got a relay address outside the range,** which the router does not forward: it reached nobody. Now it is
  refused with 508 Insufficient Capacity, as the standard says, and the server logs a warning. Expired allocations make room at once.

## 2.5.33, not released

- **Faster (Safari, every browser on an iPhone): joining a small room, and coming back after the network was gone.** The client makes no more offers than there are peers in the room, as far as the
  tracker has just said how many. Before it always made five, and in Safari the one that was needed waited up to 2.7 s for the others. iPhone 17, two runs each: connected after joining in 0.9 and 1.0 s (before 2.9 and 3.2 s), and 1.3 and 1.5 s after the phone was online again (before 3.4 and 4.0 s).

- **New: a peer whose page was closed is noticed sooner.** SpawnDev.RTC.Server sees the end of its connection, usually within 0.1 s, and tells
  the peers that want to know: `RtcPeerConnectionRoomHandler.OnPeerGone`, or `ISignalingRoomHandler.WantsPeerGone` and `PeerGone`. It is a hint, a peer can lose the tracker and still be connected.
  Needs the next SpawnDev.RTC.Server; with other trackers nothing changes. A page that is left also closes that connection itself, for Chrome on Android can keep it open for some seconds.

- **The license of SipSorcery is named correctly.** `LICENSE.txt` and the README called it BSD 3-Clause and left out its additional restriction. Nothing has changed in the license.
- **This is meant to be the last release with SipSorcery;** our own MIT code takes its place (`Plans/PLAN-Own-WebRTC.md`). Thank you, Aaron Clauson and all contributors: without your work there would be no SpawnDev.RTC on the
  desktop, and we have learned a lot from it.

## 2.5.32 (2027-01-01)

SpawnDev.RTC.Server stays at 2.5.30.

- **Fix: when the first connection of two peers failed, they met again only with the tracker's next regular announce,** after 30 s with our tracker and up to minutes with others. Now the client
  asks again after about 8, 16 and 30 s, as long as the tracker counts more peers in the room than are connected (`RtcPeerConnectionRoomHandler.AsksAgainSoon`, on by default; own handlers:
  `ISignalingRoomHandler.Missing`). A connection that found no way to the other side in 7 s no longer keeps a new one out.
- **Fix: two peers that came into a room at the same moment could each give up the connection the other one kept,** when their offers crossed and the first connection was established for
  one side and not yet for the other. Both were without a connection then, or what was sent first was lost. Now an offer never replaces a connection both sides have, and an answer, which
  says that the other side has changed, is followed. Works with older versions on the other side too.
- **Fix: the first message could be lost when the offers of two peers crossed within some milliseconds.** One side had the connection open and sent on it while the other one gave it up for its own.
  Measured in Chrome with pairs that start 0 to 35 ms apart: 27 of 784 pairs before, 0 of 848 now.
- **Fix: a connection that failed stayed open until the page or program ended** (`RtcPeerConnectionRoomHandler`), and `Dispose` did not close it either. Now it is closed when it fails, and one
  that is only disconnected at the latest by `Dispose`. SpawnDev.Swarm and SpawnDev.WebTorrent were not affected, they close theirs themselves.

## 2.5.31 (2026-12-31)

SpawnDev.RTC.Server stays at 2.5.30.

- **Fix (Safari, every browser on an iPhone): connections made at the same moment now and then never connected.** Safari loses connections that look for their addresses while many others
  do, as a tracker client's offers did. Two at a time take their turn there now. Other browsers are not affected.
- **Fix (Safari up to 18, iPhone): a peer that left could stay on the other side's list for a while.** Safari loses the goodbye of a connection that is closed in the same moment as
  another one. The data channels are closed first there now, and the connection 100 ms later; `ConnectionState` is "closed" at once, as before.

## 2.5.30 (2026-12-31)

On SpawnDev.SIPSorcery 10.0.27. SpawnDev.RTC.Server 2.5.30 comes with it, unchanged.

- **Fix (desktop): a connection could stay "connected" with data channels that never opened,** when the other side needed more than 2 s to start, as on a PC whose cores are all busy.
  All earlier versions are affected. Browsers never had this limit.

## 2.5.29 (2026-12-31)

On SpawnDev.SIPSorcery 10.0.26. SpawnDev.RTC.Server 2.5.29 comes with it.

- **Fix (SpawnDev.RTC.Server): the STUN server told every client the server's own address instead of the client's.** Devices behind different routers that asked only this
  server could hardly connect directly, so their data went through the relay. All earlier versions are affected. If you run your own server, update it.
  A client in the server's own network is told the public address they share.
- **Fix (SpawnDev.RTC.Server): TCP connections of TURN clients that had vanished stayed open for hours.** One without an allocation is closed after a minute without a message
  (`TurnServerConfig.TcpIdleTimeoutSeconds`), and `Stop` closes them all.
- **Fix: a client that started while its tracker was away never made an offer, not even when the tracker was back.** An announce made while the client was reconnecting was dropped.
  It is remembered now and sent with the reconnect, and TURN credentials that were asked for are asked for again. A room left meanwhile stays left.
- **Fix (desktop): a socket that Windows refuses for a moment no longer costs the connection.** It is asked for again within milliseconds (SIPSorcery `NetServices.CreateBoundSocket`).
- **Fix (desktop): making an offer or an answer no longer blocks threads of the shared pool.** On a busy PC with few cores, connections in one program could keep each other waiting.
  The DTLS handshake has a thread of its own too. And connections made at the same time ask the system for its network adapters once, not each of them two or three times.
- **Fix (browser): two pages in one network now and then never connected.** A page's own address is hidden behind a name that the other browser has to look up. Chrome tries that once, and
  when it failed the connection stayed "new" for good. That happened to connections started 120 s after the name had been announced, when Chrome forgets it. The names are looked up again after
  3, 7 and 13 s while there is no connection, or only one through the relay: it moves to the direct way then (not in Firefox, which stays with the first way that works).
- **Fix (Firefox): the end of its search for addresses was reported by `OnIceCandidate` as an address without content.** It is not reported any more, and `AddIceCandidate` ignores one: Safari threw an exception
  when an app passed it on.
- **Fix (browser): `AddPcmAudioTrack` and `ReceivePcmAudio` failed in Safari and Firefox with "undefined is not a constructor".** Those browsers lack what it takes, and that is what the exception
  (`NotSupportedException`) says now. An app can ask first: `BrowserAudioSender.IsSupported`, `BrowserAudioReceiver.IsSupported`.
- **New: `AnnounceOptions.NumWantNow`** is asked before each regular announce how many offers it should carry.
- **Fix: after a tracker was away for a minute, its clients could stay away for many more.** From the third attempt on they waited 20 s to over 5 min, later up to an hour. Now at most 20 s
  between attempts for the first minutes, 40 s up to a quarter of an hour, then at most 7.5 min; a tracker that never worked is still asked less and less often.
- **Fix (SpawnDev.RTC.Server): a server with connected clients took 30 s to stop.** It closes their connections at once (1001), so an update takes seconds.
- **Fix (SpawnDev.RTC.Server): one TCP connection that failed while it was accepted ended TURN over TCP for everyone** until the server was started again.

## 2.5.28 (2026-12-29)

- **Fix: an iPhone needed 26 or 51 seconds to connect.** Safari does not say that it has gathered all its addresses while one of a TURN server's addresses does not answer,
  and `RtcPeerConnectionRoomHandler` waited 5 seconds for that, for each of five offers in turn. Now it makes all offers at once, and goes on when the addresses it needs
  are there. On an iPhone 16 they were there after 0.16 seconds. The same wait is public for signaling of your own: `IRTCPeerConnection.WaitForCandidatesAsync`.

## 2.5.27 (2026-12-28)

On SpawnDev.SIPSorcery 10.0.25. SpawnDev.RTC.Server 2.5.27 comes with it.

- **Security (desktop): a process could end with a stack overflow while it received.** A TURN server that ended its TCP connection, for example at a restart, was
  enough, and so were many empty UDP packets in a row at an open port. All earlier versions are affected; browsers are not.
- **Fix (SpawnDev.RTC.Server): a browser's connection through the TURN server went silent after exactly nine minutes.** Binding a channel did not renew the permission for the
  peer (RFC 8656 Section 12), and Chrome renews only the channel once it has one. If you run your own server, update it.

## 2.5.26 (2026-12-28)

- **Fix: a phone that was in the background or without a network found nobody for minutes.** Its connection to the tracker was dead but looked open, or the next
  attempt was up to 5 minutes away. `TrackerSignalingClient` now checks the connection when the page is shown again, goes on after the system froze it, or goes online, and on the
  desktop when a network address changes or the computer wakes up: no answer within 5 seconds, and it connects again. `CheckConnection()` does the same when an app knows better.
  On a Galaxy S25 and a Pixel 9, locked or on the home screen for 10 to 150 seconds: back within 5 seconds, 12 times of 12.
- **Fix: after a reconnect to the tracker the first connections failed over the internet,** and a device was alone until the others announced, up to 2 minutes later.
  With tracker-issued TURN credentials the client built its offers before the tracker knew it again, so the TURN server refused it. Now it announces, asks for new
  credentials, and then makes offers.
- **New (SpawnDev.RTC.Server): the tracker also answers BitTorrent clients over HTTP** (`TrackerServerOptions.HttpTracker`, in the ServerApp
  `RTC__HttpTracker__Enabled=true`; off by default): announce with compact IPv4 and IPv6 peers, partial seeds, and scrape. See `Docs/run-a-tracker.md`.
- **New (SpawnDev.RTC.Server): and over UDP** (BEP 15; `app.UseRtcUdpTracker(tracker, 6969)`, in the ServerApp `RTC__UdpTracker__Port=6969`; off by default).
- **Fix (SpawnDev.RTC.Server): a peer that announced in the moment its room was removed as empty could not be found until its next announce.**
- **Security (SpawnDev.RTC.ServerApp): `/stats` no longer shows the keys of the rooms.** Whoever knows a key can join that room, and the page
  is open to everyone. It still counts the peers, seeders and leechers of each room. If you run your own tracker, update it.

## 2.5.25 (2026-12-28)

- **Security (desktop): one malformed acknowledgement from a connected peer could stop a data channel connection for good, with one processor core at full load.**
  Such an acknowledgement is ignored now. Browsers are not affected.
- **Fix (desktop): data channels used only a small part of the line** when acknowledgements came close together, as they do
  over Wi-Fi. SpawnDev.SIPSorcery 10.0.23 -> 10.0.24. Between two connections on one computer 26 -> 37 MB/s. On a simulated line 6 MB take 0.05 s instead of 0.7 s (LAN), 1.5 s
  instead of 69 s (Wi-Fi, 50 ms) and 5.3 s instead of 11 s (10 Mbit/s with a full queue). `X_SctpMaxBurst` is no longer needed.
- **Fix (desktop): a packet lost at the start of a connection held it up for 3 seconds and more**, in the worst of 200 runs 33 s, now 1.7 s.
- **Fix (desktop): no packet is sent again more often than it was lost.** In front of a full line a third of the packets were copies.

## 2.5.24 (2026-12-27)

- **Fix (desktop): a busy connection lost packets.** A send at the wrong moment left two receive loops on one buffer, and from then on one packet was
  written over another. With three threads sending, 800 to 1,600 of 20,000 packets were lost; now none. SpawnDev.SIPSorcery 10.0.22 -> 10.0.23.
- **Fix (desktop): lost data channel packets are sent again after one timeout.** The timeout doubled for every lost chunk instead of once, so four
  lost chunks took 1, 3, 7 and 15 seconds, and a connection could be given up as unresponsive in the meantime.
- **Fix (desktop): the first message of a data channel is no longer lost** when a later one overtakes it.
- **Fix (desktop): a connection whose peer left first ends its send thread.** It kept one for the life of the process.
- SpawnDev.SpawnJS.Cryptography 2.1.2 -> 2.2.3.

## 2.5.23 (2026-12-25)

- **`RtcPeerConnectionRoomHandler` closes the connections of offers that nobody answers**, after `OfferLifetime` (50 s, as long as the tracker client
  accepts an answer). They stayed open until the handler was disposed, up to five with every announce, so an app that stays in a room for hours
  collected hundreds. Chrome allows about 500 for a page and then refuses new ones. An offer or answer that cannot be used leaves none behind either.
- `OnPeerConnectionDropped` says when the handler has closed a connection that serves no peer.
- `OnPeerDataChannel` is `OnDataChannel` with the connection the channel belongs to. When the offers of two peers cross, a peer has two for a moment.
- **Fix (desktop): `SignalingState` follows the standard**, as in a browser: a new connection is `stable` (it said `closed`), a closed one `closed` (it kept
  its last state), and `have_local_offer` is `have-local-offer`. Two things did not work because of it: `SetLocalDescription()` without a description
  did nothing on a new connection, and `PerfectNegotiator` with `polite: false` ignored the first offer it got.

## 2.5.22 (2026-12-25)

SpawnDev.RTC.Server stays at 2.5.21.

- **Fix (desktop): only cameras that give NV12 could send video.** `MultiMediaVideoSource` was documented to convert other formats and
  refused them instead. It takes BGRA, I420, YUY2, UYVY and RGB24 now. BGRA is what `MediaDevices.GetDisplayMedia` of SpawnDev.MultiMedia
  gives, so a screen or a window can be shared from a desktop app; one of an odd size loses its last column or row.
- SpawnDev.MultiMedia 2.6.2 -> 2.7.1: received desktop video no longer has unwritten lines at the bottom (640x360 arrived as 640x368), a
  camera gives the size, rate and format that are asked for, capturing the screen works, and a camera that gives RGB24 has red and blue in
  place.

## 2.5.21 (2026-12-24)

SpawnDev.RTC.Server 2.5.21 ships alongside.

- **A published Blazor WebAssembly app no longer carries the desktop implementation** (Worf). SIPSorcery, BouncyCastle and what they use were
  kept whole by the trimmer although a browser never runs them, two sample media files in SIPSorcery included. The package now brings
  the MSBuild settings that let the trimmer drop them; nothing to do in the app. The library's own classes stay whole, and the tracker messages
  no longer need reflection. Desktop and server apps are not touched.
  `<SpawnDevRTCTrimDesktop>false</SpawnDevRTCTrimDesktop>` switches it off.
- **Fix (browser): a page could not connect to anyone after it had made 500 connections, closed ones included.** The events of a
  connection were never released, each kept its closed connection in memory until .NET's garbage collector happened to run, and Chrome
  refuses the 501st with "Cannot create so many PeerConnections". A WebTorrent page makes five for every announce to every tracker.
  Data channel messages were kept the same way.
- Fix (client): a `TrackerSignalingClient` disposed while its socket was still connecting came back to life and stayed connected.
  On desktop the connect itself went on, without a time limit.
- Fix (server): a peer that had reconnected was taken out of its rooms when its old socket ended, and nobody found it until its next
  announce (up to 2 minutes). Needs a new deploy of the tracker.
- SpawnDev.SpawnJS 3.0.14 -> 3.0.22.

## 2.5.20 (2026-12-16)

- Fix (desktop): **one lost packet from a browser could stall the connection for seconds to minutes** when the browser sends many
  small messages, such as a torrent downloader's block requests. The desktop's SCTP receiver discarded nearly everything that came
  after the lost packet. SpawnDev.SIPSorcery 10.0.22, see its changelog.
- Test harness: the ServerApp smoke test refuses to run against a leftover ServerApp.

## 2.5.19 (2026-12-16)

SpawnDev.RTC.Server 2.5.19 ships alongside.

- Fix (server): **a tracker with an announce interval over 60 s cut off its own live peers.** `TrackerServerOptions.PeerTimeoutSeconds`
  was a fixed 60 (documented as "2x the interval"), and eviction aborts the peer's socket. hub.spawndev.com asks for an announce
  every 120 s, so whenever anyone announced, every peer in that room quiet for over 60 s was dropped: a seeder lost its socket the
  second a downloader joined, and the downloader found nobody. The default is now twice the interval, whatever it is. Test
  `Tracker_QuietPeerWithinTheInterval_KeepsItsSocketAndGetsTheOffer`.
- Fix (client): **a dropped tracker socket took 20 s to 5.5 min to come back** (the JS bittorrent-tracker backoff, from the first
  attempt), and until then no new peer could find this one. The first attempt now comes after 1-5 s, the second after 10-20 s,
  then the old backoff. A tracker that accepts and drops within 30 s does not reset the count. Test
  `TrackerSignalingClient_DroppedSocket_ReconnectsWithinSeconds`.
- PlaywrightMultiTest: a browser lane that does not start now fails the run (it reported Passed with no browser test in it).

## 2.5.18 (2026-12-14)

SpawnDev.RTC.Server 2.5.18 ships alongside (no server change). On SpawnDev.SIPSorcery 10.0.21.

- Fix (performance): **desktop `OnBufferedAmountLow` was emulated by polling `bufferedAmount` every 20 ms.** A sender that waits on
  it (SpawnDev.WebTorrent's `RtcPeer.Send`, 64 KB threshold) sat up to a poll interval with an empty SCTP queue: a desktop seeder
  moved 1.4-2.8 MB/s to Chrome on one machine. The fork now raises `onbufferedamountlow` from the SCTP send loop and
  `DesktopRTCDataChannel` subscribes to it: 17.5-23.1 MB/s on the same 128 MB transfer. `bufferedAmount` is O(1) (a running count;
  it was a LINQ sum over the send queue). Test `DataChannel_BufferedAmountLowBackpressure_64KB_KeepsThroughput` (16 MB at a 64 KB
  threshold, event only, at least 8 MB/s, `BufferedAmount` 0 once drained); red-checked against the poller (did not finish in 2 min).

## 2.5.17 (2026-12-14)

SpawnDev.RTC.Server 2.5.17 ships alongside (no server change).

- Added: **`IRTCPeerConnection.GetSelectedRouteAsync()`** returns the ICE candidate pair in use as an `RTCSelectedRoute`
  (local and remote candidate type, protocol, addresses), or null before one is selected. `IsRelayed` says whether the data goes
  through a TURN server. Browser: the transport's selected candidate pair stats (Firefox: the pair's `selected` flag). Desktop:
  the fork's nominated pair, since SipSorcery's stats have no candidate pairs.
- Added: **`TrackerSignalingClient.PrepareTurnAsync(room)`**: announce without asking for offers, then request TURN credentials
  that stay fresh, in the order a tracker-gated TURN server needs. Returns null (with a warning) when the tracker issues none.
- Added: **`RTCPeerConnectionConfig.WithTurn(credentials)`**: a copy with the tracker's TURN server added, the original unchanged
  (for `RtcPeerConnectionRoomHandler.ConfigProvider`). Same behaviour as SpawnDev.Swarm's `TrackerTurn`, now in RTC for everyone.
- Tests: `Route_LocalPair_IsDirect_AndNullBeforeConnecting`, `Route_HubTurn_RelayOnlyPair_IsRelayed` (live hub TURN, browser and
  desktop).
- Demo chat room: the hub tracker by default, with its TURN relay; each peer shows whether it is connected directly or relayed.
  Fixed: the local and remote video and the chat scroll looked up elements whose ids were never bound (`id="_localVideoRef"`
  instead of `id="@_localVideoRef"`), so the camera never showed.

## 2.5.16 (2026-12-13)

SpawnDev.RTC.Server 2.5.16 ships alongside (no server change); still on SpawnDev.SIPSorcery 10.0.20.

- Security: `Microsoft.AspNetCore.Components.Web` 10.0.2 -> 10.0.16. Through Components.Forms it brought
  `Microsoft.Extensions.Validation` 10.0.2, which is affected by CVE-2026-136568 / GHSA-rqwp-67g9-2w53 (ASP.NET Core denial
  of service, `>= 10.0.0 < 10.0.16`), so every consumer's restore warned NU1903. Every path now resolves 10.0.16.
- `SpawnDev.MultiMedia` 2.5.0 -> 2.6.2 (also on Components.Web 10.0.16; the old one carried the same vulnerable path) and
  `SpawnDev.SpawnJS` 3.0.7 -> 3.0.14 (the version MultiMedia 2.6.2 requires).
- Demo: `Microsoft.AspNetCore.Components.WebAssembly` (+ DevServer) 10.0.2 -> 10.0.16.

## 2.5.15 (2026-12-09)

SpawnDev.RTC.Server 2.5.15 ships alongside (no server change); still on SpawnDev.SIPSorcery 10.0.20.

- Fix: `TrackerSignalingClient` - a regular announce still building its offers when its room was LEFT (a "stopped" announce,
  which builds no offers and goes out at once, then `Unsubscribe`) was sent afterwards and put the peer back into the room it
  left. A pooled socket stays open, so the tracker kept the ghost until it timed out, and other peers kept sending it offers.
  The announce is now dropped when, after its offers are built, the room is no longer subscribed or its newest announce is
  "stopped". Not new in 2.5.14; found in the SpawnDev.WebTorrent 4.2.14 gate (a removed seeder reappeared: 3 peers where 2
  were). Test `RtcSignalingClient_SlowOffers_AfterStoppedAndUnsubscribe_DoNotRejoin` (desktop lane).

## 2.5.14 (2026-12-09)

SpawnDev.RTC.Server 2.5.14 ships alongside (no server change); still on SpawnDev.SIPSorcery 10.0.20.

- Fix: `TrackerSignalingClient` - a regular announce builds its WebRTC offers before it sends (ICE gathering, often hundreds
  of ms). An announce made meanwhile ("completed", left=0, builds no offers) reached the tracker first, and the slow one then
  landed with the OLDER stats. With 2.5.13's per-announce seeder state (BEP 21) a finished download went back to being a
  leecher until the next interval. The slow announce now sends the newest uploaded / downloaded / left, keeps its own
  "started", and takes paused / not-paused from the newest state. Found in the SpawnDev.WebTorrent 4.2.14 gate
  (`Downloader_IsASeederOnTheTracker_AfterItCompletes`: 1 seeder of 2). Test
  `Bep21_RtcSignalingClient_SlowOffers_SendTheNewestStats` (desktop lane).

## 2.5.13 (2026-12-09)

SpawnDev.RTC.Server 2.5.13 ships alongside; still on SpawnDev.SIPSorcery 10.0.20.

- BEP 21 partial seeds in the tracker (PR #1, contributed by jasminsehic): `event=paused` registers an incomplete, upload-only
  peer that stays in the swarm and keeps receiving relayed offers. Seeder state is per peer per room and no longer sticky
  (a peer announcing `left>0` after seeding counts as incomplete again). Announce responses add `downloaders` (incomplete
  peers minus partial seeds); `SignalingRoomInfo` adds `DownloaderCount` / `PartialSeedCount`.
  - Goes beyond the JS bittorrent-tracker reference, which treats `paused` as an update, keeps `complete` sticky and sends
    no `downloaders`. Clients that ignore unknown fields are unaffected.
- `TrackerSignalingClient` keeps `event=paused` on its periodic re-announces; `SignalingSwarmStats.Downloaders` (null when
  the tracker does not send it).
- Tests: `DesktopTrackerBep21Tests` (5, desktop lane, real Kestrel tracker + WebSockets), red-checked on both the tracker
  and the client halves.
- PlaywrightMultiTest: `PMT_SKIP_BROWSER=1` skips the browser lane (no WASM publish, no Chrome) for desktop-only scoped runs.

## 2.5.12 (2026-12-01)

SpawnDev.RTC.Server 2.5.12 ships alongside (no server change); SpawnDev.SIPSorcery 10.0.20.

- Fix: an intermittent desktop ICE failure (a 20 s "data channels did not open" between two desktop peers, roughly 1 in 5
  full SpawnDev.Swarm gates).
  - The responder answered a check from a remote candidate it already knew, but whose checklist entry was not made yet, with a
    binding error. The requester then failed its only pair and stopped checking.
  - Now that check gets the entry made and a success response.
  - Found with 2.5.11's ICE diagnostics. Test `IceResponder_RequestFromKnownCandidateBeforeItsEntry_GetsSuccess` is
    red-checked.

## 2.5.11 (2026-12-01)

SpawnDev.RTC.Server 2.5.11 ships alongside (no server change); SpawnDev.SIPSorcery 10.0.19.

- Desktop `GetIceDiagnostics()` now includes counters that never reset: the controlling side, the check timer's ticks and last
  tick, and per pair the total checks sent, the last success and the last nominating check. For SpawnDev.Swarm PLAN item 2a,
  an intermittent ICE failure whose "sent 1 / sent 0" could not tell a stalled check timer from a succeeded check. Test
  `PeerConnection_IceDiagnostics_DescribeCandidatesAndPairs` requires them (red-checked).
- Fix: after a reconnect, a client that asked for tracker-issued TURN credentials with `keepFresh` asks again at once. A
  restarted tracker may hold a new secret (a rotation usually lands with a restart), so the credentials it held are already
  refused. Before, it kept them until its scheduled refresh at 3/4 of the lifetime (18 h on the hub). Test
  `TrackerIssuedTurnCredentials_Reconnect_ReissuedUnderTheNewSecret` (red-checked: without the re-request it keeps the
  old-secret credentials).
- Package release notes are one line now; the detail lives here.

## 2.5.10 (2026-12-01)

SpawnDev.RTC.Server 2.5.10 and SpawnDev.SIPSorcery 10.0.18 ship alongside. **Security: redeploy any server running the TURN server.**

- **The TURN server no longer stops for everyone after one bad event.** Before, one of these ended its UDP receive loop, and
  from then on nobody could allocate until a restart:
  - a single malformed datagram, which needs no credentials (an XOR-PEER-ADDRESS claiming IPv6 with no address bytes threw
    while parsing);
  - on Windows, a client that went away (the ICMP "port unreachable" surfaces as `ConnectionReset` on the shared socket).
  Found through SpawnDev.Swarm's tracker-TURN tests: after Chrome closed its connections, desktop peers got no relay
  candidates at all. Each datagram is now processed under its own catch, transient UDP errors are skipped on the server and
  relay sockets, and Windows connection-reset reporting is off.
  - Tests: `TurnServer_KeepsServing_AfterAMalformedDatagram` (red with the catch rethrowing) and
    `TurnServer_KeepsServing_AfterAClientGoesAway` (red on 2.5.9).
- `RTCPeerConnectionConfig.Clone()`: a shallow copy of every setting, without reflection, so it works in trimmed browser
  builds. Swarm's tracker TURN builds each connection's config from it. Test `PeerConnectionConfig_Clone_CopiesAndIsIndependent`
  (both lanes).

## 2.5.9 (2026-12-01)

SpawnDev.RTC.Server 2.5.9 ships alongside (no server change); SpawnDev.SIPSorcery 10.0.17 (unchanged). For Swarm's tracker TURN
(Lore, SpawnGen).

- **Desktop `LocalDescription` includes gathered candidates.** SIPSorcery's local SDP is the one built at CreateOffer or
  CreateAnswer. Candidates gathered afterwards (server-reflexive, TURN relay) only reached the app as `OnIceCandidate` events.
  A browser's `localDescription` includes every candidate gathered so far, and non-trickle signaling depends on that: a
  WebTorrent tracker carries one full SDP, which `RtcPeerConnectionRoomHandler` reads once gathering completes. So a desktop
  peer never advertised its relay candidate through a tracker, and TURN could not help it there. Each gathered candidate not
  already present (same protocol, address, port and type) is now added to its media section.
- `RtcPeerConnectionRoomHandler.ConfigProvider`: supplies the config for EACH new peer connection (falls back to `Config`), for
  settings that change over time such as a tracker's refreshing TURN credentials.
- Tests: `Desktop_LocalDescription_IncludesGatheredRelayCandidates` (host and relay, each once) and
  `RoomHandler_ConfigProvider_UsedForEachNewConnection` (asked once per connection; each offer carries the provider's relay
  candidate, on an unreachable relay address so only the provider's server could have produced it). Red-checked: without the
  gathered candidates both fail; with the provider ignored the provider test fails.

## 2.5.8 (2026-12-01)

SpawnDev.RTC.Server 2.5.8 and SpawnDev.SIPSorcery 10.0.17 ship alongside. Found live on the hub by Geordi.

- **TURN: relay-to-relay on one server works behind a NAT.** Two peers that both need TURN each allocate on the same server.
  Their data to each other is addressed to the server's relayed address, the hub's public IP. The server sent it there, and
  the hub's router does not hairpin UDP, so it was lost. ICE then failed with "sent 32, no check from the remote yet" on both
  sides. The server now delivers data between its own allocations internally, keeping permissions and channel bindings.
  - Tests: `TurnRelay_E2E_TwoAllocationsOnSameServer_ReachEachOther` covers Send indication to Data indication, Send indication
    to ChannelData, and ChannelData to ChannelData. `TurnRelay_E2E_RelayOnlyPeers_SameServer_DataChannelOpens` covers two
    desktop peers with iceTransportPolicy "relay". Both use relay address 203.0.113.1 (TEST-NET-3), which this machine cannot
    reach, so only internal delivery can work. Red-checked: without internal delivery both fail, the desktop test with the hub's
    exact diagnostic; without it on the ChannelData path, the raw test fails at its ChannelData step.

## 2.5.7 (2026-12-01)

SpawnDev.RTC.Server 2.5.7 ships alongside (no server change); SpawnDev.SIPSorcery 10.0.16 (unchanged). Fixes in
`TrackerSignalingClient`, reported by Geordi from SpawnDev.WebTorrent's tests.

- `RequestTurnCredentialsAsync` on a socket that is still connecting threw "The tracker socket is not connected.", while
  `AnnounceAsync` in the same state queues the announce. So the documented flow (create, announce, request) failed on every new
  client. It now waits for the socket within its timeout. It is sent only after the announces owed to the tracker, so the
  tracker never answers "announce first". The keepFresh refresh waits out a reconnect instead of reporting a failure.
- **Re-announce on reconnect.** After a reconnect the client sent nothing until the next announce interval, so the tracker could
  not pair the peer and a tracker-gated TURN server refused its credentials. It now re-announces every room as soon as it
  reconnects, as the JS bittorrent-tracker client does.
- Sends are serialized. `ClientWebSocket` allows one `SendAsync` at a time, and the periodic re-announce sends several in
  parallel. Not covered by a test: the collision is a timing race that cannot be triggered on demand.
- An announce made just as the connect completed could be queued after the queue was drained, and then it was never sent.
  It now checks the connected state under the queue lock. Not covered by a test, for the same reason.
- Tests: `TrackerIssuedTurnCredentials_FreshClient_AnnounceThenRequestWithoutWaiting` and
  `TrackerIssuedTurnCredentials_Reconnect_ReannouncesAndRequestWaits` (a real tracker restarted under the client). Red-checked:
  the old throw fails both tests; without the re-announce, the reconnect test fails with the tracker's own refusal.

## 2.5.6 (2026-12-01)

SpawnDev.RTC.Server 2.5.6 and SpawnDev.SIPSorcery 10.0.16 ship alongside. Security fix found by Geordi.

- **TURN: requests on an existing allocation are authenticated.** Before, only Allocate checked credentials. Refresh,
  CreatePermission and ChannelBind succeeded unsigned, and Refresh took any LIFETIME. So "the tracker gate closes when a peer
  leaves" held for new allocations only, and a peer that allocated once could keep its relay forever. Now these requests get
  401 when integrity is missing, the key does not resolve (expired, or `TrackerGatedResolver` refusing a peer that left) or
  the integrity fails, and 441 when the username is not the allocation's. `TurnServerConfig.MaxLifetimeSeconds` (default 3600)
  caps a Refresh. SIPSorcery's own TURN client and browsers already sign these requests.
  - Test `TrackerGated_E2E_RefreshPermissionChannelBindAreAuthenticatedAndLifetimeCapped`. Red-checked three ways: the 10.0.15
    TurnServer, the cap removed, the username check removed.

## 2.5.5 (2026-12-01)

SpawnDev.RTC.Server 2.5.5 ships alongside; SpawnDev.SIPSorcery 10.0.15 (unchanged). Additive.

- **The tracker issues TURN credentials** (for the hub: SpawnGen and SpawnWear had no TURN because nothing minted the short-lived
  credentials its tracker-gated TURN server expects; design by Tuvok, Lore and Geordi).
  - Server: `TrackerServerOptions.TurnCredentials` (an issuer; null = not offered). A peer sends `{"action":"turn_credentials"}`
    on its OWN announce WebSocket and gets `{action, urls, username, credential, ttl}` for that socket's announced peer id only:
    holding the socket is the proof of identity, so no HTTP endpoint keyed by a (public) peer id is needed. Not announced, or
    not offered: a `failure reason`. `EphemeralTurnCredentials.Issuer(secret, urls, lifetime)` builds the issuer.
  - `EphemeralTurnCredentials.UserIdForPeer`: the username's userId is the peer id in hex, because a raw 20-byte peer id may
    hold ':' or non-ASCII bytes. `TrackerGatedResolver` accepts the hex form as well as the raw one.
  - Client: `TrackerSignalingClient.RequestTurnCredentialsAsync(keepFresh)`, `OnTurnCredentials`, `TurnCredentials`
    (`TrackerTurnCredentials`). With keepFresh it asks again at 3/4 of each lifetime.
  - Test `TrackerIssuedTurnCredentials_E2E_RequestAllocateRefreshAndGate` (a real tracker, a real tracker-gated TURN server and
    the real client, with a peer id holding ':' and a non-ASCII byte): refused before announcing, allocates while announced,
    refreshed before expiry, refused after the client leaves. Red-checked: the resolver without the hex form refuses the
    credentials; without refresh no second set arrives.

## 2.5.4 (2026-12-01)

On SpawnDev.SIPSorcery 10.0.15. SpawnDev.RTC.Server 2.5.4 ships alongside.

- **Desktop: `Send` on a data channel that is not open now throws** (`InvalidOperationException`, message starting
  "InvalidStateError"), as the browser's `send()` does. SIPSorcery logged a warning and DROPPED the message, so a send on a
  still-connecting channel was lost silently on desktop only. Found from RTC's own `Signaling.Embedded_TwoPeers`, which sent 500 ms
  after getting its channel: on a slower night it failed 3 of 10 (on the committed code too), because the channel took longer than
  500 ms to open. The test (and the XPlat one) now send on open: 10 of 10. A caller that sent before open now gets an exception
  instead of a lost message (SpawnDev.Swarm already checks `ReadyState == "open"` before every send). Test
  `DataChannel_SendBeforeOpen_Throws` (both lanes), red when the check is removed.

- `DesktopRTCPeerConnection.GetIceDiagnostics()` (fork: `RtpIceChannel.GetDiagnostics()`): the ICE state, the local and remote
  candidates, and every candidate pair with its state, the checks this side sent, and whether the remote side has sent a check on it. For
  explaining a connection whose ICE failed (SpawnDev.Swarm PLAN item 2a: in-process links failing ICE on both sides, only under
  load). A connected pair on GATEGAMER reads: `ice connected, checklist Completed, local [host/udp 192.168.1.166:53064], remote
  [host/udp 192.168.1.166:53066, ...], pairs [host/udp :::53064 -> host/udp 192.168.1.166:53066 Succeeded sent 1 nominated, remote
  checked it 0.3s ago, first check 0.3s ago]`.
- Tests: `PeerConnection_IceDiagnostics_DescribeCandidatesAndPairs` (red when the diagnostics are empty);
  `PeerConnection_Close_ReleasesUdpSocketsAtOnce` and `PeerConnection_ManyCycles_NoUdpEndpointsLeftBehind` (guards from Data's
  WSAENOBUFS report: closing releases both UDP sockets at once; red when the channel is not closed).

## 2.5.3 (2026-11-30)

On SpawnDev.SIPSorcery 10.0.14. SpawnDev.RTC.Server 2.5.3 ships alongside.

- **Desktop data channels: no more ~30 ms stall per packet.** The fork's `DtlsSrtpTransport.Receive` polled. Whenever its queue was
  empty it called `Thread.Sleep(25)` (25-31 ms on Windows) before looking again, so a packet on an idle or drained connection waited up
  to ~30 ms before SCTP saw it. That held every desktop data channel to a few hundred KB/s once its window drained, and added the delay
  to every small message. It now blocks on a semaphore released per datagram. Measured on GATEGAMER (desktop, in process):
  - idle 16-byte ping-pong: median 59 ms (p90 73 ms) -> under 10 ms;
  - bulk throughput at DEFAULT settings: 0.23 -> 6.6 MB/s;
  - with `X_SctpMaxBurst` 512 / `X_SctpBurstPeriodMilliseconds` 1: 12.4 -> 16.8 MB/s.

  Found from SpawnDev.Swarm's `Bench_BulkThroughput`, after Lore's report that a 32 MB transfer took about 6 minutes.
- Tests, all red-checked:
  - `DataChannel_IdleConnection_PingPongLatencyLow` (median under 10 ms; 59 ms without the fix);
  - `DataChannel_DefaultSettings_BulkThroughputAtLeast2MBps` (0.24 MB/s without the fix);
  - `DataChannel_SctpCongestionWindow_GrowsUnderLoad` (desktop: the SCTP window must grow past 10x its initial 4380 bytes; red
    when it never grows).

## 2.5.2 (2026-11-29)

On SpawnDev.SIPSorcery 10.0.13. SpawnDev.RTC.Server 2.5.2 ships alongside. (2.5.1 was never published to nuget.org: built
against the fork with its new assembly version 10.0.12.0, it failed to load the published SIPSorcery 10.0.12 package, whose assembly
reports 10.0.10.0. SpawnDev.Swarm's package-level gate caught it; 2.5.1 was withdrawn from the local feed.) Gate on GATEGAMER: 354 passed, 0 failed, 3 skipped of 357.

### Fixed
- **A tracker re-announce no longer replaces an ESTABLISHED connection.** `RtcPeerConnectionRoomHandler` applied its glare
  tie-break (lowest offer id wins) even when the incumbent connection for a remote was already connected, so every periodic
  re-announce carrying a fresh offer from that remote had ~50% odds of closing the healthy connection and replacing it. A live
  link died about every re-announce interval (SpawnDev.Swarm saw sessions close at 27 s and 64 s with a 30 s interval). A
  connected incumbent now always wins; the tie-break still decides between connections that are both being set up. Test:
  `Signaling.ReAnnounce_KeepsEstablishedConnection` (12 re-announces; red check with the fix reverted closes the connection).

## 2.5.0 (2026-11-29)

On SpawnDev.SIPSorcery 10.0.12. SpawnDev.RTC.Server 2.5.0 ships alongside. Gate on GATEGAMER: 353 passed, 0 failed, 3 skipped of 356 (161 browser, 157 desktop, 28 TURN auth).

### Fixed
- **Desktop: closing a peer connection now closes the remote's data channels at once.** Before, the remote's channels stayed
  `open` and sends went nowhere until ICE failed about 20 s later (found by Data through SpawnDev.Swarm). Three defects in
  the SIPSorcery fork (10.0.12-local.2): `SctpAssociation.Abort` marked itself aborted before sending, so no ABORT ever left, and
  its T bit was inverted; `RTCPeerConnection.Close` tore down DTLS before sending SHUTDOWN; and a received ABORT, SHUTDOWN or DTLS
  close_notify never closed the channels. Now `Close` sends ABORT first and all three signals close every channel. Tests:
  `RemoteClose_OffererCloses_AnswererChannelCloses` and `RemoteClose_AnswererCloses_OffererChannelCloses`, both platforms.
- `Signaling.Live_OpenWebTorrent` sent after a fixed 500 ms delay, sometimes into a channel that was not open yet; it now sends on open.

### Added
- **`TrackerSignalingClient(announceUrl, peerId, configureSocket)`**: sets the tracker WebSocket's `ClientWebSocketOptions` before
  every connect, reconnects included. Desktop use: pin a self-hosted tracker's self-signed certificate
  (`RemoteCertificateValidationCallback`), or add headers or a proxy. Before, the socket was opened in the constructor with default
  options, so a tracker on a certificate the machine does not trust could not be reached at all.
- **`IRTCPeerConnection.GetDtlsFingerprintsAsync()`**: the local and remote DTLS certificate fingerprints the DTLS layer verified
  for this connection (`RTCDtlsFingerprints`, canonical form: lower-case algorithm, lower-case hex, no colons), or null before
  the handshake completes. The remote value is the certificate the peer actually presented, never the SDP's, and renegotiation does
  not change it. Desktop: the SIPSorcery fork's new `VerifiedRemoteDtlsFingerprint`, captured when its handshake check passes.
  Browser: the DTLS transport's certificate stats. This is what SpawnDev.Swarm's channel-bound handshake signs. Four tests on both
  platforms (null before the handshake; crossed between the peers and equal to each SDP; a tampered SDP fingerprint fails the
  connection; renegotiation with a different fingerprint does not change what is reported), each red-checked.

### Fixed (test harness)
- **A browser lane that could not start vanished from the run.** On a PC that does not trust `assets/testcert.pfx` (GATEGAMER), Chrome
  refused the page (`ERR_CERT_AUTHORITY_INVALID`), the runner only logged it, and the gate reported 190 passed / 2 failed of 195 with
  all ~160 browser tests missing. A lane init failure is now a failed `Init <project>` test (red-checked), and the runner pins the test
  certificate itself: Chrome by its public key (`--ignore-certificate-errors-spki-list`), desktop signaling clients by its SHA-256.
  No machine needs to trust it. Note: `testcert.pfx` expires 2027-01-13.
- **Browser-lane results could not fail.** PlaywrightMultiTest read a row's result by waiting for the Run button to be enabled
  again, which it still was right after the click, so the row was read before the test ran. It now waits for `test-state-done`
  and needs `test-success` for a pass (as the ML / ILGPU runners do). Measured: a browser test that unconditionally threw was reported
  as passing. **Browser-lane results from earlier runs of this harness, including the 2.4.0 gate, prove nothing.**
- **The browser ran stale assemblies.** The persistent profile's HTTP cache booted `dotnet.js` and assemblies from an earlier publish.
  The runner now clears the profile's `Cache` / `Code Cache` before launch, and the test server sends `Cache-Control: no-store`.
- **`PMT_FILTER`** is a comma-separated substring list (was exact-match only, and the Signaling / ServerApp tests ignored it), and a
  filter that selects nothing fails the run. The browser is installed Chrome (`PMT_BROWSER_CHANNEL` overrides, `bundled` for
  Playwright's Chromium), which has a hardware WebGPU adapter.

## SpawnDev.RTC 2.4.0 + SpawnDev.RTC.Server 2.4.0 (2026-11-03)

### Added
- **`IRTCVideoReceiver`**: decoded pictures from a received video track (desktop: H.264 decoded by the Media Foundation H.264 decoder
  through SpawnDev.MultiMedia 2.5.0), with a loopback test.
- **`RTCPeerConnectionConfig.X_SctpMaxBurst` / `X_SctpBurstPeriodMilliseconds`** (desktop). SCTP sends at most MaxBurst (4) chunks per
  burst, so a data channel moved ~170 KB/s to a Reachy Mini on a LAN where TCP moved 6.6 MB/s; MaxBurst 32 + 10 ms moved 400 KB in
  350 ms instead of 2.3 s. Defaults unchanged; the test checks both roles of the association and that an unconfigured connection keeps
  the RFC defaults.

### Fixed
- **Desktop: audio sent before negotiation used the local payload type.** A source that starts sending at once (continuous silence)
  pinned Opus 111 before the remote description arrived, and a peer that negotiated its own type (a Reachy Mini offers Opus as 100)
  dropped every packet. Real two-peer test (offer rewritten to PT 100, answerer streaming from before the SDP exchange): red without
  the SIPSorcery fix, green with it.

### Dependencies
- SpawnDev.SIPSorcery 10.0.10 -> 10.0.11, SpawnDev.MultiMedia 2.4.0 -> 2.5.0, SpawnDev.SpawnJS 3.0.0 -> 3.0.7,
  SpawnDev.SpawnJS.Cryptography 2.1.0 -> 2.1.2. SpawnDev.RTC.Server: no code change, released on RTC 2.4.0.

## SpawnDev.RTC 2.3.1 (2026-10-06)

Desktop data channels survive packet loss with partial-reliability peers.

### Fixed
- **Desktop: an association stalled when the peer abandoned unreliable chunks.** A peer sending on a partially reliable
  channel (`maxRetransmits: 0`, e.g. a video channel) skips lost chunks with SCTP FORWARD TSN (RFC 3758); the desktop
  stack ignored it, waited forever for the skipped TSNs, and the session died. SpawnDev.SIPSorcery 10.0.10 handles
  FORWARD TSN on the receive side, advertises Forward-TSN-Supported in INIT, and parses short INITs correctly. Found
  with MiniRover (an ESP32 car streaming camera frames over an unreliable channel): sessions now hold at 5% and 15%
  injected loss.

### Tests
- SIPSorcery unit tests 594 pass / 0 fail (net8.0 and net10.0), incl. 7 new FORWARD TSN tests.
  PlaywrightMultiTest 335 pass / 0 fail / 3 skip (the same 3 as 2.3.0).


## SpawnDev.RTC 2.3.0 + SpawnDev.RTC.Server 2.3.0 (2026-10-01)

Dependency update to the SpawnJS 3 line, plus two event fixes found clearing the library's warnings.

### Fixed
- **Browser `IRTCMediaStreamTrack.OnUnmute` never fired.** `BrowserRTCMediaStreamTrack` wired `ended` and `mute` but
  not `unmute`. A received track starts muted and unmutes when RTP arrives, so a caller waiting for media never heard it.
- **Desktop `IRTCPeerConnection.OnIceCandidateError` never fired.** SipSorcery raises `onicecandidateerror` for a remote
  candidate it rejects (empty, wildcard address, bad port, unsupported protocol/component, mDNS); it was never forwarded.
  `ErrorText` is SipSorcery's reason, `Address`/`Port` the candidate's, `ErrorCode` 0 (no STUN code exists for these).
- Library builds with 0 warnings: browser data-channel `byte[]` path uses `ReadBytes()` (nullable cast), events the
  desktop backend has no source for are explicit no-op events, two broken `cref`s.

### Tests
- `Event_RemoteTrack_OnUnmuteFires_Browser` (loopback, fake mic) and `Event_RejectedRemoteCandidate_OnIceCandidateError_Desktop`
  (wildcard host candidate). Red-checked: both fail on 2.2.5's code. PlaywrightMultiTest 335 pass / 0 fail / 3 skip
  (the same 3 platform/env skips as 2.2.5).

### Dependencies

- **SpawnDev.SpawnJS 2.1.18 -> 3.0.0.** One-crossing marshaller: a .NET -> JS call costs one crossing however
  many arguments or POCO members it carries (bind-group style descriptors 104 -> 1). Minor bump because a
  consumer pinning SpawnJS 2.x now gets NU1605.
- **SpawnDev.SpawnJS.Cryptography 2.1.0** (SpawnJS 3; restored browser + DotNetCrypto cross-platform tests).
- **SpawnDev.MultiMedia 2.4.0** (SpawnJS 3 + SpawnDev.ILGPU 5.3.0; its browser tests left SpawnDev.BlazorJS).
- SpawnDev.SIPSorcery stays 10.0.9 (no SpawnJS dependency).

## SpawnDev.RTC 2.2.5 (2026-09-23)

Dependency update, no RTC code change.

- **SpawnDev.MultiMedia 2.3.0.** `MediaDevices.GetUserMedia` failures now throw `MediaDeviceException`
  (`Name` = `NotFoundError` / `NotReadableError` / the browser's error name, `Kind`, `InnerException`) on
  desktop and in the browser. Desktop used to return a stub "No Camera Found" / "No Audio Input Found"
  track, so a desktop caller that fed a MultiMedia capture into `DesktopRTCPeerConnection.AddTrack` could
  get a track that never produced frames instead of an error. `DeviceId` is now exact on both platforms.
  RTC's own `RTCMediaDevices.GetUserMedia` does not go through MultiMedia and is unchanged.
- **SpawnDev.SpawnJS 2.1.18.** A rejected async JS call throws `JSException` with the JS error `Name`
  (`NotAllowedError`, `OverconstrainedError`, ...) instead of a plain `Exception` carrying only the message.

## SpawnDev.RTC 2.2.3 (2026-09-08)

Carries **SpawnDev.SIPSorcery 10.0.8** - a DTLS client cipher-suite fix that unblocks desktop
WebRTC against any peer whose certificate type differs from ours.

### A desktop peer could not connect to half the swarm

`DtlsClient.GetSupportedCipherSuites()` branched on **our own** certificate's signature algorithm and
offered only that auth family - an RSA certificate offered only `TLS_ECDHE_RSA_*`, an ECDSA certificate
only `TLS_ECDHE_ECDSA_*`. A TLS client's cipher-suite list describes the certificate it is willing to
**accept from the peer**; the auth component of a suite names the *server's* certificate type, not the
client's. Offering one family therefore rejected every peer presenting the other type, and the handshake
died with `handshake_failure(40)` **after ICE had already connected** - which reads as a network problem
and is not one.

Browsers advertise both families, so this was invisible until it was not: whether a given peer connected
depended on which certificate type it happened to generate. It surfaced as SpawnDev.WebTorrent's desktop
lane intermittently finding zero peers on the public Sintel swarm while the browser lane passed every
time. It is also the real cause behind the two `handshake_failure(40)` cases previously worked around by
forcing our certificate to RSA (SpawnWear/libpeer 2026-06-23, Reachy Mini/GStreamer 2026-07-20); those
workarounds are no longer needed.

The client now offers the union - 5 ECDSA-authenticated + 5 RSA-authenticated suites - and a
`handshake_failure(40)` alert logs our certificate type and the suites we offered instead of a bare code.
`DtlsServer` still branches on our own certificate, which is correct there and is documented in the source.

Measured against the live Reachy Mini robot, one variable at a time: RSA certificate 992 RTP packets
(already worked), ECDSA certificate 0 packets before the fix, 990 after.

## SpawnDev.RTC 2.2.2

Dependency update only.

## SpawnDev.RTC 2.2.1 (2026-08-18)

Fixes a signaling glare deadlock in `RtcPeerConnectionRoomHandler` and carries the
`SpawnDev.SpawnJS` `RTCStatsReport` iterator fix. Full RTC PMT **330/0/3 GREEN** (was 326/4/3).

### Simultaneous announce left both peers holding orphaned halves

Two peers that announced at the same moment each received the other's offer and each answered it,
so both ran `HandleOfferAsync` and neither ever consumed the answer to its own offer. The dedup
guard then made it permanent: each side saw it was "already paired" and discarded its own
offer-side connection - which was precisely the connection the *other* peer had just answered.
Both peers ended up holding the half whose counterpart the other had thrown away, `OnPeerConnection`
fired on both, and no data channel ever opened. The guard was symmetric in shape but not in
outcome: both peers made the same local decision, and that decision was the wrong one for one of
them.

The two peers do have enough shared information to agree without extra signaling - they both see
the same pair of offer ids - so the tie is now broken on the offer id, lowest wins, evaluated
identically on both sides at both entry points (`HandleOfferAsync` and `HandleAnswerAsync`). Offer
ids are 20 random bytes, so ties do not occur. A connection displaced by the tie-break is closed
after the swap, and `WirePeer`'s disconnect handler now checks connection identity before evicting
the room entry so a deliberately-closed loser cannot evict the winner that replaced it. `_peers`
carries the establishing offer id per peer, and installs are serialized so the decision cannot race
the SDP work that precedes it.

This only ever bit peers that announced within the same instant, which is why it reproduced 100% of
the time against a local embedded tracker (`Signaling.Embedded_TwoPeers` - and the two-popup
`ChatDemo` browser test) while the same code passed against `tracker.openwebtorrent.com`, where
real network skew made the relay one-directional.

### getStats() returned no entries on the browser backend

`BrowserRTCStatsReport.Entries()` came back empty for every connection, so `PeerConnection_GetStats`
found no `peer-connection` entry and `GetStats_CandidatePair_Browser` found no stats at all. Root
cause was in `SpawnDev.SpawnJS`: `RTCStatsReport.Entries`/`Keys()`/`Values()` marshalled a JS Map
Iterator as if it were an Array, and the array marshaller sizes its result from `length`, which an
iterator does not have. Fixed in `SpawnDev.SpawnJS` (see its 2.1.6 entry); no change was needed in
`SpawnDev.RTC` itself.

### Test-harness fixes

- `WasmRTCTests.GetState` read the chat page's published state as a `JsonElement`. SpawnJS marshals
  nothing through JSON and registers no `JsonElement` marshaller, so the read failed into the
  helper's `catch { return null; }` on every poll - the `ChatDemo` test was failing on its own
  instrument, and would have kept failing after the glare fix. It now reads the state object field
  by field through the typed marshallers.
- `PlaywrightMultiTest` counted every skipped test twice. `Assert.Ignore` reports by throwing, and
  the general `catch` recorded a second "Fail" row for a test that had already been recorded as
  "Skip" - so a run with 3 skips reported 7 failures instead of 4.

## SpawnDev.RTC 1.1.11 (2026-06-24)

Carries the `SpawnDev.SIPSorcery 10.0.7` answerer DTLS-role fix. Full RTC PMT GREEN; new fork unit + integration regression tests pass; 37/37 WebRTC+SDP negotiation unit tests green.

### Answerer honors the offerer's `a=setup` (RFC 4145 §4.1 / RFC 5763 §5)

When the desktop SipSorcery peer ANSWERS an incoming offer, it previously hardcoded its DTLS role to `active` (DTLS client), ignoring the offerer's `a=setup` attribute. An offerer that explicitly requests `setup:active` - meaning it wants to be the DTLS client - was answered `setup:active` too, producing two DTLS clients: both sent a ClientHello and each rejected the other's as `unexpected_message(10)`, failing the handshake instantly.

This surfaced as the SpawnWear console-to-watch blocker. The watch (libpeer) forces itself to DTLS client (`setup:active`) because an mbedTLS server cannot reassemble the fragmented ClientHello a browser sends; a browser answerer correctly responds `setup:passive` (DTLS server), so the watch-to-Companion path worked, but the desktop SipSorcery answerer did not.

The answerer now mirrors the offer: `setup:active` -> we answer `setup:passive` (DTLS server); `setup:passive` -> we answer `active`; the common `setup:actpass` (or an absent attribute) -> `active` as before, so the browser-offer path is unchanged. Verified end-to-end on hardware: the console now completes ICE -> DTLS (role passive) -> SCTP -> data channel -> Ed25519 challenge against a physical SpawnWear watch.

## SpawnDev.RTC.Server 1.0.8 (2026-06-23)

Fairer + ghost-resistant WebRTC offer relay in `TrackerSignalingServer`. RTC PMT **325/0/3** GREEN. Announce-response framing + the WebRTC data-channel flow are unchanged; this only changes which peers an offer is relayed to.

### Recency-ordered + fairness offer relay

The signaling server relayed each announced offer to a uniformly-random open peer in the room - no liveness signal - and only dropped a peer when its WebSocket noticed the close. A peer that died silently (network blip, NAT idle-timeout, killed process with no TCP RST) lingered as a relay candidate until its socket eventually timed out, and with random per-connection peer-ids those ghosts piled up, so offers were relayed into the void. Connecting peers (especially fresh joiners and flaky/embedded clients like the SpawnWear watch) waited or failed, and the waste compounded across every hub client (RTC consumers, WebTorrent model downloads).

Offer-relay candidates are now ordered most-recently-announced FIRST (provably-alive + any fresh joiner gets priority), then fewest-offers-received (fairness so no live peer is starved), then random. Offers are dealt one per candidate down that list, so a new peer gets the best shot and a stale/ghost peer only receives an offer if the room is too small to avoid it. `SignalingPeer` gains `LastAnnounce` (updated every announce) + `OffersReceived`.

### Stale-peer eviction

`EvictStalePeers` runs on each announce touching a room: peers past `TrackerServerOptions.PeerTimeoutSeconds` (new; default 2x the announce interval) or with a non-Open socket are removed and their dead socket aborted. Self-healing - a wrongly-evicted live peer simply re-announces and re-joins on its next interval. The recency ordering already deprioritizes ghosts; eviction frees the entry + the dead socket.

## SpawnDev.RTC 1.1.10 (2026-06-06)

Rollup of `1.1.9-rc.1` (numwant cap) and the `1.1.10` periodic re-announce. Two additive changes on top of `1.1.8`; the only public-surface change is the documented numwant clamp. Full RTC PMT **324/0/3** GREEN; new `TrackerSignaling_ReAnnounce_FiresAtTrackerInterval` regression guard PASSES (1/1).

### Periodic re-announce at the tracker-given interval (1.1.10)

`TrackerSignalingClient`'s announce-interval timer body was empty (reserved-for-future), so the client announced exactly once on connect and a thin initial swarm never grew. The JS bittorrent-tracker reference re-announces every interval to keep pairing newly-arrived peers - that is how a cold-start swarm grows.

`SetAnnounceInterval` (fed by the announce response's `interval` / `min interval`) now drives `ReAnnounceAll`, which re-sends a periodic announce (`Event=null`, FRESH offers per active room via the room handler's `CreateOffersAsync`) for every subscribed room at the tracker-given cadence. The duplicate-PC SCTP cascade the empty timer was originally avoiding is held off by the existing Layers 1-3 offer/answer dedup (see `SpawnDev.WebTorrent/Docs/protocol-reference/08-offer-pairing-and-dedup.md`).

Fixes slow swarm growth that made `SpawnDev.WebTorrent` service-worker media streaming stall on a cold start. The new `TrackerSignaling_ReAnnounce_FiresAtTrackerInterval` test spins an in-process tracker with a 1-second announce interval and asserts the client re-announces several times within a few intervals (the old behavior left `CreateOffersAsync` at exactly 1 for the whole session).

### Client-side numwant capped at 5, matching the JS reference (1.1.9-rc.1)

`TrackerSignalingClient.MaxOffers` aligned with the JS bittorrent-tracker reference, which caps client-side numwant at 5 (`lib/client/websocket-tracker.js:61: Math.min(opts.numwant, 5)`). The prior default of 10 was double the reference and inflated duplicate-PC formation rates; surplus offers are silently discarded by the tracker's positional pairing anyway. **Public-surface change:** callers passing numwant > 5 now have it clamped at 5.

## SpawnDev.RTC 1.1.8 (2026-04-28)

Stable rollup of `1.1.8-rc.1`, `1.1.8-rc.2`, and `1.1.8-rc.4`. Three additive bug fixes / diagnostics on top of `1.1.7`. **No breaking changes.** PMT 324/0/3 GREEN against this build (3 skips are intentional capability gates).

### Desktop `OnBufferedAmountLow` now actually fires (rc.1)

`SpawnDev.RTC` 1.1.7's `DesktopRTCDataChannel` declared `OnBufferedAmountLow` but the event never fired - SipSorcery has no native event hook on `RTCDataChannel.bufferedamountlow` (the W3C spec event). 1.1.8 emulates the spec'd edge-triggered semantics in C#: a 20ms-tick poll on `BufferedAmount`, fire when crossing from above-threshold to at-or-below-threshold. Browser side unchanged - JS WebRTC fires the event natively.

This was the silent root cause of every multi-MB tensor send timing out at 30s in concurrent-await contexts. Buffers had drained, channels were healthy, but the `OnBufferedAmountLow` signal that `RtcPeer.Send` was waiting on never arrived. Diagnosed against `SpawnDev.ILGPU.P2P`'s `LargeBuffer_1MB_DispatchedOverRealWebRtc_BitExact` regression: `[RtcPeer-DIAG]` showed `BufferedAmount=0` and `ReadyState=open` at the timeout, proving SCTP had drained.

After this fix, `LargeBuffer_1MB` passes 3/3 standalone in ~135s; 10MB passes (eventually) in 155-260s. Combined with `SpawnDev.WebTorrent` 3.2.2-rc.2's shared-TCS multi-awaiter fix, concurrent `Send` callers all wake on a single drain event.

### Browser `RTCPeerConnection` connection-state polling fallback (rc.2)

Chromium-under-Playwright fails to fire native `connectionstatechange` when the remote tab closes via `page.close()`. Some `RTCPeerConnection` instances stay stuck at `connectionState=connected` even after the remote side has left. Consumers (`SpawnDev.WebTorrent.RtcPeer`, `SpawnDev.ILGPU.P2P.P2PWebRtcBridge`) interpreted "no state change" as "peer is alive" and the wire never closed.

`BrowserRTCPeerConnection` now runs a 500ms-tick background poll on `NativeConnection.ConnectionState`. When the polled value differs from `_lastObservedConnectionState`, synthesises an `OnConnectionStateChange` invocation. Single-threaded Blazor WASM means no race vs the natural `HandleConnectionStateChange` JS event - the two paths dedupe via `_lastObservedConnectionState`. Auto-stops on terminal state (`"failed"` or `"closed"`). Cancelled in `Dispose`.

Diagnosed against `SpawnDev.ILGPU.P2P`'s `P2PSwarm.TwoTab_PeerDiscovery` test where `coord.peerCount` stayed at 1 indefinitely after the worker tab closed.

### Opt-in `BrowserRTCPeerConnection.DiagnosticsEnabled` static flag (rc.4)

New static property `BrowserRTCPeerConnection.DiagnosticsEnabled` (default `false`). When set to `true`, the connection-state poller publishes per-tick state and synthesis events to JS globals for debugging:

- `__brrtc_pc_count` - number of pollers started in this app
- `__brrtc_pc_{N}` - latest tick state for poller N (`tick={n} conn={state} ice={state}`)
- `__brrtc_last_tick` - last tick globally
- `__brrtc_synth_{N}` - set when synthesis fires (`src=iceFailed|debounce tick={n} subs={N}`)

Off-default keeps zero JS-interop overhead in production. Enable via `SpawnDev.RTC.Browser.BrowserRTCPeerConnection.DiagnosticsEnabled = true;` in `Program.cs` when investigating wire-close issues.

### Other

- `<PackageReference Include="SpawnDev.MultiMedia" Version="0.2.0" />` (was `0.1.0-rc.1`, which is no longer on nuget.org). External-consumer fallback only - in-repo dev still uses `ProjectReference` to the sibling `SpawnDev.MultiMedia` repo.

## SpawnDev.RTC 1.1.8-rc.4 (2026-04-29)

### Opt-in `BrowserRTCPeerConnection.DiagnosticsEnabled` static flag

New static property `BrowserRTCPeerConnection.DiagnosticsEnabled` (default `false`). When set to `true`, the connection-state poller publishes per-tick state and synthesis events to JS globals for debugging:

- `__brrtc_pc_count` - number of pollers started in this app
- `__brrtc_pc_{N}` - latest tick state for poller N (`tick={n} conn={state} ice={state}`)
- `__brrtc_last_tick` - last tick globally
- `__brrtc_synth_{N}` - set when synthesis fires (`src=iceFailed|debounce tick={n} subs={N}`)

Off-default keeps zero JS-interop overhead in production. Enable via `SpawnDev.RTC.Browser.BrowserRTCPeerConnection.DiagnosticsEnabled = true;` in `Program.cs` when investigating wire-close issues.

Polling fallback functionality (rc.2 / rc.3) unchanged.

## SpawnDev.RTC.Server 1.0.7-rc.1 (2026-04-28)

### Two parity fixes against the bittorrent-tracker JS reference

Both surfaced by a new head-to-head harness `tracker-debug/verify-tracker-parity.mjs` that runs the same six WebTorrent-tracker scenarios against (a) the live `wss://hub.spawndev.com:44365/announce` and (b) a fresh local `bittorrent-tracker` npm reference, and diffs every captured frame.

**1. Answer-relay path.** When an announce frame carries `answer + to_peer_id + offer_id` (a reply to a forwarded offer), the JS reference forwards the answer to the targeted peer and returns NO announce response to the sender. The C# server was previously sending an extra announce-response frame in this case. `TrackerSignalingServer.HandleAnnounceAsync` now short-circuits to the answer-relay branch BEFORE the response-build step and exits without responding.

**2. Stopped event.** When an announce carries `event=stopped`, the JS reference removes the peer from the room AND sends an announce response with the updated counts (so `incomplete=0` etc. reflect post-stop state). The C# server was previously returning early without sending any response. State mutation now happens before the response-build step, the response is sent with post-stop counts, and the offer-forwarding branch is skipped.

Both fixes only affect the announce-response framing - the data-channel WebRTC flow itself is unchanged. Verified end-to-end against the live hub at `wss://hub.spawndev.com:44365/announce` after redeploy: all 6 scenarios PARITY OK against JS reference (single peer / two peers / three peers / answer flow / stopped event / reconnect).

Includes the `peers`-field-omission fix from 1.0.6.

## 1.1.6 (2026-04-24)

### Two tracker-signaling bug fixes

**1. `TypeInfoResolver` for AOT / trimmed / file-based hosts.**

`BinaryJsonSerializer` (client outbound) and `TrackerSignalingServer._readOpts` (server inbound) now explicitly set

```csharp
TypeInfoResolver = new DefaultJsonTypeInfoResolver()
```

Without this, the very first tracker announce threw

```
System.InvalidOperationException: Reflection-based serialization has been disabled for this application.
Either use the source generator APIs or explicitly configure the 'JsonSerializerOptions.TypeInfoResolver' property.
```

under any reflection-disabled host — specifically:

- **.NET 10 file-based `dotnet run script.cs`** hosts (new in .NET 10, disables reflection-based serialization by default).
- **Trimmed / AOT publishes** that haven't plugged in a source generator.

Impact was masked because `Torrent.StartDiscovery` fires the initial announce with `_ = _discovery.AnnounceAsync(...)` (fire-and-forget), so the exception was swallowed and the client silently never registered with any tracker. Regular `dotnet build` + `dotnet run --project` hosts weren't affected — reflection is enabled there.

Caught by the new `SpawnDev.WebTorrent/interop_test/js_webtorrent_liveswarm.cs` harness, which runs as a file-based `dotnet run` script and uses the full SpawnDev.WebTorrent → SpawnDev.RTC tracker-signaling stack to pair against a real Node.js `webtorrent@^2` + `@roamhq/wrtc` seeder. After the fix, that harness passes end-to-end: 1 MiB hybrid torrent transferred SHA-256 byte-identical from JS to C# over real WebRTC datachannel through the bundled WebSocket tracker.

Zero behavior change for reflection-enabled builds — setting `TypeInfoResolver` explicitly to `DefaultJsonTypeInfoResolver` is what the default was before; the value now just doesn't depend on the host's reflection-based default being enabled.

**2. Empty Origin bypasses the `AllowedOrigins` allowlist.**

`TrackerSignalingServer.HandleWebSocketAsync` now skips the allowlist check when the request's `Origin` header is empty (matches the case where it is missing entirely on the upgrade).

Per RFC 6454 §7, browser-initiated WebSocket upgrades always include an `Origin` header. A missing/empty `Origin` therefore means a non-browser client - desktop C# `ClientWebSocket`, Node.js `ws` without explicit Origin override, curl, etc. The allowlist is explicitly documented as browser-origin abuse protection, with the docstring noting that "Origin is set by the browser and can be spoofed by non-browser clients; this is not a strong authentication mechanism." Treating "no Origin" as "not a browser, allowlist does not apply" makes the gate match its stated purpose.

Caught when the 2026-04-24 hub.spawndev.com `RTC__AllowedOrigins=https://hub.spawndev.com;https://*.spawndev.com` deployment 403'd 5 SpawnDev.WebTorrent desktop integration tests on next sweep. Before the fix any deployment with a populated allowlist effectively blocked every legitimate non-browser consumer, including command-line tools and backend services.

New `OriginAllowlist_E2E_MissingOriginBypassesList` test in `DesktopTurnAuthTests`. The browser-Origin path - explicit Origin must match the allowlist - is unchanged and still covered by `OriginAllowlist_E2E_AcceptsListedRejectsOthers`.

PlaywrightMultiTest full sweep: **323 pass / 0 fail / 3 skip** in 2m 12s. Companion release: SpawnDev.RTC.Server 1.0.5.

## 1.1.5 (2026-04-24)

### Simulcast sendEncodings + TURN data-path E2E tests

Additive API surface closing two audit-punch-list gaps.

**`IRTCPeerConnection.AddTransceiver(string kind, RTCRtpTransceiverInit init)`** (and `(IRTCMediaStreamTrack, RTCRtpTransceiverInit)` overload) — initial-simulcast configuration. Per RFC 8853 / W3C WebRTC, RIDs must be set at transceiver creation time; `SetParameters` cannot change them afterwards (browsers throw `InvalidModificationError: Read-only field modified`). The new `RTCRtpTransceiverInit` DTO exposes `Direction` + `SendEncodings`, reusing the existing cross-platform `RTCRtpEncoding` shape. Browser path translates to native `RTCRtpTransceiverOptions` + `RTCMediaEncoding[]`; desktop path accepts the options but ignores `SendEncodings` (SipSorcery has no native simulcast). New `RtpSender_InitSimulcast_SdpOfferContainsSimulcastAndRidLines` verifies the browser's SDP offer contains `a=simulcast:send` + three `a=rid:* send` lines when 3 encodings are passed at `AddTransceiver` time.

**TURN RFC 5766 §10 data-path E2E**: two new tests in `DesktopTurnAuthTests` exercising the actual relay forwarding (not just Allocate auth):
- `TurnRelay_E2E_SendIndicationForwardsDataToRawPeer` - Client → TURN `SendIndication` → raw UDP peer receives exact bytes.
- `TurnRelay_E2E_DataIndicationDeliversPeerPayloadToClient` - Raw peer UDP → TURN relay socket → `DataIndication` → client extracts exact bytes.

PlaywrightMultiTest full sweep: **322 pass / 0 fail / 3 skip** in 2m 10s. Closes RTC `PLAN-Full-WebRTC-Coverage.md:184+186` and `PLAN-SpawnDev-RTC-v0.1.0.md:72+75` — all Phase 7 items now shipped.

## 1.1.4 (2026-04-24)

### Browser `RTCRtpSender.SetParameters` fix

Regression in 1.1.3: on the browser path, `IRTCRtpSender.SetParameters(GetParameters())` threw

```
TypeError: Failed to execute 'setParameters' on 'RTCRtpSender':
Failed to read the 'codecs' property from 'RTCRtpParameters':
Required member is undefined.
```

on every call - my cross-platform-DTO-to-BlazorJS-native translation only copied the mutable fields (TransactionId + Encodings) across, so `codecs` / `headerExtensions` / `rtcp` arrived at the browser as undefined. Per W3C WebRTC spec those members are required-present (even though read-only from the app's perspective) when passing a parameters object into `setParameters`.

Fix: `BrowserRtpSender` caches the native BlazorJS `RTCRtpSendParameters` from the most recent `GetParameters()` call, and on `SetParameters()` mutates that cached object in place (setting TransactionId + Encodings from the DTO) before passing it to the native API. Codecs / HeaderExtensions / Rtcp round-trip unchanged, matching the spec-intended "modify-then-write" flow.

Surfaced by `RtpSender_SetParameters_TransactionIdRoundTrip_Succeeds` + `RtpSender_EncodingShape_SimulcastLayeringRoundTrips` in the WASM test runtime. Both pass on 1.1.4. Desktop path unchanged (SipSorcery's single-encoding stub doesn't route through this translation).

No consumer-facing API change. Consumers of SpawnDev.RTC 1.1.3 via SpawnDev.WebTorrent 3.1.3 pick up the fix on next `dotnet restore` via the >= 1.1.3 transitive pin (no WebTorrent re-release required).

## 1.1.3-rc.14 (2026-04-24)

### Tracker WebSocket disconnect hygiene fix

`SpawnDev.RTC.Server 1.0.3-rc.4` catches `WebSocketException` / `ConnectionResetException` / `IOException` from the tracker's WebSocket receive loop when a peer drops TCP uncleanly. Without the catch, these bubbled up as "unhandled application exception" fail-level entries in Kestrel's log, which on public-internet deployments (mobile clients, lossy networks, browser tab closes) fill the journal with alarming-looking but functionally harmless stack traces. Now swallowed with a debug-level log to the consumer-configured logger; peer cleanup in the finally block is unchanged.

Pure log hygiene. No functional change. 24 tests still pass.

## 1.1.3-rc.13 (2026-04-24)

### Relay port range for NAT deployments

`SpawnDev.RTC.Server 1.0.3-rc.3` exposes the `SpawnDev.SIPSorcery 10.0.5-rc.4` fork's new `TurnServerConfig.RelayPortRangeStart/End` as `StunTurnServerOptions.RelayPortRangeStart/End` + env-var (`RTC__StunTurn__RelayPortRangeStart` / `RTC__StunTurn__RelayPortRangeEnd`). When set, per-allocation TURN relay sockets bind within the configured range instead of the OS ephemeral pool. Required when the TURN host is behind a consumer NAT that cannot forward the full ephemeral range (16,000+ ports). Matches coturn's `--min-port`/`--max-port` and pion's `RelayAddressGenerator` port-range.

`SpawnDev.WebTorrent.ServerApp` (hub.spawndev.com production) also picks up the env-vars for Origin allowlist, STUN/TURN enable, and ephemeral credentials - previously only `SpawnDev.RTC.ServerApp` had them wired. Hub can now run embedded STUN/TURN without a coturn dependency.

1 new integration test brings the total to 24 pass. No other code changes; this is the deployment-readiness bump.

## 1.1.3-rc.12 (2026-04-24)

### Tracker-gated TURN, period-rotating secrets, and Origin allowlist

Three production-readiness features on top of rc.11's ephemeral-credential plumbing. All in `SpawnDev.RTC.Server 1.0.3-rc.2`; the main `SpawnDev.RTC` package moves forward only because its transitive reference to `SpawnDev.RTC.Server` changes.

**Tracker-gated TURN.** `EphemeralTurnCredentials.TrackerGatedResolver(sharedSecret, realm, tracker)` composes a `ResolveHmacKey` delegate that rejects allocations unless the credential's `userId` segment matches a peer currently announced to the signaling tracker. Closes the open gap where a stolen credential was useful for TURN even if the underlying signaling session had been torn down - now TURN follows tracker presence. New `TrackerSignalingServer.IsPeerConnected(peerId)` + `ConnectedPeerIds` snapshot APIs support the same check in consumer middleware.

**Period-rotating sub-secrets.** `EphemeralTurnCredentials.PeriodRotatingResolver(masterSecret, realm, periodSeconds)` + the matching `GeneratePeriodic(...)` issuer derive per-period sub-secrets as `HMAC-SHA256(masterSecret, floor(expiryUnix / periodSeconds))`. Both sides compute the same sub-secret deterministically from the expiry timestamp, so there's no period-boundary race. If the master leaks, only credentials whose expiry falls inside still-valid periods are at risk. Typical period: 1-24h.

**Origin-header allowlist on signaling.** `TrackerServerOptions.AllowedOrigins` rejects WebSocket upgrade requests whose `Origin` doesn't match any entry. Supports exact match (case-insensitive) and wildcard-subdomain form (`https://*.example.com`). When unset or empty, no check is performed (backward compatible). Rejection is HTTP 403 before the WebSocket handshake completes. `TrackerSignalingServer.IsOriginAllowed` is exposed publicly for consumer middleware. The server also now completes the WebSocket Close handshake with `CloseOutputAsync` on client-initiated disconnect - avoids "premature-EOF" exceptions on `ClientWebSocket.CloseAsync` in consuming code.

**hub.spawndev.com deployment knobs.** `SpawnDev.RTC.ServerApp` picks up env-var config for Origin allowlist, STUN/TURN enable/port/addresses, long-term or ephemeral credentials, and tracker-gating. Dockerfile exposes UDP 3478 + documents the hub-style config (see `SpawnDev.RTC.ServerApp/Dockerfile`).

12 new tests added (23 total in `DesktopTurnAuthTests`). End-to-end proofs include real `ClientWebSocket` upgrades against a real `WebApplication.CreateBuilder()` host with a TURN server bound to a TCP/UDP port and announcing peers via the tracker wire protocol. No mocks.

## 1.1.3-rc.11 (2026-04-24)

### Ephemeral TURN credentials (TURN REST API pattern)

`SpawnDev.RTC.Server` now supports time-limited HMAC-SHA1 TURN credentials, the industry-standard pattern used by Twilio, Cloudflare, and coturn's `--use-auth-secret`. Your app backend mints a credential pair from a shared secret; the TURN server validates without needing a user database.

New in `SpawnDev.RTC.Server`:

- `EphemeralTurnCredentials.Generate(sharedSecret, userId, lifetime)` - produces a `(username, password)` pair where the username encodes the expiry Unix timestamp and the password is `Base64(HMAC-SHA1(secret, username))`.
- `EphemeralTurnCredentials.Validate(sharedSecret, username, password)` - backend-side HMAC + expiry check, constant-time compare.
- `EphemeralTurnCredentials.ResolveLongTermKey(sharedSecret, realm, username)` - server-side resolver that computes the SipSorcery MESSAGE-INTEGRITY HMAC key from an ephemeral username. Returns null (rejects with 401) on expired or malformed usernames.
- `StunTurnServerOptions.EphemeralCredentialSharedSecret` - convenience knob. When set, the hosted service auto-wires the resolver; static `Username`/`Password` are ignored.
- `StunTurnServerOptions.ResolveHmacKey` - full-control resolver delegate for tracker-gated credentials, period-rotating keys, REST-API user-database lookups, etc. Takes the incoming STUN USERNAME and returns the 20-byte MD5 key (or null to reject).

Underlying fork change: `SpawnDev.SIPSorcery 10.0.5-rc.3` adds `TurnServerConfig.ResolveHmacKey` - a per-request HMAC-SHA1 key resolver hook on `TurnServer`. Backward compatible: when unset, classic long-term credentials work unchanged. Candidate for upstream SIPSorcery PR once validated in production.

11 new unit tests in `DesktopTurnAuthTests` cover: helper round-trip, tamper rejection, wrong-secret rejection, expired credential rejection, server/client key equivalence, DI lifecycle (enabled/disabled), full TURN Allocate round-trip with both long-term and ephemeral credentials, and expired-credential Allocate rejection (401).

## 1.1.3-rc.10 (2026-04-24)

### Simulcast control surface on IRTCRtpSender

Closes the last open Phase 7 plan item. `IRTCRtpSender` now exposes `GetParameters()` + `SetParameters(RTCRtpSendParameters)` with a cross-platform DTO shape:

- `RTCRtpSendParameters` — TransactionId (opaque round-trip token), Encodings array, Codecs array.
- `RTCRtpEncoding` — per-layer: Rid, Active, MaxBitrate, MaxFramerate, ScaleResolutionDownBy, ScalabilityMode, Priority, NetworkPriority.

Browser impl threads the call through BlazorJS 3.5.6's new typed `RTCRtpSendParameters` (7 new WebRTC dictionary wrappers in BlazorJS this version). Desktop impl returns a single-encoding default with a deterministic transactionId counter; SipSorcery has no native simulcast so SetParameters is a no-op beyond the transactionId-mismatch guard. The typed API is consistent across platforms even though real multi-layer behavior only activates on browser. Moves RTC from "simulcast not supported" to "simulcast API shipped; desktop impl pending Phase 5 SipSorcery native support."

4 new unit tests — shape, transactionId round-trip, stale-transactionId rejection (desktop-only), 3-layer simulcast DTO round-trip.

## 1.1.3-rc.9 (2026-04-24)

### Embedded STUN/TURN server in SpawnDev.RTC.Server

One ASP.NET Core host can now run WebSocket signaling + STUN binding + TURN relay together. New in `SpawnDev.RTC.Server`:

- `StunTurnServerHostedService` — ASP.NET Core `IHostedService` that starts/stops with the host. Wraps SipSorcery's RFC 5766 `TurnServer` (which handles both STUN binding requests and TURN allocation/relay in one process - no separate STUN daemon needed).
- `StunTurnServerOptions` — listen address, port (3478 default), TCP/UDP toggles, relay address for NAT'd deployments, long-term credential (username/password/realm), allocation lifetime.
- `AddRtcStunTurn()` DI extension on `IServiceCollection` - register via `builder.Services.AddRtcStunTurn(opts => { opts.Enabled = true; ... })` or bind a config section (`builder.Services.AddRtcStunTurn(builder.Configuration.GetSection("Turn"))`).
- Opt-in: `Enabled = false` by default so existing consumers who only want the WebSocket signaling tracker don't unexpectedly open UDP port 3478. Default credentials (`turn-user`/`turn-pass`) are intentionally weak and log a warning so consumers notice to replace them.

Usage typical shape:

```csharp
builder.Services.AddRtcStunTurn(opts =>
{
    opts.Enabled = true;
    opts.Port = 3478;
    opts.Username = builder.Configuration["Turn:Username"]!;
    opts.Password = builder.Configuration["Turn:Password"]!;
});
var app = builder.Build();
app.UseWebSockets();
app.UseRtcSignaling("/announce"); // WebSocket signaling
// STUN/TURN hosted service started automatically by the AddRtcStunTurn registration.
```

**Production posture:** SipSorcery's TurnServer is documented by its author as suitable for development, testing, and small-scale / embedded scenarios - not public-internet high-traffic TURN. For that, run coturn on dedicated hardware and leave `Enabled = false`. For self-hosted signaling + TURN on the same box for a small tenant (team chat, agent swarm, dev environment), it's fine.

New unit test: `StunServer_Loopback_BindingRequest_ReturnsXorMappedAddress` fires a minimal RFC 5389 STUN Binding Request at a loopback TurnServer and parses the XOR-MAPPED-ADDRESS from the response. Proves the server responds correctly under the exact config the hosted service uses. Desktop-only (browser has no UDP).

## 1.1.3-rc.8 (2026-04-24)

### Docs hygiene

- `PackageReleaseNotes` in the csproj pruned from an unreadable multi-release blob (every version since 1.1.0 in one XML node) to the current-version summary. Full history now lives here. No code changes from rc.7.

## 1.1.3-rc.7 (2026-04-24)

### Consume BlazorJS 3.5.5 typed RTCSctpTransport

- `BrowserRTCSctpTransport` reads `NativeTransport.State` / `Transport` / `MaxMessageSize` / `MaxChannels` directly instead of the rc.4 `JSRef.Get<T>()` plumbing (Data shipped the typed properties on the underlying BlazorJS wrapper in 3.5.5). Zero behavior change, cleaner code.

## 1.1.3-rc.5 (2026-04-24)

### PerfectNegotiator helper

- First public release of `SpawnDev.RTC.PerfectNegotiator`. (See the rc.6 entry below for full details - rc.6 includes a race fix and is the recommended version; consumers should skip rc.5.)

## 1.1.3-rc.6 (2026-04-24)

### PerfectNegotiator: glare-free renegotiation helper + HasNegotiated race fix

- New `SpawnDev.RTC.PerfectNegotiator` (shipped rc.5). Drop-in helper implementing the W3C Perfect Negotiation pattern (`https://w3c.github.io/webrtc-pc/#perfect-negotiation-example`) over any `IRTCPeerConnection`. Construct with a `polite` role flag + two signaling callbacks (`sendDescription`, `sendCandidate`); the helper auto-subscribes to `OnNegotiationNeeded` + `OnIceCandidate` and exposes `HandleRemoteDescriptionAsync` / `HandleRemoteCandidateAsync` for the app to call on incoming signaling messages. Glare resolution per the spec: impolite side wins offer collisions, polite side rolls back its in-flight offer and takes the remote. Works on both Browser (Blazor WASM → native RTCPeerConnection) and Desktop (SipSorcery).
- rc.6 fixes a race in `HasNegotiated`: rc.5 set the flag after `await sendDescription(...)`, but a consumer awaiting that callback (e.g. a test TaskCompletionSource) resumed in the same synchronous step and observed `HasNegotiated=false`. rc.6 flips the flag right after `SetLocalDescription()` succeeds, before the send-await.
- Also: `AutoSendsOfferOnNegotiationNeeded` test skips on desktop. SipSorcery doesn't fire `onnegotiationneeded` for `CreateDataChannel` the way the browser does (same skip pattern as the existing `Event_NegotiationNeeded_FiresOnAddTrack` test); desktop renegotiation is covered by `Renegotiation_AddTrackAfterConnect_Desktop` which doesn't rely on the auto-fire event.
- 8 new unit tests × 2 platforms = 18 test executions, 18/0/0 pass in 4 s. Closes the Phase 7 "perfect negotiation glare-free pattern + state-machine helpers" plan item.
- New doc: `Docs/perfect-negotiation.md` - pattern overview, usage, what the helper does for you, when to use it, constraints, platform notes, references.

## 1.1.3-rc.4 (2026-04-24)

### BrowserRTCSctpTransport: live JSRef reads

- `BrowserRTCSctpTransport` (`Browser/BrowserRTCTransport.cs`) was hardcoding `State="connected"`, `MaxMessageSize=262144`, `MaxChannels=65535` and `Transport=null!` as stubs because we were waiting for typed properties on the underlying BlazorJS `RTCSctpTransport` wrapper. rc.4 reads the spec properties directly via `JSRef.Get<T>(name)`: `state` → string, `transport` → `RTCDtlsTransport?` wrapped in `BrowserRTCDtlsTransport` on demand, `maxMessageSize` → double (clamped to `int` range), `maxChannels` → `int?`. Callers now get the live browser-reported values (Chrome 262144 vs Firefox larger for max message size is no longer stub fiction).
- Zero BlazorJS changes needed - the `RTCSctpTransport` JSObject wrapper already exists. Still nice-to-have is typed properties on the wrapper itself so this file can drop the `JSRef.Get` plumbing; tracked in DevComms `riker-to-data-blazorjs-rtc-sctp-properties-2026-04-24.md`, low priority.

## 1.1.3-rc.1 (2026-04-23)

### Phase 4b H.264 video bridge shipped

- New `DesktopRTCPeerConnection.AddTrack(SpawnDev.MultiMedia.IVideoTrack)` + `AddTrack(MultiMediaVideoSource)` overloads. A SpawnDev.MultiMedia `IVideoTrack` (webcam, screen-share, synthetic) feeds straight into SipSorcery's RTP video sender with H.264 encoding on the path.
- New `SpawnDev.RTC/Desktop/MultiMediaVideoSource.cs` - bridge from `IVideoTrack` → `SpawnDev.MultiMedia.IVideoEncoder` (factory dispatches to Windows MediaFoundation H.264 MFT in Phase 4b) → SipSorcery `IVideoSource`. Emits H.264 Annex-B NAL units; SipSorcery's existing RTP H.264 packetizer (RFC 6184 Single NAL / FU-A) handles fragmentation.
- Codec: H.264 baseline profile, CBR, low-latency mode (`CODECAPI_AVLowLatencyMode`), 1.5 Mbps default bitrate (configurable via `MultiMediaVideoSource.BitrateBps`), 90 kHz RTP clock. SDP advertises `H264 / 90000` with `packetization-mode=1`.
- `MultiMediaVideoSource.ForceKeyFrame()` triggers an IDR (today by restarting the encoder — sub-millisecond on hardware-accelerated MFTs).
- End-to-end test `Phase4b_Desktop_VideoBridge_EncodesAndNegotiatesH264`: two DesktopRTCPeerConnection instances exchange a synthetic 320x240 @ 30 fps NV12 pattern, assert OnTrack(video) fires, SDP contains `m=video` + `H264`, sender encoded ≥ 5 frames / ≥ 1000 bytes. Completes in ~500 ms.
- Windows-only until Phase 5 lands Linux (VAAPI) and macOS (VideoToolbox) encoders behind the same `VideoEncoderFactory.CreateH264` facade. Browser uses native WebRTC.
- Docs: new `Docs/video-tracks.md` walkthrough covering the minimal example + encoder config + test layout + file reference map.

### Upstream PR #1558 (SortMediaCapability) merged upstream

- The SipSorcery codec-priority inverted-ternary fix (at `RTPSession.cs:1221`) that shipped in SpawnDev.SIPSorcery 10.0.4-local.1 + our Phase 4a audio bridge work was [merged upstream](https://github.com/sipsorcery-org/sipsorcery/pull/1558) on 2026-04-23 by Aaron Clauson (merge commit `f3f32f9`). Future upstream SipSorcery releases carry the fix natively; our fork stays in sync.

### SCTP sender throughput fix (via SpawnDev.SIPSorcery 10.0.5-rc.1)

- Dep-bump to `SpawnDev.SIPSorcery 10.0.5-rc.1` which fixes the `SctpDataSender` producer-consumer lost-wakeup race. `_senderMre.Reset()` moved from AFTER the send work to the TOP of the `DoSend` loop so any `Set()` fired by SACK arrival during the send is preserved for the next `Wait(burstPeriod)` instead of being wiped.
- **60x speedup on the synthetic zero-RTT benchmark** (`SctpDataSenderUnitTest.Throughput_FastSackWake_ExceedsBurstCeiling`, 504 KB with same-thread SACK delivery): pre-fix 5613 ms / 89.8 KB/s → post-fix 94 ms / 5.4 MB/s. That number IS the upper bound the sender thread can produce when SACKs don't have to leave the host.
- **Real-world WebRTC loopback is still RTT-bound at `MAX_BURST × MTU / RTT ≈ 186 KB/s`** (Geordi measured ~0.15–0.19 MB/s end-to-end through a real DesktopRTCPeerConnection regardless of buffer size). The Reset-race fix is correct but not the dominant bottleneck once a real DTLS/UDP SACK RTT is in the loop. See `Docs/sctp-tuning.md` for the full analysis + the separate per-association `MAX_BURST` / `BURST_PERIOD` tunables shipping in 1.1.3-rc.2 that unlock the remaining throughput.
- Zero source changes in SpawnDev.RTC itself — pure dep swap. Submodule pointer bump to `LostBeard/sipsorcery 2c4bf7714`.
- Added `Docs/audio-tracks.md` (Phase 4a walkthrough) and `Docs/sctp-tuning.md` (the SCTP fix documented for consumers).
- Upstream PR to sipsorcery-org pending after downstream verification.

## 1.1.2 (2026-04-22 stable) — shipped what the Unreleased block below described

### Phase 4a - SpawnDev.MultiMedia audio bridge + SipSorcery fork codec-priority fix

- New `DesktopRTCPeerConnection.AddTrack(IAudioTrack)` overload. A SpawnDev.MultiMedia `IAudioTrack` (e.g. WASAPI microphone capture) feeds straight into SipSorcery's RTP sender. Default path encodes Opus (WebRTC browser-native codec) via Concentus; explicit encoder overrides supported via `AddTrack(MultiMediaAudioSource)`.
- New `SpawnDev.RTC/Desktop/MultiMediaAudioSource.cs` (internal bridge class, also usable directly for advanced codec control). Handles Float32 -> PCM16 conversion, 20 ms framing, per-codec sample-rate/channel validation with clear NotSupportedException on mismatches (no silent-garbage audio).
- Conditional sibling-repo `ProjectReference` for `SpawnDev.MultiMedia` added to `SpawnDev.RTC.csproj` (mirrors the existing sipsorcery submodule pattern). External consumers fall back to a PackageReference once the MultiMedia package ships.
- SipSorcery fork fix: `src/SIPSorcery/net/RTP/RTPSession.cs:1221` had an inverted ternary in the `SortMediaCapability` priority-track selection. Symptom: two peers with identical multi-codec audio format lists negotiated *different* selected formats from the same offer/answer (offerer saw PCMU, answerer saw Opus). Fixed in the fork; same fix filed as an upstream PR: [sipsorcery-org/sipsorcery#1558](https://github.com/sipsorcery-org/sipsorcery/pull/1558).
- New end-to-end test `RTCTestBase.Phase4MediaTests.cs` - two `DesktopRTCPeerConnection` instances negotiate a 48 kHz stereo synthetic sine wave, assert `OnTrack(audio)` fires, SDP contains `m=audio` + `opus`, and pc2 receives >= 5 non-empty encoded Opus RTP frames within 20 s. Covers both signaling AND real RTP delivery.
- Full RTC PlaywrightMultiTest suite: **261/0/0** with the Phase 4a tests included, zero regressions on the previous 259.

### Phase 4b (upcoming)

- Windows MediaFoundation H.264 encoder via P/Invoke in SpawnDev.MultiMedia, then `AddTrack(IVideoTrack)` bridge on the same shape as the audio bridge. Scoped in `Plans/PLAN-SpawnDev-MultiMedia.md` Phase 4.

## 1.1.0-rc.4 (2026-04-22)

### Desktop GetStats + stronger test coverage

- `DesktopRTCStatsReport` now emits W3C-standard `dataChannelsOpened` / `dataChannelsClosed` on the `peer-connection` entry, derived from `SIPSorcery.Net.RTCPeerConnection.DataChannels`. Existing Desktop-specific extras (`connectionState`, `signalingState`, `iceGatheringState`, `iceConnectionState`) remain on the same entry for monitoring tools.
- `PeerConnection_GetStats` test strengthened: waits for DC open, asserts `peer-connection` + `transport` entries exist, asserts W3C `dataChannelsOpened >= 1` after opening a DC, and on Desktop asserts `connectionState == "connected"` post-handshake. Runs on both browser + desktop.
- New `ServerApp.SmokeTest`: launches `SpawnDev.RTC.ServerApp` as a subprocess on default port 5590, polls `/health` until ready, then verifies `/`, `/health`, `/stats` JSON shapes + a real `TrackerSignalingClient` announce round-trip. Kills the subprocess on teardown.
- Full RTC PlaywrightMultiTest suite: **253 / 0 / 0** at this ship (`1.1.0-rc.3` baseline of 252 plus the new ServerApp smoke test).

## 1.1.0-rc.3 (2026-04-22)

### Legacy removal

The custom `/signal/{roomId}` protocol from the pre-tracker-migration era is deleted. The WebTorrent-tracker-compatible signaling (`SpawnDev.RTC.Signaling.TrackerSignalingClient` + `SpawnDev.RTC.Server.TrackerSignalingServer`) replaces it in full.

- Removed: `SpawnDev.RTC/RTCSignalClient.cs` (the custom-protocol client).
- Removed: `SpawnDev.RTC.SignalServer/` project (the custom-protocol standalone server).
- Removed: `PlaywrightMultiTest/StaticFileServer` `/signal/{roomId}` endpoint + `SignalRoom` / `SignalPeer` support types.
- Removed: `PlaywrightMultiTest/ProjectRunner` `CrossPlatform.Desktop_Browser_DataChannel` test + `RunDesktopSignalPeer` helper - superseded by `Signaling.CrossPlatform_BrowserDesktop` which tests the same scenario through the tracker wire protocol.
- `_run-demo.bat` now launches `SpawnDev.RTC.ServerApp` (standalone tracker on `http://localhost:5590`) instead of the deleted SignalServer.

The codebase is < a month old, so no external consumer is relying on these - this is a clean cut, not a deprecation dance.

## 1.1.0-rc.2 (2026-04-22)

### GetStats fix on both platforms

- `BrowserRTCStatsReport.Values` dict is now populated from the underlying JS `RTCStats` object via the typed `SpawnDev.BlazorJS.JSObjects.JSON.Stringify` helper. Consumers get the full W3C surface (`bytesReceived`, `roundTripTime`, `packetsLost`, `jitter`, `dataChannelsOpened/Closed`, etc.) rather than just `Id` / `Type` / `Timestamp`.
- Per-stat `RTCStats` JSObjects are now properly disposed (they leaked before).
- `DesktopRTCStatsReport` is no longer an empty stub. Returns two best-effort entries sourced from SipSorcery:
  - `peer-connection`: `connectionState`, `signalingState`, `iceGatheringState`, `iceConnectionState` (W3C shape: lowercase, hyphen-separated for signaling).
  - `transport`: `sessionId`, `dtlsState`, `dtlsCertificateSignatureAlgorithm`.
- SipSorcery's public API does not expose per-codec or per-candidate-pair counters, so those remain browser-only.

## 1.1.0-rc.1 (2026-04-22)

### `SpawnDev.RTC.Signaling` namespace (tracker-signaling migration Phase 1)

- New `ISignalingClient` + `ISignalingRoomHandler` interfaces with DTOs (`SignalingOffer`, `AnnounceOptions`, `SignalingSwarmStats`, `TrackerWireMessages`).
- `RoomKey` value type: SHA-1 of raw UTF-8 room name. **No normalization.** Any consumer that trims or lowercases silently joins a different swarm; xmldoc calls this out. Also supports `FromBytes`, `FromHex`, `Random`, `FromGuid`.
- `TrackerSignalingClient`: WebSocket tracker protocol client, binary-string latin1 framing is byte-compatible with plain JS WebTorrent peers. Shared socket pool (one connection per `announceUrl` + `peerId`). Reconnect with exponential backoff. Per-room offer/answer routing via `ISignalingRoomHandler`.
- `RtcPeerConnectionRoomHandler`: default room handler with an `IRTCPeerConnection` pool. Events `OnPeerConnection`, `OnDataChannel`, `OnPeerDisconnected`, `OnPeerConnectionCreated`.
- `BinaryJsonSerializer`: latin1-safe JSON helper for binary fields over WebSocket.

### Pairs with a new `SpawnDev.RTC.Server` NuGet package

- `TrackerSignalingServer` + `app.UseRtcSignaling("/announce")` extension let any ASP.NET Core app host a WebTorrent-compatible tracker in one line.
- Also available as a standalone executable + Docker image via `SpawnDev.RTC.ServerApp`.

### Legacy `RTCTrackerClient` removed

- Deleted in favour of `TrackerSignalingClient`. Consumers migrate by changing the type name and calling `Subscribe(room, handler)` + `AnnounceAsync(room, options)`.

### Consumers migrated

- `SpawnDev.RTC.Demo/Pages/ChatRoom.razor` (adopted `IAsyncDisposable`, preserves `OnPeerConnectionCreated` for `OnTrack` wiring).
- `SpawnDev.RTC.DemoConsole/ChatMode.cs`.
- `SpawnDev.RTC.WpfDemo/MainWindow.xaml.cs` (plus new `WpfVideoRenderer.cs` completing the MultiMedia integration from 1.0.1).
- `PlaywrightMultiTest`: 3 new `Signaling.*` integration tests (`Signaling.Embedded_TwoPeers`, `Signaling.Live_OpenWebTorrent`, `Signaling.CrossPlatform_BrowserDesktop`) plus `Signaling.RoomIsolation`.

### SipSorcery fork

- `NetServices` static constructor guarded against `PlatformNotSupportedException` on Blazor WASM (`NetworkChange.NetworkAddressChanged` subscription wrapped in try/catch). Ships the earlier 1.0.1-rc.1 fix.
- `WaitForIceGatheringToComplete` option on `RTCOfferOptions` / `RTCAnswerOptions` for synchronous SDP gathering on Desktop (required for non-trickle signaling scenarios).

### Tests

- Full RTC PlaywrightMultiTest suite: 253 / 0 / 0.
- `Signaling.*` filter: 8 / 8 (includes `Signaling.RoomIsolation` asserting peers in one room never appear in another room's announce response).

## 1.0.0 (2026-04-15)

Initial release. Built from scratch in a single day.

### Features
- Full W3C WebRTC API on browser (Blazor WASM) and desktop (.NET)
- Data channels: string, binary, zero-copy JS types (ArrayBuffer, TypedArray, Blob, DataView)
- Media streams: getUserMedia, getDisplayMedia, tracks, enable/disable, clone
- Transceivers: addTransceiver, direction control, getTransceivers
- ICE: trickle, restart, candidate gathering, STUN/TURN configuration
- SDP: offer/answer, implicit SetLocalDescription (perfect negotiation)
- Stats: GetStats with candidate-pair, transport stats
- DTMF: InsertDTMF, ToneBuffer
- Transport abstractions: DTLS, ICE, SCTP
- Configuration: BundlePolicy, IceTransportPolicy, IceCandidatePoolSize
- RTCTrackerClient: serverless signaling via WebTorrent tracker protocol (removed in 1.1.0-rc.1; replaced by `SpawnDev.RTC.Signaling.TrackerSignalingClient`)
- RTCSignalClient: custom WebSocket signal server client (removed in 1.1.0-rc.3; replaced by `SpawnDev.RTC.Signaling.TrackerSignalingClient`)
- Signal server: standalone + embedded in test infrastructure (removed in 1.1.0-rc.3; replaced by `SpawnDev.RTC.Server` + `SpawnDev.RTC.ServerApp`)

### Demos
- Browser ChatRoom: video/audio/text conference with swarm signaling
- WPF desktop ChatRoom: text chat with peer list
- Console chat: text-only via tracker
- All demos serverless (openwebtorrent tracker, no server deployment)

### Testing
- 204 tests, 0 failures
- Pixel-level video verification (red, blue, split-screen spatial)
- SHA-256 data integrity verification
- Cross-platform desktop-to-browser via embedded signal server AND tracker
- Live openwebtorrent tracker integration test
- 5 simultaneous peer pairs stress test
- 256KB max payload, 100-message burst, 20 channel lifecycle

### SipSorcery Fork
- SRTP profiles restricted to 3 browser-compatible (AES-128-GCM, AES-256-GCM, AES128-CM-SHA1-80)
- TFMs trimmed to net48/net8.0/net9.0/net10.0

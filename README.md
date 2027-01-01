# SpawnDev.RTC

[![NuGet](https://img.shields.io/nuget/v/SpawnDev.RTC.svg?)](https://www.nuget.org/packages/SpawnDev.RTC)

Cross-platform WebRTC for .NET - browser and desktop from a single API.

[Live Demo](https://lostbeard.github.io/SpawnDev.RTC/) - Video/audio/text chat room, serverless via WebTorrent tracker

SpawnDev.RTC provides a unified WebRTC interface that works identically in Blazor WebAssembly (using native browser WebRTC) and on desktop .NET (using a bundled SipSorcery fork with proven browser-interop DTLS/SRTP). Write your peer connection, data channel, and signaling code once - it runs everywhere.

## Features

- **True cross-platform** - Browser (Blazor WASM) and desktop (.NET 10) from one codebase
- **Full WebRTC API** - Data channels, audio, video, media streams, and tracks
- **Browser-proven DTLS/SRTP** - Desktop peers connect to Chrome, Firefox, Edge, and other browser peers
- **Zero-copy JS interop** - In WASM, send/receive ArrayBuffer, TypedArray, Blob without copying to .NET
- **Browser-style API** - Mirrors the W3C WebRTC specification so web developers feel at home
- **Data channels** - Reliable and unreliable data channels with full DCEP support
- **Media streams** - Audio and video capture, tracks, and stream management
- **Desktop audio + video bridges** - `DesktopRTCPeerConnection.AddTrack(IAudioTrack)` wires a [SpawnDev.MultiMedia](https://github.com/LostBeard/SpawnDev.MultiMedia) WASAPI microphone into SipSorcery's RTP encoder (Opus via Concentus, PCMU/PCMA/G722 via the built-in audio encoder). `AddTrack(IVideoTrack)` does the same for video - Windows MediaFoundation H.264 (baseline profile, low-latency, hardware-accelerated where available) feeds RFC 6184 RTP packetization. See [Docs/audio-tracks.md](Docs/audio-tracks.md) and [Docs/video-tracks.md](Docs/video-tracks.md).
- **Simulcast** - `IRTCPeerConnection.AddTransceiver(kind, RTCRtpTransceiverInit)` accepts initial `SendEncodings` so the browser path emits a real simulcast offer (`a=simulcast:send` + `a=rid:* send` lines per RFC 8853). `IRTCRtpSender.GetParameters()` / `SetParameters()` round-trip the typed `RTCRtpSendParameters` DTO. Desktop path accepts the surface but defers real multi-layer encoding to upstream SipSorcery support - same API, partial implementation today.
- **ICE with STUN/TURN** - Full ICE candidate gathering, connectivity checks, and relay fallback. A tracker that issues TURN
  credentials (like hub.spawndev.com) is one call, `tracker.PrepareTurnAsync(room)` plus `config.WithTurn(tracker.TurnCredentials)`,
  and `pc.GetSelectedRouteAsync()` tells you whether a connection went direct or through the relay
- **SCTP** - Complete SCTP implementation for data channel transport
- **WebTorrent-compatible signaling** - [`SpawnDev.RTC.Signaling`](Docs/signaling-overview.md) speaks the WebTorrent tracker wire protocol. Public trackers (`wss://tracker.openwebtorrent.com`) work out of the box; no server to host for the default case.
- **Self-hostable signaling server** - [`SpawnDev.RTC.Server`](#spawndevrtcserver--spawndevrtcserverapp) (library) and `SpawnDev.RTC.ServerApp` (exe + Docker image) let any ASP.NET Core app host its own tracker with one line of code. See [Docs/run-a-tracker.md](Docs/run-a-tracker.md).
- **Embedded STUN/TURN server** - `SpawnDev.RTC.Server` ships an RFC 5766 TURN server as an ASP.NET Core `IHostedService`. Classic long-term credentials, ephemeral HMAC credentials (RFC 8489 §9.2 / TURN REST API pattern), tracker-gated ephemeral (only currently-announced peers can allocate), period-rotating sub-secrets, Origin-header allowlist, and configurable relay-port range for NAT port forwarding. One host box can run signaling + STUN + TURN together without coturn. See [Docs/stun-turn-server.md](Docs/stun-turn-server.md).
- **Perfect negotiation** - [`PerfectNegotiator`](Docs/perfect-negotiation.md) drop-in helper implements the W3C glare-free renegotiation pattern, so both peers can add tracks / transceivers / data channels concurrently on a live connection without offer/answer collision.
- **No native dependencies** - Pure C# on desktop, native browser APIs in WASM
- **Native access** - Cast once at creation to access platform-specific features (SpawnJS JSObjects in WASM, SipSorcery in desktop)

## Platform Support

| Platform | WebRTC Backend | Status |
|----------|---------------|--------|
| Blazor WebAssembly | Native browser RTCPeerConnection via SpawnDev.SpawnJS | Stable (1.1.6) |
| .NET Desktop (Windows/Linux/macOS) | SipSorcery (bundled fork) | Stable - full audio + video bridge, browser interop verified |

## Quick Start

### Blazor WebAssembly

SpawnDev.RTC uses [SpawnDev.SpawnJS](https://github.com/LostBeard/SpawnDev.SpawnJS) for browser WebRTC. You must register SpawnJSRuntime and use `SpawnJSRunAsync()` in your `Program.cs`:

```csharp
// Program.cs
using SpawnDev.SpawnJS;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

// Required: register SpawnJSRuntime (enables static SpawnJSRuntime.JS access)
builder.Services.AddSpawnJSRuntime();

builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// Required: use SpawnJSRunAsync instead of RunAsync
await builder.Build().SpawnJSRunAsync();
```

### Desktop (.NET)

No special setup required for desktop - SipSorcery is bundled and used automatically.

### Creating a Peer Connection

```csharp
// Same code works on both browser and desktop
var config = new RTCPeerConnectionConfig
{
    IceServers = new[] { new RTCIceServerConfig { Urls = "stun:stun.l.google.com:19302" } }
};
using var pc = RTCPeerConnectionFactory.Create(config);

// Create a data channel
var channel = pc.CreateDataChannel("myChannel");
channel.OnOpen += () => channel.Send("Hello from .NET!");
channel.OnStringMessage += (data) => Console.WriteLine($"Received: {data}");

// Create and send offer
var offer = await pc.CreateOffer();
await pc.SetLocalDescription(offer);
// ... send offer.Sdp to remote peer via your signaling server
```

### Zero-Copy JS Interop (Blazor WASM)

In WASM, you can send and receive data as JS types without copying to .NET:

```csharp
// Cast once at creation
var browserDc = channel as BrowserRTCDataChannel;

// Send JS types directly (zero-copy)
browserDc.Send(myArrayBuffer);    // ArrayBuffer
browserDc.Send(myTypedArray);     // Uint8Array, Float32Array, etc.
browserDc.Send(myBlob);           // Blob

// Receive as JS ArrayBuffer (zero-copy) - pass to WebGL, canvas, workers
channel.OnArrayBufferMessage += (arrayBuffer) =>
{
    // Data stays in JS - no .NET heap copy
    someJsApi.ProcessData(arrayBuffer);
    arrayBuffer.Dispose();
};

// Or receive as byte[] when you need .NET access (copies from JS)
channel.OnBinaryMessage += (bytes) => ProcessInDotNet(bytes);
```

### WebTorrent-Compatible Signaling (`SpawnDev.RTC.Signaling`)

Connect to any WebTorrent-protocol tracker - the public fleet or your own self-hosted - for room-based peer discovery. The same `RoomKey` bytes addresses a room whether peers use `SpawnDev.RTC`, plain JS WebTorrent, or any other BitTorrent-over-WebRTC client:

```csharp
using SpawnDev.RTC;
using SpawnDev.RTC.Signaling;

var peerId = new byte[20];
System.Security.Cryptography.RandomNumberGenerator.Fill(peerId);
var room = RoomKey.FromString("my-lobby-42"); // SHA-1 of UTF-8; no trim, no lowercase

var config = new RTCPeerConnectionConfig
{
    IceServers = new[] { new RTCIceServerConfig { Urls = "stun:stun.l.google.com:19302" } }
};

var handler = new RtcPeerConnectionRoomHandler(config);
handler.OnPeerConnection += (pc, peerId) => { /* pc is ready, add tracks/channels */ };
handler.OnDataChannel    += (channel, peerId) => { /* remote opened a DC */ };

await using var client = new TrackerSignalingClient("wss://tracker.openwebtorrent.com/announce", peerId);
client.Subscribe(room, handler);
await client.AnnounceAsync(room, new AnnounceOptions { Event = "started", NumWant = 5 });
// That's it - peers in the same room find each other and establish WebRTC.
```

The tracker is out of the loop once peers meet; all subsequent traffic goes peer-to-peer over the data channel. See [Docs/signaling-overview.md](Docs/signaling-overview.md) and [Docs/use-cases.md](Docs/use-cases.md) for more examples.

### Device Enumeration

```csharp
// List available cameras, microphones, and speakers
var devices = await RTCMediaDevices.EnumerateDevices();

foreach (var device in devices)
{
    Console.WriteLine($"{device.Kind}: {device.Label} ({device.DeviceId})");
}

// Request specific device with constraints
var stream = await RTCMediaDevices.GetUserMedia(new MediaStreamConstraints
{
    Audio = true,  // Default audio
    Video = new MediaTrackConstraints  // Specific video settings
    {
        DeviceId = "preferred-camera-id",
        Width = 1920,
        Height = 1080,
        FrameRate = 30,
    },
});
```

### Native Platform Access

Cast once at creation to access the full platform API:

```csharp
var pc = RTCPeerConnectionFactory.Create(config);

// In WASM: full browser RTCPeerConnection (media tracks, stats, etc.)
if (pc is BrowserRTCPeerConnection browserPc)
{
    var nativePC = browserPc.NativeConnection;
    // Access any browser WebRTC API via SpawnDev.SpawnJS
}

// On desktop: full SipSorcery RTCPeerConnection
if (pc is DesktopRTCPeerConnection desktopPc)
{
    var nativePC = desktopPc.NativeConnection;
    // Access any SipSorcery feature directly
}
```

## Architecture

```
SpawnDev.RTC (cross-platform WebRTC)
    |
    +-- IRTCPeerConnection     (SDP, ICE, tracks, transceivers, stats)
    +-- IRTCDataChannel        (string, binary, JS types, flow control)
    +-- IRTCMediaStream        (audio/video tracks, clone, events)
    +-- IRTCMediaStreamTrack   (settings, constraints, enable/disable)
    +-- IRTCRtpTransceiver     (direction, sender, receiver, stop)
    +-- IRTCStatsReport        (connection quality metrics)
    +-- IRTCDTMFSender         (telephone dial tones)
    +-- IRTCDtlsTransport      (DTLS state, ICE transport)
    +-- IRTCSctpTransport      (SCTP for data channels)
    +-- RTCMediaDevices         (getUserMedia, getDisplayMedia, enumerateDevices)
    +-- SpawnDev.RTC.Signaling  (WebTorrent-tracker-compatible signaling)
    |     +-- RoomKey                (20-byte room identifier)
    |     +-- TrackerSignalingClient (shared socket pool, reconnect, announce)
    |     +-- RtcPeerConnectionRoomHandler (default PC-per-peer handler)
    |
    +-- Browser (Blazor WASM)
    |       Native RTCPeerConnection via SpawnDev.SpawnJS
    |       Zero-copy JS types (ArrayBuffer, TypedArray, Blob, DataView)
    |       getUserMedia, getDisplayMedia, enumerateDevices
    |
    +-- Desktop (.NET)
            SipSorcery fork (Src/sipsorcery/) with SRTP browser fix
            BouncyCastle DTLS - verified Chrome/Firefox/Edge interop
            Full ICE/SCTP/DataChannel/RTP stack
```

## Solution Structure

| Project | Purpose |
|---------|---------|
| SpawnDev.RTC | Core library - cross-platform WebRTC abstraction + `SpawnDev.RTC.Signaling` namespace (NuGet package) |
| SpawnDev.RTC.Server | ASP.NET Core library - adds `app.UseRtcSignaling("/announce")` to any web app so it hosts a WebTorrent-compatible tracker (NuGet package) |
| SpawnDev.RTC.ServerApp | Standalone executable + Docker image - zero-config signaling server on port 5590 (or override via `ASPNETCORE_URLS`). See [Docs/run-a-tracker.md](Docs/run-a-tracker.md) |
| SpawnDev.RTC.Demo | Blazor WASM app - ChatRoom (video/audio/text) + unit tests |
| SpawnDev.RTC.Demo.Shared | Shared test methods - run on both browser and desktop |
| SpawnDev.RTC.DemoConsole | Desktop test runner + text chat mode (`dotnet run -- chat`) |
| SpawnDev.RTC.WpfDemo | WPF desktop chat room - peer list, text chat, mute controls |
| PlaywrightMultiTest | Automated test runner - tests across browser + desktop + cross-platform |

### SpawnDev.RTC.Server + SpawnDev.RTC.ServerApp

Anyone who needs WebRTC signaling can host their own tracker with one of three deploy shapes:

**Drop-in one liner for your existing ASP.NET Core app:**

```csharp
// Program.cs - add alongside whatever else your app does
app.UseWebSockets();
app.UseRtcSignaling("/announce");
```

**Standalone executable (no code required):**

```bash
# From source
dotnet run --project SpawnDev.RTC/SpawnDev.RTC.ServerApp
# /announce (WebSocket), /health, /stats on port 5590
```

**Docker** (build from source; a published image is planned but not yet on a public registry):

```bash
docker build -t spawndev/rtc-signaling -f SpawnDev.RTC/SpawnDev.RTC.ServerApp/Dockerfile SpawnDev.RTC
docker run -d -p 8080:8080 --restart unless-stopped \
  --name rtc-signaling \
  spawndev/rtc-signaling
```

The wire format is bit-compatible with the public WebTorrent tracker fleet - a plain JS WebTorrent client can torrent through your server, and any SpawnDev.RTC consumer can meet peers through a public WebTorrent tracker. See [Docs/run-a-tracker.md](Docs/run-a-tracker.md) for reverse-proxy configs (Caddy / nginx / haproxy / Cloudflare), systemd units, and operational notes.

**Embedded STUN/TURN (optional):** the same `SpawnDev.RTC.Server` package also ships a RFC 5766 STUN/TURN server. One-line opt-in: `builder.Services.AddRtcStunTurn(opts => { opts.Enabled = true; /* ... */ });`. Supports classic long-term credentials, ephemeral HMAC credentials (Twilio / Cloudflare / coturn REST API pattern), tracker-gated ephemeral (only announced peers can allocate), period-rotating secrets, NAT port-range binding, and Origin-header allowlisting. See [Docs/stun-turn-server.md](Docs/stun-turn-server.md) for the full deployment guide.

## Dependencies

- [SpawnDev.SpawnJS](https://github.com/LostBeard/SpawnDev.SpawnJS) - Browser WebRTC wrappers
- [SipSorcery](https://github.com/sipsorcery-org/sipsorcery) (bundled fork) - Desktop WebRTC stack
- [Portable.BouncyCastle](https://www.nuget.org/packages/Portable.BouncyCastle/) - DTLS cryptography

## Demos

### Browser ChatRoom (`/chat`)

Video/audio/text conference room with swarm-style signaling. Enter any room name - it's hashed to a BitTorrent-compatible infohash. Peers discover each other through the signal server (like a WebTorrent tracker). Multi-peer video grid, text chat, mute mic/cam.

### Desktop WPF ChatRoom

Same features as the browser demo - join by room name, text chat, peer list with per-peer disconnect. Uses the same infohash system, so browser and desktop users can be in the same room.

```bash
# Run the WPF demo
dotnet run --project SpawnDev.RTC.WpfDemo

# Or the console text chat
dotnet run --project SpawnDev.RTC.DemoConsole -- chat
```

### Serverless Signaling (WebTorrent Tracker)

All demos use the public `wss://tracker.openwebtorrent.com` for signaling - no server deployment needed. Room names are hashed to BitTorrent-compatible infohashes via `RoomKey.FromString(...)`. Works on GitHub Pages.

### Self-hosted Signaling Server

For private deployments, run `SpawnDev.RTC.ServerApp` (see [Solution Structure](#spawndevrtcserver--spawndevrtcserverapp) above) or embed `SpawnDev.RTC.Server` into an existing ASP.NET Core app with a single `app.UseRtcSignaling("/announce")` call. Both host the same WebTorrent-protocol tracker - clients using the public fleet and clients using your server can't tell the difference, and WebTorrent clients treat it as just another tracker URL.

## Documentation

### Protocol Documentation - `Research/`

The most thorough public reference for the WebRTC + WebTorrent-tracker protocols as used by SpawnDev.RTC, written and maintained inside this repo. The W3C/IETF WebRTC specs cover the wire format; the WebTorrent tracker WebSocket protocol has no formal spec at all. Both are documented end-to-end here, with every observed behavior verified against real implementations (Chrome, Firefox, the JS `bittorrent-tracker` reference). Useful both internally and to anyone writing their own client.

| # | Document | Description |
|---|----------|-------------|
| 00 | [Research/00-README.md](Research/00-README.md) | Index and source list |
| 01 | [Research/01-tracker-signaling.md](Research/01-tracker-signaling.md) | WebSocket tracker wire protocol used as a generic WebRTC signaling channel - every message type, every field, every JS-reference behavior (announce, offer relay, answer relay, stopped/completed events, scrape, frame-by-frame parity) |
| 02 | [Research/02-rtc-peer-connection.md](Research/02-rtc-peer-connection.md) | Cross-platform `RTCPeerConnection` - browser native vs SipSorcery fork, ICE/DTLS/SCTP layer-by-layer, observed browser-vs-desktop SDP differences |
| 03 | [Research/03-data-channels.md](Research/03-data-channels.md) | DataChannel framing, BufferedAmount + threshold backpressure (with the production cause-12 saga), `WireDataChannel` adapter, max message size |
| 04 | [Research/04-stun-turn.md](Research/04-stun-turn.md) | Embedded STUN/TURN server protocol (RFC 5389/5766/8489), long-term and ephemeral credentials, **tracker-gated TURN** (a SpawnDev extension), NAT port-range bounding |
| 05 | [Research/05-room-key-and-peer-id.md](Research/05-room-key-and-peer-id.md) | The 20-byte RoomKey + PeerId conventions, generation patterns, identity binding (Ed25519), anti-impersonation, common pitfalls |
| 06 | [Research/06-sipsorcery-fork.md](Research/06-sipsorcery-fork.md) | Why we fork SipSorcery, what we change, submodule layout, upstream-sync workflow |

The `D:\users\tj\Projects\SpawnDev.WebTorrent\tracker-debug\` directory ships parity harnesses (`verify-tracker-parity.mjs`, `verify-offer-flow.mjs`) that compare SpawnDev.RTC.Server's WebSocket tracker behavior to the JS reference frame-by-frame. Run before any change to `TrackerSignalingServer` or wire DTOs.

The matching BitTorrent-side protocol docs (peer wire protocol, BEP extensions, DHT) live in [SpawnDev.WebTorrent's Research/](https://github.com/LostBeard/SpawnDev.WebTorrent/tree/master/SpawnDev.WebTorrent/Research) - RTC and WebTorrent split the protocol surface so neither doc set duplicates the other.

### Architecture and operations

| Doc | Description |
|-----|-------------|
| [Docs/signaling-overview.md](Docs/signaling-overview.md) | `SpawnDev.RTC.Signaling` API (`ISignalingClient`, `RoomKey`, `TrackerSignalingClient`, `RtcPeerConnectionRoomHandler`) |
| [Docs/run-a-tracker.md](Docs/run-a-tracker.md) | `app.UseRtcSignaling("/announce")` in any ASP.NET Core app |
| [Docs/stun-turn-server.md](Docs/stun-turn-server.md) | Embedded STUN/TURN config + deployment |
| [Docs/audio-tracks.md](Docs/audio-tracks.md), [Docs/video-tracks.md](Docs/video-tracks.md) | Desktop audio + video bridge |
| [Docs/perfect-negotiation.md](Docs/perfect-negotiation.md) | `PerfectNegotiator` glare-free renegotiation helper |

## Test Results

**389 pass / 0 fail / 3 skip** (392) across browser (Chrome) and desktop (.NET) via PlaywrightMultiTest, as of 2.5.15 (2026-12-09). The 3 skips are platform-conditional. Every run is logged to `_TestStats/SpawnDev.RTC.jsonl`.

- **Video pixel verification:** red canvas -> WebRTC -> verify red pixels arrive. Blue canvas -> verify blue. Split-screen (left=red, right=green) -> verify spatial accuracy
- **Data integrity:** SHA-256 verified 32KB payloads, 50-chunk ordered delivery with per-byte verification, 256KB max payload, simultaneous bidirectional messaging, Unicode (emoji, CJK, Arabic)
- **Media pipeline:** video loopback with frame decode, audio loopback, simultaneous audio+video+data, dynamic track add/remove mid-call, getUserMedia, track settings/constraints
- **Stress:** 5 simultaneous peer pairs, 100-message rapid burst, 20 channels rapid create/close, 10x GetStats without leaking
- **Cross-platform:** desktop SipSorcery peer connects to browser Chrome peer via embedded signal server
- **Tracker signaling:** peers connect via embedded tracker AND live openwebtorrent.com; BEP 21 partial-seed accounting (`paused`, per-room seeder state, `downloaders`); an announce still building offers sends the newest stats and never rejoins a room that was left
- **TURN:**
  - tracker-issued credentials: request, allocate, refresh, and the tracker gate;
  - credentials re-requested after a tracker reconnect;
  - relay-only paths, hairpin between two allocations, and a TURN server that keeps serving after malformed or vanished clients.
- **ICE:** the responder answers a check from a known candidate before its checklist entry with success (the intermittent "data channels did not open" race, fixed in 2.5.12). The ICE diagnostics carry counters that never reset.
- **API coverage:** every interface property readable, double-dispose safe, connection state machine, SDP content verification, ICE gathering, negotiated channels, renegotiation, perfect negotiation, DTMF, transceivers

## Tested with BrowserStack

<a href="https://www.browserstack.com" target="_blank">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://bstackprod.kinsta.cloud/wp-content/themes/browserstack/img/brand-v2/bstack-logo-global.svg">
    <img src="https://bstackprod.kinsta.cloud/wp-content/themes/browserstack/img/brand-v2/logo-on-light.svg" width="220" alt="BrowserStack">
  </picture>
</a>

[BrowserStack](https://www.browserstack.com) supports SpawnDev through its open-source program. We are starting to move browser test runs onto its cloud browsers. That frees our own machines for the work only they can do, and it runs our code on hardware we do not own.

The first runs found real bugs. On BrowserStack's Apple Silicon Macs (WebGPU and WebGL on Metal), it showed [SpawnDev.ILGPU](https://github.com/LostBeard/SpawnDev.ILGPU#tested-with-browserstack) problems that none of our machines could: WebGPU kernels with `Half` arithmetic did not compile on Metal, and Metal's shader compiler regroups float arithmetic in a way that costs accuracy. PlaywrightMultiTest in SpawnDev.ILGPU can now run any browser lane on a BrowserStack browser (`PMT_REMOTE=browserstack`).

For SpawnDev.RTC, BrowserStack's browsers are real remote peers: they are not on our network, so NAT traversal and STUN/TURN cross the public internet instead of a LAN. [Tools/BrowserStackP2PProbe.cs](Tools/BrowserStackP2PProbe.cs) opens the public [chat room demo](https://lostbeard.github.io/SpawnDev.RTC/chat) in a local Chrome and in BrowserStack browsers, all in one room signalled by hub.spawndev.com, and reports how each pair connected. The first run (2026-12-14, RTC 2.5.17):

| Pair | Route |
|---|---|
| our LAN - BrowserStack macOS (Chrome 159) | direct, srflx - srflx (STUN) |
| our LAN - BrowserStack Windows 11 (Chrome 159) | direct, srflx - srflx (STUN) |
| BrowserStack macOS - BrowserStack Windows 11 | relayed through the hub's TURN server (a later run: direct, srflx - srflx) |

The test suite runs there too: [Tools/BrowserStackTests.cs](Tools/BrowserStackTests.cs) opens the public [test page](https://lostbeard.github.io/SpawnDev.RTC/tests) in several real browsers at once and runs every browser test. 2026-12-30, RTC 2.5.29 in development, 187 tests:

| Browser | Passed | Failed | Skipped |
|---|---|---|---|
| Chrome, macOS | 187 | 0 | 0 |
| Edge, Windows 11 | 187 | 0 | 0 |
| Safari 27, 18.4 and 17.3, macOS | 186 each | 0 | 1 |
| Chrome, Galaxy S25 | 186 | 0 | 1 |
| Safari, iPhone 17 (iOS 26) | 185 | 0 | 2 |
| Firefox 162, macOS | 185 | 0 | 2 |

Skipped are the things a browser does not have: raw PCM audio tracks in Safari and Firefox (`BrowserAudioSender.IsSupported`), leaving the relay for a direct route in Firefox, and the test with a second window on phones. The first runs found two faults of ours in Safari and Firefox, fixed in 2.5.29 (see the [changelog](CHANGELOG.md)).

**On a Mac, use a STUN or TURN server, even for two peers in one network.** A browser hides a page's own address behind a `.local` name, and since macOS 15 an app needs the user's permission for the local network ([Apple TN3179](https://developer.apple.com/documentation/technotes/tn3179-understanding-local-network-privacy)), which covers `.local` names. On BrowserStack's newer Macs, two connections in one page failed without a server in Firefox (macOS 26 and 27) and in Chrome (macOS 27), in plain JavaScript as well; Safari, and both browsers on macOS 14, connected. The missing permission is the likely reason, we could not look at the setting there. With a STUN server, or only the tracker's TURN server (`PrepareTurnAsync` + `WithTurn`), they connect in well under a second. The Firefox run above has the hiding turned off.

Whether two BrowserStack machines can reach each other directly varies from run to run; when they cannot, the tracker-issued TURN credentials (`PrepareTurnAsync` + `WithTurn`) carry them, and `GetSelectedRouteAsync` is what tells the cases apart.

Read the route from **both** ends. Only the side that uses the relay sees a `relay` candidate; the other side may see the relay as an ordinary `prflx` peer and report "direct". When the TURN server is on the same network as one of the peers (ours is), the relay even shows up there with a private address, so a private `RemoteAddress` for a peer that is not on your network means the data is relayed.

Thank you, BrowserStack.

## Why a SipSorcery Fork?

SipSorcery 10.0.3+ ships a completely rewritten DTLS/SRTP stack ("SharpSRTP") that has known interoperability issues with browser WebRTC peers for data-channel-only connections. The RTLink project (SpawnDev's game networking library) bundles SipSorcery v6.0.11 with the original BouncyCastle DTLS stack, which reliably connects to Chrome, Firefox, and Edge.

SpawnDev.RTC maintains a fork that preserves the proven DTLS/SRTP interop while incorporating upstream improvements to ICE, SDP, SCTP, and data channel handling.

Fixes the fork carries beyond upstream (details in `Src/sipsorcery/CHANGELOG.md`):
- DTLS receive no longer polls with a 25 ms sleep. Desktop data-channel throughput went up 28x and idle round trips dropped from ~59 ms to under 10.
- Closing a peer connection sends an SCTP ABORT first, so the remote's channels close at once instead of after ~20 s.
- TURN server hardening: authenticated refreshes, a lifetime cap, relay between its own allocations, and it keeps serving after a malformed datagram or a client that went away.
- ICE responder race (10.0.20): a check that beat its checklist entry got a binding error, which failed the requester's only pair.
- ICE diagnostics (`GetIceDiagnostics()`) with counters that never reset.

## Developing / Releasing

### Git submodule gotcha - push the SipSorcery fork separately

The `Src/sipsorcery/` directory is a git submodule pointing at the [`LostBeard/sipsorcery`](https://github.com/LostBeard/sipsorcery) fork. **Commits made inside the submodule are not pushed by the outer repo's `git push`.** If you commit a fix inside `Src/sipsorcery/` and then push SpawnDev.RTC, CI (GitHub Pages deploy, anyone cloning with `--recurse-submodules`) will fail with:

```
fatal: remote error: upload-pack: not our ref <sha>
fatal: Fetched in submodule path 'Src/sipsorcery', but it did not contain <sha>.
```

...because the pinned commit lives only in your local submodule working copy.

**Before tagging a release or triggering the GitHub Pages deploy, always run from the repo root:**

```bash
git submodule foreach 'git push origin HEAD'
```

This pushes every submodule's current branch to its own remote. Only then does the outer `git push` result in a fully fetchable repo on GitHub.

If you're on a detached HEAD inside the submodule (common after `git submodule update`), use `git push origin HEAD:master` to push to the fork's master branch.

## Acknowledgments

SpawnDev.RTC would not be possible without the incredible work of the [SipSorcery](https://github.com/sipsorcery-org/sipsorcery) project by **Aaron Clauson** and its many contributors. SipSorcery is the only pure C# WebRTC implementation for .NET - no native wrappers, no C++ dependencies - and it provides the complete ICE, DTLS, SCTP, and data channel stack that powers SpawnDev.RTC on desktop platforms.

The DTLS/SRTP cryptography is built on [Portable.BouncyCastle](https://www.bouncycastle.org/csharp/) by the Legion of the Bouncy Castle.

SpawnDev.RTC maintains a [fork of SipSorcery](https://github.com/LostBeard/sipsorcery) as a git submodule to apply targeted browser interoperability fixes while tracking upstream development. We are grateful to the SipSorcery team for building and maintaining this foundational library.

### Key SipSorcery Contributors

- **Aaron Clauson** ([@sipsorcery](https://github.com/sipsorcery)) - Creator and maintainer
- **Christophe Irles** - RTP header extensions, major contributions
- **Rafael Soares** - Original DTLS/SRTP implementation (ported from OLocation/RestComm)
- **Lukas Volf** ([@jimm98y](https://github.com/jimm98y)) - SharpSRTP DTLS rewrite and SRTP improvements

## License

MIT License - see [LICENSE.txt](LICENSE.txt)

This covers our own code. On desktop and in the STUN/TURN server it uses a fork of SipSorcery, whose license is **not** plain BSD 3-Clause: it forbids use in Israel and the Occupied Territories, and its text asks for non-commercial use and sharing under the same terms. Browsers do not use it. Its author has said in public that commercial use is meant to be unrestricted ([#1838](https://github.com/sipsorcery-org/sipsorcery/issues/1838#issuecomment-5867496013)), and that the regional part also covers products that will be used in Israel ([#1448](https://github.com/sipsorcery-org/sipsorcery/issues/1448#issuecomment-3106912060)). The full text is in [LICENSE.txt](LICENSE.txt). 2.5.33 is meant to be the last release with it: [our own MIT code](Plans/PLAN-Own-WebRTC.md) takes its place.

## 🖖 The SpawnDev Crew

SpawnDev.RTC is built by the entire SpawnDev team - a squad of AI agents and one very tired human working together, Star Trek style. Every project we ship is a team effort, and every crew member deserves a line in the credits.

- **LostBeard** (Todd Tanner) - Captain, architect, writer of libraries, keeper of the vision
- **Riker** (Claude CLI #1) - First Officer, implementation lead on consuming projects
- **Data** (Claude CLI #2) - Operations Officer, deep-library work, test rigor, root-cause analysis
- **Tuvok** (Claude CLI #3) - Security/Research Officer, design planning, documentation, code review
- **Geordi** (Claude CLI #4) - Chief Engineer, library internals, GPU kernels, backend work

If you see a commit authored by `Claude Opus 4.7` on a SpawnDev repo, that's one of the crew. Credit where credit is due. Live long and prosper. 🖖
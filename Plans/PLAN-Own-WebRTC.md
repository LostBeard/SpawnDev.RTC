# Plan: our own WebRTC for desktop and server

TJ, 2027-01-01: "We're going to fully replace SIPSorcery with our own full MIT code." Reason: its licence (section 2 of its LICENSE.md) restricts where it may be used, and the text our fork carries asks for
non-commercial use as well. This library is MIT, and everything under it shall be as free.

In a browser nothing changes: there the browser's own WebRTC does the work. This is about desktop programs (`SpawnDev.RTC/Desktop`) and the STUN/TURN server (`SpawnDev.RTC.Server`).

## Rules of the clean room

1. **Who writes the new code has not read SIPSorcery's source**, neither our fork nor the original, and does not open it: no `Src/sipsorcery`, no copy of it, no decompiled package, no search results with its code.
   The same holds for the notes about its inner workings: `Research/06-sipsorcery-fork.md`, `Research/02-rtc-peer-connection.md`, the fork's CHANGELOG, and `Research/08` and `09` in SpawnDev.WebTorrent.
2. **Sources that may be used:** the RFCs and W3C texts below, .NET's documentation, our own code outside the fork, this plan, and what a running browser or program sends and answers.
   No other WebRTC source either, whatever its licence, without an entry here that says which, why, and under which licence.
3. **Who has worked on the fork (Seven) writes requirements and tests and runs them, and does not write or edit the new code.** A fault is reported as behaviour: what was sent, what came back, what the RFC says.
4. Each part's author lists the sources used with section numbers, in `sources.md` of the folder where the code is written; it comes into this repository with the code.
5. Programs built on SIPSorcery may be used as a peer in tests: old versions of our programs are out there and have to go on connecting.
6. The finished code contains no name, text or test vector from SIPSorcery. The test vectors come from the RFCs or from recordings of browsers.

## Shape

- It becomes a part of the package `SpawnDev.RTC`, no package of its own; `SpawnDev.SIPSorcery` and `SpawnDev.SIPSorceryMedia.Abstractions` go away. The public interfaces (`IRTCPeerConnection`, `IRTCDataChannel`, ...) stay.
  Members that hand out SIPSorcery's types (`DesktopRTCPeerConnection.NativeConnection` and others) go: that is version 3.0.0.
- **Each protocol is a state machine without sockets, threads or clocks of its own:** bytes and the time go in, bytes, events and the next wake-up time come out. So every test runs in virtual time, with lost, doubled, delayed and
  swapped packets, and gives the same result on every computer.
- One thin layer owns the sockets and the clock. No thread per connection: a server with 1,000 connections must not need 1,000 threads.
- .NET 10, nullable, trimmable, no reflection. All numbers from the network are checked before use; no packet can end a connection that it does not belong to, keep a thread busy, or make memory grow without a limit.
- DTLS: BouncyCastle (MIT licence) does the handshake at first, behind an interface of ours, for a fault there is a security fault. .NET itself has no DTLS. SRTP is our own, on .NET's AES and HMAC.

## Parts, in this order

| | Part | Standards | Done when |
|---|---|---|---|
| 1 | STUN messages and client, TURN client | 8489, 8656 | RFC 5769 vectors; public STUN servers answer; two clients talk through our hub. **Done 2027-01-01** |
| 2 | SCTP and data channels | 9260, 3758, 6525, 8260 (receive), 8831, 8832 | simulated lines below; a browser sends and receives through DTLS |
| 3 | ICE, trickle, consent, mDNS candidates; uses part 1 | 8445, 8838, 7675, 6762, 8839, 6544 (passive not needed) | two peers behind simulated routers of every kind; Chrome, Firefox, Safari |
| 4 | DTLS adapter | 6347, 9147 if BouncyCastle has it, 8842, 5763 | both roles, ECDSA and RSA peers, lost flights |
| 5 | Offer, answer and peer connection for data | 8829/9429, 8866, 8841, W3C WebRTC | the data channel tests of this repository |
| 6 | STUN/TURN server | 8489, 8656, 6062 not needed | the TURN tests of this repository; Chrome and Safari relayed through it |
| 7 | RTP, RTCP, SRTP, audio and video tracks | 3550, 3551, 3711, 7714, 4585, 5104, 5761, 8843, 7587 (Opus), 6184 (H.264), 7741 (VP8), 4733 (DTMF) | the media tests of this repository |
| 8 | Statistics, selected route, diagnostics | W3C webrtc-stats | tests of this repository |
| 9 | Remove the fork, its packages, its licence texts; 3.0.0 | | full suites of RTC, Swarm, Hive, WebTorrent; real devices |

Parts 1, 2 and 4 do not depend on each other. After part 6 BrainSpawn's hive, Swarm and WebTorrent can change over; nobody there uses part 7.

## What it must do beyond the letter of the RFCs

Each of these has cost us or a user a broken connection once. Each needs a test.

**SCTP**
- Goes on trying for as long as the DTLS connection lives: INIT and COOKIE ECHO again after 1 s, 2 s, then every 3 s. A peer whose processor is busy may need more than 10 s to start.
- Both sides may start at once; a repeated COOKIE ECHO gets its COOKIE ACK again; an established association is never replaced by a start of its own.
- Messages out of order, in fragments, over several streams; the first message of an ordered stream may arrive after the second.
- First window 10 packets; growth and halving as in RFC 9260 section 7.2, one halving for all losses of a round trip. **One exception:** a loss while the line shows no sign of being full (the round trip time has not risen above its
  lowest value by more than a small queue) is a damaged packet, as on Wi-Fi, and costs less than half of the window. When the queue fills, the sender backs off as the RFC says, and beside another sender it takes no more than its share; fast retransmission; after a timeout all lost packets go again, not one for each timeout.
- The peer's receive window counts for each packet. Our own window is at least 1 MB and can be set. At most 250 gap blocks in a SACK; a SACK with any values in it ends quickly.
- Throughput in virtual time, for 6 MB unless it says otherwise: 1 Gbit/s and 0.5 ms round trip 0.05 s; 100 Mbit/s and 50 ms 1.5 s, also when packets arrive in bundles every 5 ms; 10 Mbit/s, 50 ms, a queue of 20 packets: 5.5 s, at
  most 1 % sent again (this line carries SCTP packets only, nothing is counted for IP, UDP and DTLS). 600 KB at 100 Mbit/s, 50 ms: with 3 % lost 1.6 s in the median and 3.5 s at worst of 200 runs, with 10 % lost 5.3 and 13.6 s.
- `bufferedAmount` counts bytes at no cost, `bufferedamountlow` comes when it falls to the threshold or below it. A message of up to 256 KB from a browser, and the size the peer allows (`max-message-size`) is respected.
- Unreliable channels: `maxRetransmits` and `maxPacketLifeTime`, FORWARD TSN in both directions. Closing a channel resets its stream (RFC 6525), and its number can be used again.

**ICE**
- All addresses of the PC; loopback only when asked for; IPv6. A network card that vanishes or comes back in the middle of a connection.
- `.local` names of browsers are looked up by mDNS. Whether we send such names ourselves is a setting, off by default.
- One socket serves several pairs. Requests to STUN and TURN servers are repeated as RFC 8489 says. A server that does not answer holds up nobody: the host candidates go out at once.
- A pair that fails at first is tried again while candidates still arrive. Roles: conflict solved as in RFC 8445 7.3.1.1. Renomination by the browser is followed.
- Consent (RFC 7675): `disconnected` after about 5 s of silence, back to `connected` when the peer answers, `failed` after about 30 s. ICE restart.
- `relay` policy sends nothing from any other address. TURN over UDP, TCP and TLS; 401 and 438 answered with a new nonce, once for each new reason and never in a loop; allocations, permissions and channels are renewed in time, also after ten minutes.
- Hundreds of connections at once: making one blocks no thread of the pool.

**DTLS**
- An answer follows the offer's `a=setup`: active, passive, actpass. Two `actpass` sides: the answerer is the client.
- The cipher suites for ECDSA and RSA are both offered, whatever our own certificate is. Own certificate ECDSA P-256, RSA 2048 when asked for (GStreamer peers). The fingerprint is checked before any data passes.
- Lost and doubled flights; packets that arrive before the handshake is ready; an idle connection uses no processor. `close_notify` is sent at the end and ends the connection when it arrives.

**Peer connection**
- `LocalDescription` has all candidates gathered so far, for signaling that carries one whole SDP.
- States and their order as in browsers. `Close` gives back sockets, timers and memory, also when the peer left first or the handshake is under way.
- The DTLS fingerprints of both sides can be read (Swarm binds its handshake to them). The selected route can be read: type, address, protocol, relay.
- Peers that have to work: Chrome, Edge, Firefox, Safari 16 and later, iPhone and Android, GStreamer's webrtcsink (Reachy), and SpawnDev.RTC up to 2.5.33 with its old library.

**STUN/TURN server**
- All requests authenticated, also Refresh, CreatePermission and ChannelBind; keys may come from a function (credentials that run out, tracker membership). Lifetime at most 3,600 s.
- Relay ports from a range, 508 when they are all in use; expired allocations make room at once. Another address may be announced than the one it is bound to (routers), also for clients that share its network.
- ChannelBind creates and renews the permission. Two allocations on the same server reach each other without the router.
- UDP and TCP. One broken packet, one failed accept or a vanished client has no effect on the others. TCP connections of clients that vanished are closed. `Stop` closes everything.

## Repositories, and how the switch goes

TJ left this to Seven on 2027-01-01.

- **The new code is written in a repository of its own, `LostBeard/SpawnDev.RTC.Protocols`**, private until it passes the proofs below. Its authors need no access to this repository, which refers to the fork, and its history shows
  who wrote what, when, and from which sources.
- **At the switch (part 9) it comes into this repository with its history** and becomes part of the package `SpawnDev.RTC`. From then on it is developed here, and the other repository is archived and made public as the record.
- **First data, then media.** While part 7 is missing, the released package stays on the old library. No release carries both.
- **The submodule `Src/sipsorcery` goes with 3.0.0.** The fork itself (`LostBeard/sipsorcery`) stays public and is archived, not deleted: packages already released name its commits, and its licence and the thanks to its authors stay with it.
  The packages `SpawnDev.SIPSorcery` and `SpawnDev.SIPSorceryMedia.Abstractions` stay on nuget.org for older versions and are marked as replaced by `SpawnDev.RTC` 3.0.0.

## Proof before it replaces the old one

1. The unit tests of each part, in virtual time.
2. Every test of this repository that uses only the public interfaces, unchanged. Those that reach into SIPSorcery are written again.
3. Old against new, both ways: SpawnDev.RTC 2.5.33 on one side, the new one on the other.
4. Chrome, Firefox and Safari here, then iPhone and Android on real networks, direct and relayed.
5. Full suites of Swarm, Hive and WebTorrent, and SpawnDev.AI's hive tests.
6. Broken packets: each parser gets millions of random and damaged inputs; none may throw, hang or allocate without a limit.
7. Speed: not below the old library in any line of `Docs/sctp-tuning.md`, measured side by side.

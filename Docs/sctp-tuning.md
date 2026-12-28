# SCTP Throughput (Desktop)

Desktop data channels in SpawnDev.RTC run on our SipSorcery fork (`LostBeard/sipsorcery`, package `SpawnDev.SIPSorcery`). In a browser its own WebRTC does the work and nothing here applies.

**Nothing has to be tuned.** Since SpawnDev.RTC 2.5.25 (`SpawnDev.SIPSorcery` 10.0.24) the congestion window decides how much is under way, as in browsers:

| Value | Default | From |
|---|---|---|
| First window | 10 packets | Browsers, RFC 6928 |
| Packets for each acknowledgement (`X_SctpMaxBurst`) | 4 | RFC 4960 6.1, browsers |
| Timeout until there is a round trip time | 500 ms | Browsers |
| Shortest timeout after that | 400 ms | Browsers |
| Receive window | 256 KB | SipSorcery |

The receive window is what limits a long, fast line now: at most 256 KB for each round trip, about 5 MB/s at 50 ms. That is for data a desktop receives; browsers offer 5 MB.

## What was slow before

This page used to recommend a higher `MAX_BURST`, because a transfer between two desktops ran at 0.14 to 0.19 MB/s (measured on 2026-04-23). Two faults were behind that. The DTLS layer looked for packets only every 25 ms; that was fixed on 2026-11-30. And acknowledgements that arrived close together woke the sender once: it sent four packets for all of them and then waited up to 50 ms. That one is fixed in 2.5.25. Between two connections on one computer it makes 26 -> 37 MB/s, and most of the difference on lines that deliver packets in groups.

On a simulated line (`SctpLinkUnitTest` in the fork, virtual time, so the same on every computer):

| Line | 2.5.24 | 2.5.25 |
|---|---|---|
| 1 Gbit/s, 0.5 ms, 6 MB | 0.70 s | 0.05 s |
| 100 Mbit/s, 50 ms, packets delivered every 5 ms (Wi-Fi), 6 MB | 69 s | 1.5 s |
| 100 Mbit/s, 50 ms, evenly spaced, 6 MB | 1.4 s | 1.4 s |
| 10 Mbit/s, 50 ms, queue of 20 packets, 6 MB | 11.0 s, 47 % sent again | 5.3 s, 0.6 % |
| 100 Mbit/s, 50 ms, 3 % lost, 600 KB: median / worst of 200 | 1.5 / 35 s | 1.6 / 3.5 s |
| 100 Mbit/s, 50 ms, 10 % lost, 600 KB: median / worst of 200 | 4.7 / 111 s | 5.3 / 13.6 s |
| 5 packets, 3 % lost: worst of 200 | 33 s | 1.7 s |

With damaged packets on an otherwise empty line the median is up to 13 % longer than before: the old sender took more than its share of a line, at the cost of everything else on it.

## History

- 2.5.25: one burst for each acknowledgement, no copies of packets that are on their way, half the window after a loss, no long wait for the first packet.
- 2.5.24: all lost packets go out again after one timeout.
- 1.1.3: an acknowledgement that arrived while the sender was busy no longer waits for the next 50 ms ([sipsorcery#1560](https://github.com/sipsorcery-org/sipsorcery/pull/1560)).

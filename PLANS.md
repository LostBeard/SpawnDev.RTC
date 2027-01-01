# SpawnDev.RTC: plans

What TJ asked for, with date and state. Read it at the start of a session, add a new wish the same day (also small ones and "not now"), go through it before each release.
Collected on 2026-12-28 from TJ's messages on this PC since 2026-11-27 and from the exported sessions in `_sessions` (from 2026-09-08). Wishes given on another PC
or before that may be missing: add them when they turn up. Technical plans are in `Plans/`.

| Date | Wish | State |
|---|---|---|
| 12-28 | **Current priority: BrainSpawn and the stack it runs on, then SpawnGen.** "UI, ML, P2P, it has to be professional and jaw droppingly powerful"; best performance, second only to quality; nothing sloppy; no Python, no native dependencies such as llama.cpp | **Open, comes first** |
| 09-08 | A fault in SIPSorcery is ours to fix: we use our own fork | Stays a rule |
| 09-08 | SpawnWear, SpawnDev.Reachy and Gemineachy use this library too: think of them when it changes | Stays a rule |
| 12-01 | Short release notes in the packages | Done, stays a rule |
| 12-01 | Change the hub's TURN secret | Done; it is on the server only, not in git |
| 12-07 | Handle the pull request for partial seeds (BEP 21), with care | Done, merged, 2.5.13 |
| 12-13 | Fix the security advisory (CVE-2026-136568) | Done, 2.5.16 |
| 12-14 | README: BrowserStack's logo is hard to read on a dark page; say how BrowserStack helps us | Done |
| 12-14 | Test peer to peer connections with BrowserStack: devices that are not on our network | Done, routes in the README |
| 12-14 | Run browser unit tests on BrowserStack, to test Macs and to free our own PCs | Works since 12-30: `Tools/BrowserStackTests.cs` runs all browser tests of the public demo in real browsers there (Macs, iPhone, Android, Windows), several at once |
| 12-24 | Every SpawnDev package on nuget.org carries the SpawnDev icon (the current one is in SpawnDev.ILGPU) | Done |
| 12-28 | Keep the stats of every test run, so that drift in speed shows: "that is how we know when we are making things worse or better" (passed on by Worf) | Goes on: total and counts were kept, the times of the single tests since 12-28 (`_TestStats/durations`) |
| 12-29 | Fewer releases per day (Hive had four in 24 hours): fixes and features go into the library, then ONE release; what is known to belong in a version goes in before it is out, not into a next one. "Sometimes there is a good reason" | Goes on. 2.5.29 has the fixes of the STUN/TURN server (done, live on the hub) and waits for the list of Hive 0.3.18 (see its PLANS.md) |
| 12-29 | **No releases to nuget.org** "until we have everything ready for BrainSpawn to run with FAST engines on our supported models. Not even BrainSpawn gets another release until we have a LOT more of the work actually in there. We have been releasing too much too fast without actually putting in everything we have planned and it is slowing us down." (to Tuvok, who passed it on) | **In force**, except for the stables of 12-31, which TJ asked for before the speed goal is met (2.5.29 is one of them). The same day TJ widened it to what a solid BrainSpawn release needs (2.5.30). After that: local packages only again until TJ says otherwise |
| 12-31 | "The goal is getting a solid BrainSpawn release out today. So if you need to release to that end, that is what we are here for" | Our part is out: 2.5.30 has the fix for data channels that never open on a busy PC |
| 01-01 | **"We're going to fully replace SIPSorcery with our own full MIT code."** Before that: its licence is too restrictive (non-commercial), and the regional part is political, which TJ likes to avoid. About 2.5.33: "release without asking. This will be our last release with SIPSorcery. They have helped us a lot and me even before this team existed. But we need less restrictive licensing going forward" (to Data) | **Decided, in work.** Plan: `Plans/PLAN-Own-WebRTC.md` |

## Open, found by us

- **The hub's relay has 100 ports for everybody** (01-01, `hub.spawndev.com`, UDP 49200-49299): our own device tests had 99 of them in use, since a client that vanishes keeps its port for 10 minutes. Then a new client got a
  port the router does not forward. Fixed in the source (refused with 508, a warning in the log, tested with Chrome), goes out with the next server package. The hub has 1,000 ports since 01-01 (49200-50199). The router sent all of 49200-49299 to the one port 49200, for a long time; TJ fixed it on 01-01 at about 13:08, each port arrives at its own now (measured from outside). Times of relayed connections from before are not comparable.
- **SpawnDev.RTC.Server: the UDP tracker lost requests when a burst came while the processor was busy** (12-31, `UdpTracker_BrokenPackets_DoNotStopIt` failed once on NV1080 at half its cores). Windows keeps 64 KB for a
  socket; 300 small packets and one of 60,000 bytes fill it, and the next one is dropped (shown without our code: 301 of 302 arrive, with 1 MB all). Fixed in the source after 2.5.30, goes out with the next server package.
- **The DTLS handshake on the desktop is slow when the PC is far overloaded** (12-31, i7-4770, 40 endless loops on 8 threads): 3 to 14 s, and 0.01 to 0.12 s on a free PC. Everything after it took less than a second. Two of
  Swarm's desktop tests (20 s for the channels) failed there with 2.5.29 and with 2.5.30 alike. To find out: does it lose its time to changes between threads, and would a higher priority for the handshake's own thread help?

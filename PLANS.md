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
| 12-29 | **No releases to nuget.org** "until we have everything ready for BrainSpawn to run with FAST engines on our supported models. Not even BrainSpawn gets another release until we have a LOT more of the work actually in there. We have been releasing too much too fast without actually putting in everything we have planned and it is slowing us down." (to Tuvok, who passed it on) | **In force**, except for the stables of 12-31, which TJ asked for before the speed goal is met (2.5.29 is one of them). After that round: local packages only again until TJ says otherwise |

## Open, found by us

- **A desktop connection on a PC whose cores are all busy can stay without data channels** (12-31, i7-4770, beside two builds: none open after 20 s; with the processor free the same tests take 1 to 4 s).
  - Known: both sides said "connected", which the fork sets only after the DTLS handshake. So it is the start of SCTP or of the channels, not ICE or DTLS.
  - Suspect, from reading the code, NOT PROVEN YET: `RTCPeerConnection.InitialiseSctpAssociation` gives SCTP 2 s (`SCTP_ASSOCIATE_TIMEOUT_SECONDS`). When the other side starts its SCTP later than that, `InitialiseSctpTransport`
    closes SCTP for good, and the connection stays "connected" with channels that never open. `SctpAssociation` also gives up by itself after 3 repeats, 1 s apart.
  - To prove it: a unit test in the fork with two connections, where one side's `onconnectionstatechange` handler (it runs before SCTP starts) blocks for 3 s. The channel must open; today it should not.
  - Then the fix: keep trying for as long as the DTLS connection lives. Check first what the browsers (dcsctp) do.
  - Seen beside it, also to be tested: `SendInit` makes its repeat timer only AFTER sending. If the whole SCTP start is done before that line runs, nobody stops the timer, and it closes a working association about 4 s later.

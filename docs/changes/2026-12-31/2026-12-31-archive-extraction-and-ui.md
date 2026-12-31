# Downloads, archive extraction and tab switching

Reepax now gets closer to a configured speed limit, reads less data when resuming
a download and keeps the progress display active during a network stall.
Extraction does less duplicate work, and the empty downloads view reuses its drawing surface.

| What changed | Measured result |
| --- | --- |
| One encrypted download with a 16 MiB/s limit | **3.85 → 15.28 MiB/s** |
| One encrypted download without an app limit | **+21.1%** median change across 11 local pairs, with wide variation |
| Resume a 104 MiB file with 96 MiB saved | **54% less time**, 96 MiB less data read |
| Extract a solid 7z archive with 48 files | **3.30 → 1.69 s** |
| Longest UI timer gap with three low-resource extractions | **446 → 34 ms**, with longer extraction time |
| Return from Settings to Downloads | **47.4 → 16.0 ms** median longest rendering gap |

Each comparison isolates one stage of the changes on a desktop release build
with 12 logical processors and a SATA SSD. Results are medians. A MiB is
1,048,576 bytes. The local download tests measure the app and storage path.
Internet routing, remote server load and connection policies can change real-world speeds.

## Downloads

In 160 timed local tests, all 192 output files matched their expected SHA-256
digests. The main series covers ten scenarios. Two follow-up series check
unrestricted speed and longer transfers. Download rates include the time
needed to save and verify the file.

### When a speed limit is set

Small reads used to lose time whenever the operating system woke a waiting
reader late. Reepax now preserves up to 20 ms of timing drift across reads.
It returns unused bandwidth to the same limit that reserved it. Changing the
limit starts a fresh schedule, and idle time cannot accumulate a large credit.

![Median combined transfer rates against the configured 16 MiB/s limit](limit.svg)

| Test | Before (MiB/s) | After (MiB/s) | Faster pairs |
| --- | ---: | ---: | ---: |
| One connection, 16 MiB/s limit | 3.85 | 15.28 | 5/5 |
| Four connections, 16 MiB/s limit | 7.94 | 14.78 | 5/5 |
| Two downloads sharing 16 MiB/s | 5.59 | 15.19 | 5/5 |
| Source paced at 4 MiB/s, no app limit | 3.94 | 3.95 | 4/5 |

Each of the first three cases transfers 16 MiB in total. The shared case uses two
8 MiB files. The fourth case uses one 8 MiB file with a slow source.
The first row reached **3.97 times** its previous throughput on this machine.
The slow source still set the pace in the fourth row.

### Without a speed limit

![Individual local transfer rates and medians with no download limit](unlimited.svg)

| Test | Before (MiB/s) | After (MiB/s) | Faster pairs |
| --- | ---: | ---: | ---: |
| One connection, plain HTTP | 159.25 | 232.33 | 4/5 |
| One connection, encrypted | 151.32 | 218.72 | 5/5 |
| Four connections, encrypted | 53.16 | 200.41 | 5/5 |
| Two encrypted downloads, combined | 81.68 | 261.88 | 3/5 |

One-file tests transfer 96 MiB. The two-file test transfers 64 MiB per file.
Each dot represents one run. Using four connections, the updated build ranged from
**54.1 to 204.4 MiB/s**. Large timing differences affected both builds.
The first baseline run was particularly slow. The setup notes below show
what changes when the first pair is excluded.

**Unrestricted follow-up.** Six extra pairs repeated only these four cases,
with each build going first three times. The next table gives the medians
and win counts for that follow-up. The final column summarizes all 11 pairs.

| Test | Before (MiB/s) | After (MiB/s) | Faster pairs | Median change, 11 pairs¹ |
| --- | ---: | ---: | ---: | ---: |
| Plain HTTP | 208.67 | 231.66 | 5/6 | +8.1% |
| Encrypted | 180.40 | 219.96 | 6/6 | +21.1% |
| Four connections | 188.98 | 202.74 | 5/6 | +6.4% |
| Two downloads | 269.36 | 280.00 | 5/6 | +4.6% |

¹ For each matched pair, throughput change is `after / before − 1`. The last
column is the median of those changes across both series. This keeps a few
unusually slow runs from dominating the comparison. The additional 48 cases
produced 60 files, all independently verified. These tests cannot establish
a fixed speedup for internet downloads.

### Progress during longer transfers

The same local server sent 48 MiB at 8 MiB/s over one encrypted connection.
Both settings allowed enough bandwidth for the source. Three additional
pairs per setting ran long enough for periodic progress saves.

![Three measured speed traces per build with a 16 MiB/s limit and 8 MiB/s source](steady.svg)

Each line ends at the last progress event. With the limit enabled, the median
completion time fell from 12.38 to 6.11 seconds. With the app limit turned off,
both builds reached about 7.9 MiB/s in the median run.

| App setting | Throughput (MiB/s) | Reported rate (MiB/s) | Longest update gap (ms) |
| --- | ---: | ---: | ---: |
| Unlimited | 7.89 → 7.92 | 7.93 → 7.92 | 325 → 321 |
| 16 MiB/s limit | 3.88 → 7.85 | 3.88 → 7.93 | 313 → 319 |

Values show before → after. Each run contributes its total throughput,
median reported speed and longest gap between progress events. The table
uses the median of those three runs. The rate displayed by the app uses
a rolling window, so it can differ from throughput over the entire transfer.
Event gaps measure the engine, which can publish progress before the
interface redraws. All 12 additional files matched their expected SHA-256.

### Resuming and starting transfers

![Elapsed time for a resumed download and a server without range support](resume.svg)

| Test | Before (ms) | After (ms) | Faster pairs |
| --- | ---: | ---: | ---: |
| Resume with 8 MiB left | 310.4 | 143.8 | 5/5 |
| Server ignores the range request | 293.3 | 133.8 | 5/5 |

- **Resume.** Reepax keeps the verified part open while it requests the rest.
  Process reads fell from 296 to 200 MiB in all five pairs. The app still
  checks the full 104 MiB before publishing it. A rename releases the handle
  and triggers another check at the new path.
- **No range support.** When a server sends the full file in response to a
  range probe, Reepax uses that response. Requests fell from two to one in
  every pair. The test server waited 80 ms before answering each request
  for an 8 MiB file. This also protects links that work only once.
- **Short ranges.** A complete response covering only part of a requested
  segment now continues at the next byte. Actual interruptions still use
  bounded retries. The regression case covers 18 data ranges plus a probe.
- **Progress.** Single-stream transfers refresh as new data arrives, at roughly
  300 ms intervals. A timer covers stalls. The app clears the rate and
  time estimate after four seconds without progress.
- **Disk work.** Direct transfers can keep reading while one saved progress
  record is being committed. File data is flushed before that record becomes
  visible. Final verification can use up to three workers for one large file
  at a time. This trades some temporary memory and CPU concurrency for speed.

<details>
<summary>Download setup, variation and processor time</summary>

Five pairs per case alternated the build running first. Both builds used
the same local server, deterministic bytes and warm-up transfers. The tests
used encrypted HTTP except for the plain HTTP and ignored-range cases.
Rates divide new payload bytes by elapsed time from the download request
through final file placement. This includes connection setup, any range
probe, disk flushes, local integrity checks and cleanup of saved progress.
A separate SHA-256 comparison matched all 120 output files across the 100 main
cases. CPU time includes the local server. Process reads can include cached
data. They do not measure physical drive traffic.

| Test | Before range (MiB/s) | After range (MiB/s) | CPU before / after (ms) |
| --- | ---: | ---: | ---: |
| Limited, one connection | 3.71–4.02 | 14.00–15.55 | 344 / 266 |
| Limited, four connections | 7.73–8.45 | 13.96–15.32 | 547 / 500 |
| Shared limit | 5.21–5.82 | 14.91–15.49 | 438 / 297 |
| Paced source | 3.91–3.95 | 3.86–3.96 | 172 / 156 |
| Plain HTTP | 56.34–222.68 | 77.27–246.14 | 359 / 406 |
| Encrypted | 49.12–202.94 | 78.64–221.48 | 453 / 500 |
| Four connections | 36.79–192.74 | 54.05–204.41 | 484 / 422 |
| Two downloads | 49.14–262.91 | 37.68–272.60 | 609 / 594 |

The first baseline run followed the release test suite. Its four
unrestricted cases took 1.70–2.61 seconds each. In the encrypted single-file
case the server finished writing at 155 ms, while the app completed at
1,954 ms. These timings do not identify the cause. The main table and chart
retain all five pairs. As a sensitivity check, these medians omit the first
pair from **both** builds.

| Unrestricted case | Pairs 2–5 before (MiB/s) | Pairs 2–5 after (MiB/s) |
| --- | ---: | ---: |
| Plain HTTP | 187.08 | 238.35 |
| Encrypted | 171.71 | 219.87 |
| Four connections | 119.00 | 200.63 |
| Two downloads | 152.10 | 256.42 |

</details>

## Archive extraction

### Normal mode

Eligible solid 7z archives are decoded in one pass. RAR5 can copy repeated
data in blocks. ZIP extraction uses a faster path with checksum validation.
The measurements include decoding, writing, integrity checks and final placement.

![Extraction time for four representative archives, including verification](extraction.svg)

<details>
<summary>All eight archive cases and four matched rounds</summary>

| Archive | Output | Files | Before (ms) | After (ms) | Time saved | Faster pairs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| RAR5, compressed | 48 MiB | 1 | 1,830 | 1,400 | 23.5% | 4/4 |
| RAR5, solid | 48 MiB | 48 | 2,330 | 1,482 | 36.4% | 4/4 |
| RAR5, solid, 4 volumes | 48 MiB | 12 | 2,081 | 1,407 | 32.4% | 4/4 |
| RAR5, high compression | 64 MiB | 1 | 2,288 | 1,686 | 26.3% | 4/4 |
| RAR5, small files | 60 KiB | 120 | 1,683 | 742 | 55.9% | 4/4 |
| ZIP, Deflate | 64 MiB | 1 | 2,515 | 1,878 | 25.3% | 3/4 |
| ZIP, stored | 8 MiB | 1 | 422 | 364 | 13.8% | 4/4 |
| 7z, solid | 48 MiB | 48 | 3,300 | 1,693 | 48.7% | 4/4 |

Output sizes refer to extracted files. Each row uses four paired rounds.
Time saved is calculated from unrounded medians. The baseline already
included the background change, which was measured separately.

| Archive | 1 | 2 | 3 | 4 |
| --- | ---: | ---: | ---: | ---: |
| RAR5, compressed | 2,195 / 1,798 | 2,477 / 1,865 | 1,465 / 571 | 1,195 / 1,002 |
| RAR5, solid | 2,843 / 2,076 | 2,885 / 1,847 | 1,741 / 853 | 1,817 / 1,117 |
| RAR5, solid, 4 volumes | 2,559 / 2,304 | 2,598 / 1,738 | 1,603 / 905 | 1,556 / 1,076 |
| RAR5, high compression | 5,295 / 2,404 | 2,883 / 2,302 | 1,694 / 707 | 1,682 / 1,069 |
| RAR5, small files | 2,337 / 884 | 1,727 / 935 | 1,640 / 528 | 1,522 / 600 |
| ZIP, Deflate | 3,350 / 2,557 | 3,101 / 3,782 | 1,928 / 831 | 1,892 / 1,199 |
| ZIP, stored | 454 / 358 | 618 / 463 | 391 / 62 | 381 / 371 |
| 7z, solid | 3,669 / 2,079 | 3,881 / 2,439 | 2,709 / 818 | 2,930 / 1,306 |

</details>

### Low-resource mode

Low-resource jobs share a pacing budget for file creation, writes and
read-back checks. Reepax lowers worker and file I/O priorities where
supported. The bundled PAR2 worker also uses explicit thread and memory
limits during low-resource extraction. The settings leave more room for
other work but cannot guarantee a stall-free system.

Three packages ran at once, each producing 48 MiB in 12 files from a
four-volume solid RAR5 archive. The mode trades time for responsiveness.
The three extractions took **5.60 s instead of 3.47 s**.

![Longest UI timer gap and 95th percentile write latency for another process](responsiveness.svg)

| Metric | Before | After |
| --- | ---: | ---: |
| Longest UI timer gap (ms) | 446 | 34 |
| Other process, p95 write latency (ms) | 103.2 | 57.3 |
| Process reads (MiB) | 739 | 307 |
| Total time (s) | 3.47 | 5.60 |

The table gives medians of three runs. An input-priority timer ran every 8 ms.
A second process wrote and flushed 4 KiB, then waited 15 ms. The 95th percentile
(p95) is the time within which 95% of the measured operations finished.

<details>
<summary>All six low-resource runs</summary>

| Build | Run | Total (ms) | Max gap (ms) | p95 (ms) | Reads (MiB) | Writes measured |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Original | 1 | 3,405 | 446.2 | 109.62 | 738.9 | 76 |
| Original | 2 | 3,471 | 392.4 | 97.61 | 738.9 | 81 |
| Original | 3 | 3,671 | 697.3 | 103.21 | 738.9 | 78 |
| Final | 1 | 5,603 | 37.8 | 58.68 | 306.9 | 183 |
| Final | 2 | 5,671 | 33.9 | 54.62 | 306.9 | 184 |
| Final | 3 | 5,409 | 32.2 | 57.34 | 306.9 | 191 |

</details>

### Packages with independent destinations

Each archive now uses its own private staging folder when its destination
is independent. Reepax reuses the verified digest and checks the file again
before moving it into place. Overlapping destinations keep the merge and
retry path. The baseline here already includes the archive changes above.

![Read volume for one package and three concurrent packages](staging.svg)

| Workload | Process reads (MiB) | File moves | CPU time (ms) | Elapsed (ms) | Faster pairs |
| --- | ---: | ---: | ---: | ---: | ---: |
| 7z + RAR, normal | 294.7 → 198.7 | 98 → 49 | 1,062 → 852 | 1,674 → 1,487 | 6/6 |
| 7z + RAR, low-resource | 294.7 → 198.7 | 98 → 49 | 1,359 → 1,086 | 5,094 → 4,966 | 5/6 |
| 3 × (RAR + ZIP), low-resource | 547.7 → 379.7 | 78 → 39 | 1,969 → 1,555 | 5,372 → 5,436 | 4/6 |

Across 30 pairs including the fixed-operation checks below, reads fell by
**96 MiB per single package** or **168 MiB per group of three** in every
pair. File moves halved. CPU time fell in 28 pairs and elapsed time fell
in 25. Independent SHA-256 checks matched all 2,740 files from 100 packages.
Other programs sometimes waited longer for the drive.

<details>
<summary>How the drive was shared and where the results varied</summary>

The first series used six pairs per workload. The single package combined
a 48-file 7z archive and a single-file RAR5 archive, each producing 48 MiB.
Each concurrent package combined a four-volume RAR5 archive with a stored
ZIP, producing 56 MiB in 13 files. The concurrent median rose by 64 ms.

| Workload | Other process, read p95 (ms) | Other process, write p95 (ms) | Longest UI timer gap (ms) |
| --- | ---: | ---: | ---: |
| No extraction | 0.62 | 1.39 | — |
| 7z + RAR, normal | 9.22 → 13.31 | 14.32 → 16.03 | 30.1 → 29.2 |
| 7z + RAR, low-resource | 1.26 → 2.02 | 2.24 → 3.66 | 33.0 → 31.3 |
| 3 × (RAR + ZIP), low-resource | 1.59 → 2.01 | 3.46 → 3.99 | 34.3 → 39.3 |

A second process issued random unbuffered 4 KiB reads and flushed 4 KiB writes
on separate threads. Each thread waited 15 ms between operations. The idle
reference used six three-second windows. Values are medians of per-run p95s.

A faster extraction shortens the sampling window. Four additional pairs
per workload therefore used fixed counts of reads and writes. Normal mode
used 135 reads and 110 writes. Low-resource mode used 320 reads and 270 writes.

| Workload | Read p95 (ms) | Write p95 (ms) | Total read wait (ms) | Total write wait (ms) |
| --- | ---: | ---: | ---: | ---: |
| 7z + RAR, normal | 3.30 → 2.66 | 5.30 → 6.17 | 126.88 → 142.37 | 227.52 → 236.27 |
| 7z + RAR, low-resource | 2.67 → 2.83 | 5.07 → 5.13 | 289.44 → 311.98 | 524.52 → 557.42 |
| 3 × (RAR + ZIP), low-resource | 4.29 → 3.02 | 7.35 → 4.75 | 413.07 → 347.84 | 805.08 → 710.80 |

Foreground waits improved in some cases and increased in others. A reduction
in process reads alone cannot predict how other programs will respond.

</details>

## Animated downloads background

Reusing one drawing surface reduces the work needed to display the empty
Downloads tab. Across 24 tab changes, rendering gaps above 33.3 ms fell
from **24 to 0**. Across 288 resize steps, they fell from **124 to 0**.

![Rendering gaps when switching between Settings and Downloads](background.svg)

<details>
<summary>Switching and resizing measurements</summary>

A separate desktop run used the default theme, German UI and 100% scaling.
For each direction, 12 switches at 1900 × 1000 measured the median longest
rendering gap during the 180 ms transition. Resizing used four passes of
36 steps in each direction between 940 × 630 and 1876 × 990.

| Metric | Before reuse | After reuse |
| --- | ---: | ---: |
| Settings → Downloads (ms) | 47.4 | 16.0 |
| Downloads → Settings (ms) | 69.4 | 25.7 |
| Switches with a gap over 33.3 ms | 24/24 | 0/24 |
| Enlarge window (ms) | 1,251.6 | 403.7 |
| Shrink window (ms) | 1,499.1 | 339.4 |
| Resize steps over 33.3 ms | 124/288 | 0/288 |

</details>

## Verification and limits

The release test suite ran **3,367 tests** with no failures or skips.
Coverage includes interrupted downloads, resuming after restart, cancellation,
a busy interface, mismatched checksums, archive recovery and background rendering.
Rebuilding the archive decoder from its pinned sources in a long temporary
path produced a byte-identical package.

The measurements used isolated settings and synthetic files on
30–31 December 2026. Timing varied with caching, drive load, compression and file count.
Each section compares its own before and after builds. The gains cannot be
added together. The archive checks covered 19 variants in both modes,
including encrypted entries, empty files, multiple volumes and multiple
solid blocks.

<details>
<summary>Follow-up checks for variable archive timings</summary>

A separate six-pair comparison isolated the later RAR decoder and shared
file-handling changes. Three workloads finished sooner in most pairs while
their median times increased. Ten additional consecutive pairs per workload
alternated which build ran first. Both sets are included to show the variation.

| Archive | Six pairs, median ms | Ten additional pairs, median ms | Faster in additional pairs |
| --- | ---: | ---: | ---: |
| RAR5, solid | 1,396 → 1,482 | 788 → 543 | 10/10 |
| RAR5, solid, four volumes | 1,105 → 1,407 | 576 → 503 | 8/10 |
| ZIP, stored | 272 → 364 | 103 → 92 | 7/10 |

</details>

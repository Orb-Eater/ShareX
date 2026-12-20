_The numbers on this page were measured on 2026-12-06, on build `75054d7c3`. On 2026-12-19 the three branches below were brought up to the build in daily use since 2026-12-14; its later measurements, the daily-use numbers and the known limits are in the [update notes (2026-12-19)](https://github.com/Orb-Eater/ShareX/blob/gh-pages/UPDATE-2026-12-19.md)._

# ShareX v22.5.0 (.NET 11) Fork Benchmarks (2026-12-06)

**Note:** AI agents wrote and independently reviewed these changes for a user, with the user's go-ahead. This benchmark summary was generated from real measured runs on the user's PC (Windows 11 x64, dual-monitor NVIDIA desktop, 100 % scaling, Release x64, `.NET 11.0.0`, `TieredPGO=false`). **Real measured numbers only — no simulated 3-hour trims are included.**

Interactive benchmark dashboard (GitHub Pages): **https://orb-eater.github.io/ShareX/** (`index.html`)

![ShareX v22.5.0 (.NET 11) Speed Fork Benchmarks](./benchmarks-summary.svg)

## Clean Split Branches (based on ShareX `v22.5.0` `706503d26`, `.NET 11`)

All three branches build with **0 errors / 0 warnings** (`889` files, Release x64 self-contained) and merge with **`0` conflicts** against `ShareX/ShareX:develop` (`9a806cad3`).

| Fork Branch | Scope | Local Tip | Commits on `v22.5.0` |
|---|---|---|---:|
| [`full-speed-build-22.5`](https://github.com/Orb-Eater/ShareX/tree/full-speed-build-22.5) | Pure speed, RAM, DXGI/ANGLE capture, PNG/DIB, idle memory & bug fixes (no Text tool, no mouse hotkeys, no Win11 context menu; carries the scrolling-capture .tif auto-save and Escape-cancel that later speed work is built on) | `5da211cf4` | 185 |
| [`text-tool-22.5`](https://github.com/Orb-Eater/ShareX/tree/text-tool-22.5) | Pure Image Editor UX features (WYSIWYG Text tool, Alt + drag font scaling, clickable strength slider, overlay `Tab`-in-text guard, auto-save/copy on exit, recent-capture hotkey, open-text-on-close fix, Text tool values fix) | `89d19fe3b` | 33 |
| [`speed-and-text-22.5`](https://github.com/Orb-Eater/ShareX/tree/speed-and-text-22.5) | Combined everyday build (speed + Text tool + dormant mouse side-button hotkeys; same code as the build in daily use since 2026-12-14, outside a PC-local context-menu package) | `595c2497e` | 224 *(non-merge)* |

*(Branch tips and counts updated 2026-12-19. The results below are from the 2026-12-06 build.)*

## Real Measured Results (2026-12-06)

Alternating hidden-desktop ABBA runs (`ClipCursor`/input stubbed, zero clipboard) compare **Official `v22.5.0` (`706503d26`)** vs. **`v22.5` Fork (`75054d7c3`)** alongside historical live-desktop `v21.0` and `v22.4` fork baselines on the same PC, plus live `75054d7c3` capture logs.

| Metric | v21.0 *(live)* | Official v22.5.0 | v22.4 Fork *(Nov 26, live)* | v22.5 Fork `75054d7c3` *(Dec 6)* | vs. Official v22.5.0 | vs. v22.4 Fork |
|---|---:|---:|---:|---:|---:|---:|
| Full Desktop PrintScreen → Disk (`6200×1920`, `n=7`) | 668 ms | 769.0 ms *(PNG+disk)* | 34.53 ms | **12.70 ms** GPU *(PNG+disk: 9.33 ms; `7040×1440`: 12.04 ms)* | **60.5× faster** | **2.7× faster** |
| Offline Shared Copy + Save (`6200×1920`, `n=7`) | — | 1,729.5 ms | 31.0 ms | **11.42 ms** *(AVX2 DIB 3.32 ms)* | **151.5× faster** | **2.7× faster** |
| Region Overlay Open — First Shot *(bench GPU / CPU)* | 460 ms | 347.21 ms | 34.91 ms\* | **25.25 ms** GPU *(30.77 ms CPU)* | **13.8× faster** | **1.4× faster\*** |
| Region Overlay Open — Warm Repeat *(7/7 reuse)* | 330 ms | 62.47 ms *(0/14 reuse)* | 13.41 ms\* | **6.09 ms** GPU *(11.47 ms CPU; live rapid `n=2`: 18.1 / 31.5 ms)* | **10.2× faster** | **2.2× faster\*** |
| Region Overlay Open — 12 s / 20 s Idle Wake | — | 75.62 / 70.52 ms | 49.29 ms\* *(12 s)* | **11.41 / 9.04 ms** GPU *(live `>8 s`, `n=24`: 28.2 ms)* | **6.6× / 7.8× faster** | **4.3× faster\*** *(1.7× live†)* |
| Real 3 h Idle Soak — Wake Shot *(synth GPU)* | — | — | — | **70.7 ms** *(21.9 ms overlay + 48.9 ms fake-screen rebuild; warm 9.5 ms)* | — | — |
| Region Release → Disk / Clip (`1922×1081`, `n=7`) | 67 ms | 37.86 / 184.10 ms | 18.30 / 18.40 ms | **5.69 / 5.74 ms** GPU *(CPU: 5.45 / 5.90 ms)* | **6.7× / 32.1× faster** | **3.2× faster** |
| Active Window → Disk (`1080p` / mixed, `n=7`) | 161 / 173 ms | 46.24 / 46.53 ms | 39 / 42 ms | **5.42 / 5.74 ms** GPU | **8.5× / 8.1× faster** | **7.2× / 7.3× faster** |
| Overlay `Ctrl+C` Max UI Wait *(HGLOBAL valid)* | — | — | 15.0 ms | **0.124 ms max** *(0.005 ms med; bg 3.72 ms)* | — | **121× faster** |
| App Startup (`-silent`, live install log) | 3,313 ms | 1,222 ms | 1,046 ms | **428 ms** *(bench 420–476 ms)* | **2.9× faster** | **2.4× faster** |
| Pre-Capture Idle RAM *(CPU-overlay harness, 20 s)* | 100 MB | 112.0 / 176.9 MB | 9.0 / 147.9 MB | **8.3 PWS / 172.0 MB Commit** | **13.5× lower PWS · −4.9 MB** | **1.1× lower PWS** |
| 7× Back-to-Back Burst Peak RAM *(CPU-overlay harness)* | — | 255.9 / 773.9 MB | — | **227.0 PWS / 845.3 MB Commit** *(end 719.6–781.7)* | **−28.9 MB PWS · +71.5 MB Commit** | — |
| Post-Capture 20 s Idle RAM *(CPU-overlay harness)* | 368 MB | 193.0 / 499.8 MB | 9.08 / 169.1 *(12 s)* | **66.9 PWS / 195.6 MB Commit** *(64 MB hot set)* | **2.9× lower PWS · −60.9 % Commit** | hot set kept |
| GPU-Harness RAM *(single run, PWS / Commit)* | — | — | — | **7.7/383.7** pre · **35.2/1,049.9** burst · **33.6/486.5 MB** 20 s idle | — | — |

*\* `v22.4` fork overlay rows come from live-desktop pixel-poll runs, whereas `v22.5` GPU/CPU bench rows use a hidden-desktop synthetic fixture (different harnesses). † Cross-metric: ShareX internal first-frame log vs. `v22.4` external pixel-poll.*

## Testing
- **Builds:** `0` errors / `0` warnings (`889` files, Release x64 self-contained, `.NET 11.0.0`, `TieredPGO=false`) on all three split branches.
- **Automated suites (ran on combined `75054d7c3`; harnesses live locally outside the repo branches):** `dxgi-regression 51/51` (`LiveCom=0`), `IdleRamPurgeTests 110/110`, `m6 167/167`, `m7 95/95`, `m8 64/64`, `runtime-regression 124/124` (`20/20` runs, `0` hangs), `keeper-lock 107/107` (`5/5`), `HotSetOverflowTests 133/133` (`3/3`), `editor-open-errors 23/23`, `memory-growth-log 28/28`, `gpu-leak-counters 36/36`, `JpegCrashTests 127/127`, `WindowRestoreTests 48/48`, `esc-gate 20/20`, `mouse hotkeys 96/96`, `textbox 2,181/2,181`, `typing space 0 diffs`, `slider 54/54`, `close-text 43/43` (`2/2`), `exit-test 16/16`. Standalone `full-speed-build-22.5` and `text-tool-22.5` are build-verified only.
- **Live sessions (`75054d7c3`):** `5.4` hours across 2 desktop sessions (`20:13–00:32` [startup `428 ms`], `00:33–01:37` [startup `429 ms`]), `26` normal DXGI region captures (`18.1–94.2 ms`, median **`28.2 ms`**; post-`00:33` `n=9` median **`24.6 ms`**), `0` exceptions; **one** `Memory growth:` line fired at `23:28:33` (`0` triggers or leak-signature blocks in the second session, or during the next `47 min` on a local child build installed at `01:37`).
- **Real 3-hour hidden-desktop idle soak (`10,800.7 s`, `180` 1-min samples, synthetic GPU screens):** **PASS** — `0` exceptions, `0` `Memory growth:` lines, `_activeBindingCount=0`, `_liveSnapshotCount=0`; commit `196.9 → 203.9 MB` (`+7.1 MB`), PrivateWS `33.9 → 36.6 MB`, GC heap `58 → 49 MB` (`0` 30-min GC spike), GPU Local `29.4 MB` flat (5 m–180 m; GPU committed `111.7 → 111.8 MB`), threads `131 → 128`, handles `1,238 → 1,194`. Quiet window (`0.4 s`, CPU `8.5 %`, `pages_in 30.6/s`, `disk_q 0.0`): real `t=3h` wake **`70.7 ms`** (`48.9 ms` fake-screen rebuild + **`21.9 ms`** overlay, `0` disk reads); post-wake warm median **`9.5 ms`** (`n=3`); recovered to `205.5 MB` commit after 14 s idle.

## Not tested / Known limits
- **DWM restart quirk:** If Windows Desktop Window Manager (`dwm.exe`) restarts while ShareX is running, restart ShareX.
- **Burst peak commit (`+71.5 MB`, CPU-overlay harness):** Still real during 7 rapid back-to-back shots (`845.3` vs. `773.9 MB` stock), though resident PrivateWS is `28.9 MB` lower (`227.0` vs. `255.9 MB`) and post-20 s idle commit drops `60.9 %` (`195.6` vs. `499.8 MB`). Separate single GPU-harness run: Commit `383.7 / 1,049.9 / 486.5 MB` (PWS `7.7 / 35.2 / 33.6 MB`).
- **Kept DXGI screen link:** Adds `~120 MB` real VRAM while idle (`~75 MB` ShareX + `~47 MB` DWM) and holds 1 of Windows' 4 Desktop Duplication slots per screen.
- **Dec 5 leak & Dec 6/7 live memory:** Prior build `aeeea2a27` hit `157–161 GB` commit once (unreproduced, cause unproven; logged 2 bitmap exceptions during the spike). On `75054d7c3`, `MemoryGrowthLog` fired once at `23:28:33` (`1,289 MB` commit, `436 MB` largest block, `437 MB` local GPU) during a scrolling/recording burst with `0` of Dec 5's leak-signature block groups in that `23:28:33` log line (after `9,081` keeper frames copied). Subsequent read-only watching recorded a `1,514 MB` peak (`23:35`), a brief drop to `390 MB` (`23:36–23:38`), then plateaus of `516 → 844 → 1,013 → 990 MB` after Photo Editor opened (`23:41`), plus a transient `1,361 MB` spike (`00:26`, `10.56 MB × 30` blocks settling to `×3`, cause unchecked) before a clean restart at `00:33`. The second `75054d7c3` session (`00:33–01:37`, ending at `210.6 MB` commit) and the following `47 min` on a local child build sharing the same capture/memory core (`01:37–02:24`, ending at `331.8 MB` commit, `29.6 MB` GPU local) logged `0` triggers and `0` `10.56`/`37.81 MB` blocks.
- **Open review items, split & API caveats:** `31` Low review faults + `18` accepted trade-offs stay open; `full-speed` + `text-tool` conflict in 2 files if merged directly (2026-12-06 branches; 6 files on the 2026-12-19 branches); `full-speed` uses `TieredPGO=false`, `VirtualUnlock`, `NtQuerySystemInformation` (Store-cert hazard), and Stage 7B ON while live DWM gate stays open.
- **Transparent PNGs:** Images with alpha still use Skia's single-core encoder (`340–450 ms` at `6200×1920`).
- **Hardware / OS:** One Windows 11 x64 PC at 100 % scaling with an NVIDIA GPU. Untested on HDR, AMD/Intel GPUs, ARM64 runtime, mixed-DPI hotplug, and native Linux/macOS runtime.

— Written by Gemini 4 Neon (Antigravity agent), 2026-12-07

Top note and branch table updated 2026-12-19 by Claude (Claude Code agent, model claude-opus-5-5); the results above are unchanged. On 2026-12-20 the top note's link was pointed at the update notes in this fork (Claude Code agent, model claude-fable-5-2).

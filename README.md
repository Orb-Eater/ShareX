# ShareX v22.5.0 (.NET 11) Fork Benchmarks (2026-12-06)

**Note:** AI agents wrote and independently reviewed these changes for a user, with the user's go-ahead. This benchmark summary was generated from real measured runs on the user's PC (Windows 11 x64, dual-monitor NVIDIA desktop, 100 % scaling, Release x64, `.NET 11.0.0`, `TieredPGO=false`). **Real measured numbers only — no simulated 3-hour trims are included.**

Interactive vertical-cylinder dashboard (GitHub Pages): **https://orb-eater.github.io/ShareX/** (`index.html`)

![ShareX v22.5.0 (.NET 11) Speed Fork Benchmarks](./benchmarks-summary.svg)

## Clean Split Branches (based on ShareX `v22.5.0` `706503d26`, `.NET 11`)

All three branches build with **0 errors / 0 warnings** (`889` files, Release x64 self-contained) and merge with **`0` conflicts** against `ShareX/ShareX:develop` (`9a806cad3`).

| Fork Branch | Scope | Local Tip | Commits on `v22.5.0` |
|---|---|---|---:|
| [`full-speed-build-22.5`](https://github.com/Orb-Eater/ShareX/tree/full-speed-build-22.5) | Pure speed, RAM, DXGI/ANGLE capture, AVX2 PNG/DIB, idle hot-set, leak log line & bug fixes (no Text tool, no mouse hotkeys, no Win11 context menu) | `fbb03911d` | 95 |
| [`text-tool-22.5`](https://github.com/Orb-Eater/ShareX/tree/text-tool-22.5) | Pure Image Editor UX features (WYSIWYG Text tool, clickable strength slider, overlay `Tab`-in-text guard, auto-save/copy on exit, recent-capture hotkey, `W1D-M1` open-text-on-close fix) | `a0ddcae8f` | 26 |
| [`speed-and-text-22.5`](https://github.com/Orb-Eater/ShareX/tree/speed-and-text-22.5) | Combined everyday build (identical to tested `main-22.5` `75054d7c3` outside excluded PC-local `ShareX.ShellMenu/`) | `3d3977fce` | 131 *(non-merge)* |

## Real Measured Results (2026-12-06)

Alternating hidden-desktop ABBA runs (`ClipCursor`/input stubbed, zero clipboard) compare **Official `v22.5.0` (`706503d26`)** vs. **`v22.5` Fork (`75054d7c3`)** alongside historical live-desktop `v21.0` and `v22.4` fork baselines on the same PC, plus live `75054d7c3` capture logs.

| Metric | v21.0 *(live)* | Official v22.5.0 | v22.4 Fork *(Nov 26, live)* | v22.5 Fork `75054d7c3` *(Dec 6)* | vs. Official v22.5.0 | vs. v22.4 Fork |
|---|---:|---:|---:|---:|---:|---:|
| Full Desktop PrintScreen → Disk (`6200×1920`, `n=7`) | 668 ms | 769.0 ms *(PNG+disk)* | 34.53 ms | **12.70 ms** GPU *(PNG+disk: 9.33 ms; `7040×1440`: 12.04 ms)* | **60.5× faster** | **2.7× faster** |
| Offline Shared Copy + Save (`6200×1920`, `n=7`) | — | 1,729.5 ms | 31.0 ms | **11.42 ms** *(AVX2 DIB 3.32 ms)* | **151.5× faster** | **2.7× faster** |
| Region Overlay Open — First Shot *(bench GPU / CPU)* | 460 ms | 347.21 ms | 34.91 ms\* | **25.25 ms** GPU *(30.77 ms CPU)* | **13.8× faster** | **1.4× faster\*** |
| Region Overlay Open — Warm Repeat *(7/7 reuse)* | 330 ms | 62.47 ms *(0/14 reuse)* | 13.41 ms\* | **6.09 ms** GPU *(11.47 ms CPU; live rapid `≤8 s`: 15.4 ms)* | **10.3× faster** | **2.2× faster\*** |
| Region Overlay Open — 12 s / 20 s Idle Wake | — | 75.62 / 70.52 ms | 49.29 ms\* *(12 s)* | **11.41 / 9.04 ms** GPU *(live `>8 s`: 30.6 ms; `75054d7c3`: 31.5 ms)* | **6.6× / 7.8× faster** | **4.3× faster\*** *(1.6× live)* |
| Region Release → Disk / Clip (`1922×1081`, `n=7`) | 67 ms | 37.86 / 184.10 ms | 18.30 / 18.40 ms | **5.69 / 5.74 ms** GPU *(CPU: 5.45 / 5.90 ms)* | **6.7× / 32.1× faster** | **3.2× faster** |
| Active Window → Disk (`1080p` / mixed, `n=7`) | 161 / 173 ms | 46.24 / 46.53 ms | 39 / 42 ms | **5.42 / 5.74 ms** GPU | **8.5× / 8.1× faster** | **7.2× / 7.3× faster** |
| Overlay `Ctrl+C` Max UI Wait *(HGLOBAL valid)* | — | 684 ms *(v22.4)* | 15.0 ms | **0.124 ms max** *(0.005 ms med; bg 3.72 ms)* | — | **121× faster** |
| App Startup (`-silent`, live install log) | 3,313 ms | 1,222 ms | 1,046 ms | **428 ms** *(bench 420–476 ms)* | **2.9× faster** | **2.4× faster** |
| Pre-Capture Idle RAM (PrivateWS / Commit, 20 s) | 100 MB | 112.0 / 176.9 MB | 9.0 / 147.9 MB | **8.3 / 172.0 MB** *(GPU PWS 7.7 MB)* | **13.5× lower PWS · −4.9 MB** | **1.1× lower PWS** |
| 7× Back-to-Back Burst Peak RAM (PWS / Commit) | — | 255.9 / 773.9 MB | — | **227.0 / 845.3 MB** *(end 719.6–781.7; GPU PWS 35.2)* | **−28.9 MB PWS · +71.5 MB Commit** | — |
| Post-Capture 20 s Idle RAM (PWS / Commit) | 368 MB | 193.0 / 499.8 MB | 9.08 / 169.1 *(12 s)* | **66.9 / 195.6 MB** *(includes 64 MB capture hot set)* | **2.9× lower PWS · −60.9 % Commit** | hot set kept |

*\* `v22.4` fork overlay rows come from live-desktop runs, whereas `v22.5` GPU/CPU bench rows use a hidden-desktop synthetic fixture (different harness).*

## Testing
- **Builds:** `0` errors / `0` warnings (`889` files, Release x64 self-contained, `.NET 11.0.0`, `TieredPGO=false`) on all three split branches.
- **Automated suites (`75054d7c3`):** `dxgi-regression 51/51` (`LiveCom=0`), `IdleRamPurgeTests 110/110`, `m6 167/167`, `m7 95/95`, `m8 64/64`, `runtime-regression 124/124` (`20/20` runs, `0` hangs), `keeper-lock 107/107` (`5/5`), `HotSetOverflowTests 133/133` (`3/3`), `editor-open-errors 23/23`, `memory-growth-log 28/28`, `gpu-leak-counters 36/36`, `JpegCrashTests 127/127`, `WindowRestoreTests 48/48`, `esc-gate 20/20`, `mouse hotkeys 96/96`, `textbox 2,181/2,181`, `typing space 0 diffs`, `slider 54/54`, `close-text 43/43` (`2/2`), `exit-test 16/16`.
- **Live session (`75054d7c3`):** 3+ hours uptime since 2026-12-06 20:13 with real DXGI screen-link keeper active; `10` normal DXGI region captures (`21.7–56.6 ms`, median `31.5 ms`), `0` errors, `0` `Memory growth:` lines, real GPU Local Usage `104.8 MB` (`Total Committed 177.8 MB`).
- **Real 3-hour hidden-desktop idle soak:** *in progress* (started 2026-12-06 23:24; t=3h wake measurement will be appended once finished).

## Not tested / Known limits
- **DWM restart quirk:** If Windows Desktop Window Manager (`dwm.exe`) restarts while ShareX is running, restart ShareX.
- **Burst peak commit (`+71.5 MB`):** Still real during 7 rapid back-to-back CPU-overlay shots (`845.3` vs. `773.9 MB` stock), though resident PrivateWS is `28.9 MB` lower (`227.0` vs. `255.9 MB`) and post-20 s idle commit drops `60.9 %` (`195.6` vs. `499.8 MB`).
- **Kept DXGI screen link:** Adds `~120 MB` real VRAM while idle (`~75 MB` ShareX + `~47 MB` DWM).
- **Dec 5 one-time runaway memory event (unreproduced):** Prior build `aeeea2a27` hit 157–161 GB commit once; cause unproven (strongest lead: screen-link keeper). `MemoryGrowthLog` logs diagnostics per 1 GB commit growth (`0` triggers since).
- **Transparent PNGs:** Images with alpha still use Skia's single-core encoder (`340–450 ms` at `6200×1920`).
- **Hardware / OS:** One Windows 11 x64 PC at 100 % scaling with an NVIDIA GPU. Untested on HDR, AMD/Intel GPUs, ARM64 runtime, mixed-DPI hotplug, and native Linux/macOS runtime.

— Written by Gemini 4 Neon (Antigravity agent), 2026-12-06

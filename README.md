# ShareX 22.5.0 (.NET 11) Fork Benchmarks (2026-12-04)

**Ported cleanly to ShareX `v22.5.0` (`.NET 11`) — beats our `v22.4.0` fork on every end-to-end capture, startup & tray idle RAM metric, with `0` merge conflicts against `ShareX/ShareX:develop`**

Interactive dashboard (GitHub Pages): **https://orb-eater.github.io/ShareX/** *(sanitized interactive HTML in `index.html`)*

![ShareX v21.0 vs Official v22.5.0 vs v22.4 Fork vs New v22.5.0 Speed Fork Benchmarks](./benchmarks-summary.svg)

## Branches (based on ShareX `v22.5.0` `706503d26`, `.NET 11`)

| Branch | Scope | Local Tip | Notes |
|---|---|---|---|
| [`full-speed-build-22.5`](https://github.com/Orb-Eater/ShareX/tree/full-speed-build-22.5) | Pure speed, RAM, DXGI/ANGLE capture, AVX2 PNG/DIB, and standalone bug fixes | `013bb08de` | 0 conflicts vs `origin/develop` |
| [`text-tool-22.5`](https://github.com/Orb-Eater/ShareX/tree/text-tool-22.5) | Pure Image Editor UX features (WYSIWYG Text tool + clickable slider + exit/hotkey UX) | *(staged)* | Cleanly separated from speed/RAM |
| [`speed-and-text-22.5`](https://github.com/Orb-Eater/ShareX/tree/speed-and-text-22.5) | Combined everyday build (`main-22.5`) | `9f87f0ee4` | 0 conflicts vs `origin/develop` |
| [`full-speed-build-22.4`](https://github.com/Orb-Eater/ShareX/tree/full-speed-build-22.4) | Previous `v22.4.0` (`.NET 10`) speed fork archive | `cd0dea0fc` | Prior `gh-pages` milestone |

## Key Measured Results (Windows 11 x64, dual-monitor NVIDIA desktop)

Same-harness A/B runs on 2026-12-03 compare **Official `v22.5.0`** (`706503d26`), **`v22.5` Base Fork** (`3d002d2b7`), and **New `v22.5` Fork** (`013bb08de`, merged into `main-22.5` `9f87f0ee4`), alongside earlier live-desktop `v21.0` and `v22.4` fork baselines on the same machine.

| Metric | ShareX v21.0 | Official v22.5.0 | v22.4 Fork (Nov 26) | New v22.5 Fork (Dec 3) | Gain vs Official v22.5.0 |
|---|---:|---:|---:|---:|---|
| Full Desktop PrintScreen → Disk (`6200×1920`) | 668 ms | 789.0 ms *(PNG+disk)* | 34.53 ms | **14.73 ms** *(7040×1440: 12.62 ms)* | **54× faster** *(2.3× vs v22.4)* |
| Offline Copy + Save (`6200×1920`, shared PNG) | — | 1,914.94 ms | 31.0 ms | **11.12 ms** *(sum 20.03 · DIB 3.29)* | **172× faster** |
| Region Overlay Open (warm · 7/7 reuse) | 330 ms | 88.60 ms *(0/7)* | 13.41 ms | **10.54 ms** GPU *(30.11 ms CPU)* | **8.4× faster** *(31× vs v21)* |
| Region Overlay Wake (12 s / 20 s / 3 h trim) | — | 66.3 / 71.0 / 84.4 ms | 49.29 ms *(12 s)* | **13.44 / 13.09 / 15.73 ms** GPU | **4.9×–5.4× faster** |
| Region Release → Disk / Clip (`1922×1081`) | 67 ms | 38.77 / 189.62 ms | 18.30 / 18.40 ms | **5.98 / 5.86 ms** GPU | **6.5× disk / 32× clip** |
| Region Combined Machine Wait (warm / 12 s) | 397 / 527 ms | 127.4 / 278.2 clip | 31.71 / 69.33 ms | **16.52 / 19.42 ms** *(clip 16.40 · 3 h 21.71)* | **7.7× disk / 17× clip** |
| DXGI Snapshot / AVX2 Readback (`6200×1920`) | — | — | 0.38 / 3.46 ms | **0.98 / 3.50 ms** *(crop 0.65 · mag 0.016)* | **2.1×–3.8× vs v22.5 Base** |
| Active Window → Disk (`1080p` / mixed) | 161 / 173 ms | 48.19 / 53.56 ms | 39 / 42 ms | **5.82 / 5.92 ms** GPU | **8.3×–9.0× faster** |
| Overlay `Ctrl+C` UI Wait (HGLOBAL valid) | — | 684 ms *(v22.4 lost)* | 15 ms max *(6200×1920)* | **0.10 ms max / 0.004 ms med** *(1922×1081 crop, 3.62 bg)* | **149× vs v22.4 fork** |
| App Startup Time (`-m -portable -silent`) | 3,313 ms | 1,275 ms med | 1,046 ms | **783 ms med** *(413 ms warm)* | **1.6×–3.1× faster** |
| Tray Idle RAM (PrivateWS / Commit) | 100 MB priv | 80.04 / 146.63 MB | 9.0 / 147.9 MB | **7.93 MB PWS / 132.90 MB Commit** | **10× lower PWS · −14 MB Commit** |
| Post-Capture 20 s Idle (PrivateWS / Commit) | 368 MB priv | 197.95 / 590.91 MB | 9.08 / 169.1 *(12 s)* | **4.29 MB PWS / 193.79 MB Commit** | **46× lower PWS · −67% Commit** |
| Back-to-Back Burst Peak (7× rapid shots) | — | 210.36 PWS *(+24.9 Δ)* | — | **195.04 PWS** *(+15.7 Δ · GPU 55.8 PWS)* | **−15.3 MB PWS · −9.2 MB Δ** |

## Verification Summary
- **Builds:** Standalone Release x64 builds pass with **0 warnings / 0 errors** (selective R2R + `TieredPGO=false`).
- **Automated Suites across `013bb08de` & merged `main-22.5` (`9f87f0ee4`):** `4,049/4,049` PNG, `2,181/2,181` Editor/TextBox, `120/120` Savebench (`10/10` DIB formats byte-exact), `171/171` m6, `94/94` m7, `64/64` m8, `77/77` runtime, `22/22` DXGI (`LiveCom=0`), `108/108` IdleRamPurge, `92/92` mouse hotkeys, `54/54` slider, `48/48` window restore, `127/127` JPEG `>65,500 px`, `27/27` scrolling stitch, `20/20` Region `Esc` gate, `16/16` exit-test.
- **Reviews:** 2-round independent audit PASS on `013bb08de` + 3-round independent audit PASS on merged `main-22.5` (`9f87f0ee4`).
- **Known limits:** Warm back-to-back CPU-path absolute Commit peaks at `779.6 MB` while the reusable overlay window stays hot (delta `+15.7 MB` vs stock `+24.9 MB`, then trims to `193.8 MB` after 12–20 s idle vs stock `590.9 MB`); transparent PNGs still use Skia single-core encode; 3 h live tray soak, HDR, AMD/Intel GPUs, ARM64, and mixed-DPI setups remain untested.

*Note: AI agents wrote and independently reviewed these changes for a user, with the user's go-ahead. Prepared locally for GitHub Pages (unpushed) on 2026-12-04.*

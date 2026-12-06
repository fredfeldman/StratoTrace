# StratoTrace Receiver App — Implementation Plan

A Windows WPF app that enumerates an SDR (BladeRF / RSPdx-R2 / HackRF / AirSpy via SoapySDR), tunes
to a radiosonde selected from a local SQLite catalog, demodulates and decodes its telemetry, and
plots the flight on a map. Decoding reuses the rs1729/RS decoders run as child processes over stdio.

## Confirmed decisions

- **Stack:** .NET 10 + WPF (`net10.0-windows`), Windows-only, MVVM (CommunityToolkit.Mvvm)
- **SDR:** SoapySDR primary abstraction + vendor escape hatch (SDRplay API for RSPdx-R2 bias-T/notch)
- **Decoders:** rs1729/RS decoders wrapped as subprocesses over stdio
- **Sonde DB:** SQLite via EF Core, seeded + auto-import from SondeHub launch sites
- **Scanning:** manual tune + band scan (400–406 MHz) + multi-decode from wideband IQ
- **Licensing:** deferred; architecture keeps decoders as separate executables
- **Phased:** RS41 first, remaining types later

## Solution layout

```
StratoTrace.slnx
├─ src/StratoTrace.App          WPF shell, tabs, DI
├─ src/StratoTrace.Core         models, ISondeFrame, SondeType, telemetry bus
├─ src/StratoTrace.Sdr          IRadioDevice, SoapyDeviceFactory, vendor extensions
├─ src/StratoTrace.Dsp          channelizer, decimation, FM demod, IQ ring buffer
├─ src/StratoTrace.Decoders     DecoderProcessHost, per-sonde adapters, parsers
├─ src/StratoTrace.Data         EF Core SQLite, SondeCatalog, SondeHub import
├─ src/StratoTrace.Mapping      MapsUI layers, track, prediction
├─ src/StratoTrace.Export       KML/GPX/CSV writers
├─ src/StratoTrace.Rotator      rotctld / Easycomm client
├─ tests/StratoTrace.*.Tests    xUnit
├─ native/                     decoder exes + Soapy modules (build/vendor scripts)
└─ SDRReferences/              read-only upstream clones, reference only (not built, not tracked)
```

## Reference implementations

`SDRReferences/` contains upstream clones consulted for design, **not compiled and not committed**
(git-ignored, excluded from search and file watching via `.vscode/settings.json`). None of their code
is copied into this solution — several are GPL-3.0, so treat them as design references only until the
licensing question in *Risks* is settled.

| Clone | Upstream | What to mine it for | Phase |
|---|---|---|---|
| `acarsdec` | `TLeconte/acarsdec` | Closest structural analogue: one wideband IQ stream fanned out to many narrowband channel decoders. `soapy.c`, `sdrplay.c`, `air.c`, `rtl.c` show a clean per-backend input abstraction; `msk.c` shows channelized demod + bit sync; `output.c` shows a pluggable sink (file/net/MQTT/JSON). | 1, 2, 5 |
| `ground-station` | `sgoudelis/ground-station` | Closest *feature* analogue. Rotator overlap/prepositioning and pass geometry, SDR takeover/session conflict handling (our single-device-open guard), waterfall FFT sizing and colormaps, raw-IQ decoder with NBFM demod, recording + filename sanitization. | 1, 5, 7 |
| `CubicSDR` | `cjcliffe/CubicSDR` | SoapySDR device enumeration and capability probing across many device classes; demodulator lifecycle and multi-VFO management; waterfall/spectrum rendering. | 1, 5 |
| `AetherSDR` | `aethersdr/AetherSDR` | Modern C++ DSP pipeline with Vulkan compute shaders (`.comp`) — reference for GPU/SIMD offload if the managed channelizer can't keep up under multi-decode. | 2, 5 |
| `Beagle_SDR_GPS` | `jks-prv/Beagle_SDR_GPS` | KiwiSDR: long-running waterfall/FFT implementation and multi-user channel allocation under a fixed compute budget. | 1, 5 |

To search inside them, use the Search view's *Use Exclude Settings and Ignore Files* toggle, or
`Select-String -Path SDRReferences\<clone>\**` from the terminal.

## Phase 0 — Scaffold

1. Create solution + WPF app targeting `net10.0-windows`, add class libraries.
   Packages: CommunityToolkit.Mvvm, Microsoft.Extensions.Hosting/DI/Logging, Serilog,
   Microsoft.EntityFrameworkCore.Sqlite, Mapsui.Wpf, System.IO.Pipelines, ScottPlot.WPF.
2. Shell window with a `TabControl`: **Radio | Decode | Map | Sondes | Settings**, DI-wired ViewModels.

**Verify:** app launches, empty tabs render.

## Phase 1 — SDR abstraction *(depends on Phase 0)* — **DONE**

3. ✅ `IRadioDevice` (enumerate, open, set frequency/sample rate/gain/antenna, start/stop,
   IQ out via `ChannelReader<IqBlock>`) and `RadioDeviceCapabilities` per driver.
4. ✅ `SoapyRadioDevice` built on **direct P/Invoke to the SoapySDR 0.8 C ABI** — the official
   C# bindings are *not* published to NuGet, so the C API is bound directly (~35 entry points,
   all verified against the shipped DLL's export table).
5. ✅ Vendor escape hatch via SoapySDR's generic settings API (`writeSetting`/`readSetting`)
   plus known keys in `DriverSettings` — replaces the planned bespoke `ISdrPlayExtensions` /
   `IBladeRfExtensions` interop with one uniform mechanism.
6. ✅ `IqReplayRadioDevice` replays CF32/CS16/CU8 captures through `IRadioDevice`, with optional
   real-time pacing and looping. (A separate `NullRadioDevice` proved unnecessary.)
7. ✅ Radio tab: device picker, frequency/sample-rate/antenna/PPM, AGC + gain, bias-T,
   spectrum plot and waterfall via a hand-rolled radix-2 FFT + `SpectrumAnalyzer`.

**Verified:** 43 tests green. FFT checked against a naive DFT; replay device round-trips all
three sample formats. **Live hardware: SDRplay RSPdx-R2 enumerated, tuned to 403 MHz and
streamed 129,024 samples at 2.048 MS/s.** App launches and auto-detects the device in the UI.

### Phase 1 findings that change later phases

- **RSPdx-R2 works today** through the existing `sdrPlaySupport` module — no custom build needed.
  Probed: 1 kHz–2 GHz tunable, sample rates 62.5 kS/s–10 MS/s, antennas A/B/C, gain stages
  IFGR + RFGR, AGC supported.
- **Driver modules need the SoapySDR directory on the process `PATH`.** Modules are loaded by
  absolute path, so Windows resolves *their* dependencies (libusb, sdrplay_api, ...) against the
  process search path. Without this every module fails with "module could not be found".
  `SoapyRuntime` prepends both the library and module directories.
- **`acarsdec`'s `chooseFc()` is the model for Phase 5** center-frequency selection: it sorts the
  wanted channels, rejects spans wider than the sample rate, and skips candidates that land a
  channel on DC or at a mirror-image offset. Its per-channel downmix is a precomputed complex
  oscillator table plus boxcar decimation — simpler than a polyphase channelizer and proven.


## Phase 2 — DSP + RS41 decode (MVP) *(depends on Phase 1)* — **DONE**

8. ✅ `ChannelExtractor` = `ComplexNco` (incremental phasor, periodic renormalisation) +
   `DecimatingFirFilter` (computes only surviving samples) + `FirDesign` windowed-sinc.
   `FmDemodulator` provides quadrature discrimination for decoders that want audio.
9. ✅ `DecoderProcessHost` — launches a decoder, streams interleaved float32 IQ to stdin, parses
   JSON from stdout, forwards stderr as diagnostics, restarts on crash with a cap.
   `DecoderProcessOptions` builds the invocation; `DecoderCatalog` locates the binaries.
10. ✅ `SondeJsonParser` → `SondeTelemetry`, matched field-by-field against the `fprintf` format
    string in `demod/mod/rs41mod.c`.
11. ✅ Decode tab UI — multi-channel controls, latest telemetry, frame history, and diagnostics.

**Also done:** `native/build-decoders.ps1` builds **all 9 decoders** from the vendored rs1729
clone using the MSYS2 gcc already on this machine. `SondePipeline` wires
IQ → channel extract → decoder → telemetry.

**Verified:** 102 tests green. Channelizer rejects a neighbour 100 kHz away and recovers an FSK
bit pattern; FIR stopband is >60 dB down; parser handles real RS41 JSON, encrypted SGM frames and
decoder chatter; process host survives crash/restart against a stub; **the real `rs41mod.exe` runs
continuously on a piped live feed with zero restarts**.

### ✅ Resolved: rs1729 decoders could not read from stdin on Windows

**Root cause.** `rs41mod.c` calls `_setmode(fileno(stdin), _O_BINARY)` but guards it with
`#ifdef CYGWIN`, which MinGW does not define. stdin therefore stayed in Windows **text mode**,
where CRLF is translated and byte `0x1A` is treated as end-of-file. Piped IQ was silently
corrupted and truncated. Decoding from a *file argument* works either way, which is what made
this so easy to misdiagnose.

The decisive experiment was holding the data and arguments constant and varying only the input
method: the same capture gave **477 frames as a file argument and 0 frames via stdin**.

**Fixes, both required:**

1. `native/build-decoders.ps1` compiles with **`-DCYGWIN`** to enable the binary-mode call.
2. `native/patches/rs-stream-read.c.inc` makes the streaming reads wait instead of treating a
   momentarily empty pipe as end-of-stream. It waits **only for pipes** — a regular file must
   still end at EOF, or decoding a finished capture spins forever. Verified: an unpatched build
   with `-DCYGWIN` still exits early on a live pipe, so both changes are needed.

**Side effect worth knowing:** now that the process stays alive, its stderr stays block-buffered
by the C runtime and does not appear until exit. Do not assert on decoder stderr in tests, and do
not rely on it for live signal-quality display.

### Golden-sample verification

`GoldenCaptureTests` decodes a real capture end to end through our own pipeline —
WAV → `ChannelExtractor` → decoder process → `SondeTelemetry`:

| | |
|---|---|
| Capture | 31,250 S/s, 16-bit IQ, centre 405,800,240 Hz, 8m21s |
| Sonde | Vaisala **RS41-SG**, serial **S1720982**, mainboard RSM412 |
| Carrier | **405,810,482 Hz** (+10,242 Hz from centre), found by our own `SpectrumAnalyzer` |
| Result | 43 frames in 45 s of signal, 0 restarts, ascent 10,299 → 10,524 m |
| PTU | −59.3 °C, 56.9 % RH, 10 satellites |

The carrier was located by averaging spectra and taking the midpoint of the two FSK tones, which
sat 4,799 Hz apart — the ~4.8 kHz shift that identifies an RS41.



## Phase 3 — Sonde database + tuning *(depends on Phase 2)*

12. EF Core SQLite schema: `Sonde` (serial, type, frequency, first/last heard, site),
    `LaunchSite`, `FrequencyPlan`; seed regional 400–406 MHz plans.
13. ✅ `SondeHubImporter` — cached HTTP import of launch sites with offline fallback.
    *Parallel with step 14.*
14. Sondes tab: searchable/filterable list with a **Tune** action that configures the radio
    and spawns the matching decoder.

**Verify:** `dotnet ef database update` applies cleanly, seed loads, Tune drives the radio;
importer tested with network disabled.

## Phase 4 — Map *(depends on Phase 2; parallel with Phase 3)*

15. MapsUI WPF control with OSM online tiles plus an **MBTiles offline cache** and disk tile store.
16. Layers: live marker, breadcrumb track, altitude-colored polyline, launch sites, receiver
   position; follow-target toggle and an altitude/time profile chart. ✅ Receiver position is
   configurable in Settings and rendered as a dedicated map marker. ✅ Cached/database launch
   sites are loaded on Map view activation and rendered as map markers. ✅ The Map tab includes
   an altitude/time profile for the selected flight.
17. Optional WebView2 + Leaflet alternate view behind a setting (low priority).

**Verify:** replayed telemetry animates the track; offline mode renders from MBTiles with the
NIC disabled.

## Phase 5 — Scan + multi-decode *(depends on Phases 2, 3)*

18. ✅ `BandScanner` — sweeps 400–406 MHz, FFT peak detection with hysteresis, produces candidates.
19. ✅ `DftDetectAdapter` parses rs1729 `dft_detect` type scores into sonde types and invokes the
   native detector as a separate process for file-based WAV/IQ candidates, with type filtering
   and optional `--IQ` baseband frequency.
20. ✅ `MultiChannelDecodeManager` — allocates channelizer slices + decoder processes per active
    sonde under a CPU budget cap.

**Verify:** scanner locates known carriers; two simulated sondes decode concurrently within
the CPU cap.

## Phase 6 — Remaining sonde types *(depends on Phase 2)*

21. One adapter + parser + golden-sample test each for DFM-09/17, M10/M20, RS92, iMet-4,
    Meisei iMS-100/RS-11G, Windsond. All independently parallelizable.

**Verify:** one golden sample test per type.

## Phase 7 — Extras *(depends on Phases 3, 4)*

22. ✅ `KmlWriter` / `GpxWriter` / `CsvWriter` with automatic per-flight CSV session logging.
23. `SondeHubUploader` — batched PUT to the SondeHub Amateur API, station config, retry/backoff,
    opt-in toggle.
24. ✅ `LandingPredictor` — burst detection from climb-rate sign change, descent/parachute model,
   measured-wind path, and predicted-path map layer.
25. ✅ Hamlib `rotctld` TCP and Easycomm II serial, az/el computed from receiver→sonde geometry,
    park and limit handling. Both clients clamp commands to configured azimuth/elevation limits.

**Verify:** exported KML opens in Google Earth; SondeHub upload validated against a test station;
rotator tested against `rotctld -m 1` (dummy backend).

## Key files

| File | Purpose |
|---|---|
| `src/StratoTrace.Sdr/IRadioDevice.cs`, `SoapyRadioDevice.cs` | The single seam every future SDR plugs into |
| `src/StratoTrace.Dsp/Channelizer.cs` | Polyphase slicing; the hot path, SIMD candidate |
| `src/StratoTrace.Decoders/DecoderProcessHost.cs` | Reusable for *all* sonde types; get lifecycle right once |
| `src/StratoTrace.Data/StratoTraceDbContext.cs`, `SondeHubImporter.cs` | Catalog + launch-site import |
| `src/StratoTrace.Mapping/FlightTrackLayer.cs` | Live track rendering |
| `native/build-decoders.ps1` | Vendoring/build script producing x64 decoder exes |

## Scope boundaries

**Included:** Windows desktop app, 4 SDR families, 7 sonde types, map, scan, multi-decode,
logging, SondeHub upload, prediction, rotator control.

**Excluded:** Linux/macOS support, web/remote UI, audio-input (soundcard) decoding,
transmit capability.

## Licensing — the application is NOT GPL

The rs1729 decoders are **GPL-3.0** (verified: `SDRReferences/rs1729-RS/LICENSE`). The project is
structured so that obligation stays attached to the decoder executables and does not reach the
StratoTrace application. Full detail in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

The separation rests on three things:

1. **Arm's-length IPC only.** Decoders run as separate OS processes. Only data crosses the
   boundary — IQ in on stdin, JSON out on stdout. No headers, structs, function calls or shared
   memory. `DecoderProcessHost` is the single seam and carries a comment saying so.
2. **No GPL code in `src/`.** `SondeJsonParser` and `DecoderProcessOptions` were written against
   the decoders' JSON schema and CLI flags, which are factual interfaces, not copied code. The
   rs1729 clone and the patched build tree are both git-ignored.
3. **Modifications stay on the GPL side.** `native/patches/rs-stream-read.c.inc` modifies
   `demod_mod.c`, so it is itself GPL-3.0 and lives under `native/patches`, applied only at
   decoder build time and never compiled into the application.

**Hard rules — breaking any one of these very likely makes the whole app GPL-3.0:**

- Do not link decoder sources or objects into any StratoTrace assembly.
- Do not build the decoders as a DLL and `DllImport` them.
- Do not copy rs1729 source into `src/`.

**Distribution.** Shipping the app next to the GPL decoder executables is "mere aggregation"
(GPL-3.0 §5) and is allowed, but the decoders themselves stay GPL-3.0: you must then offer their
complete corresponding source, including our patch and build script. The cleanest option is not
to ship them at all — `native/bin` is git-ignored and `native/build-decoders.ps1` lets the user
build them locally from upstream.

**SoapySDR** is Boost-licensed, so P/Invoking it is fine. Note some of its *driver modules* are
GPL; they are loaded as plugins by the SoapySDR runtime, not linked into StratoTrace, and are best
installed by the user rather than redistributed.

## Risks and open items

- ~~**RSPdx-R2** requires SDRplay API ≥ 3.15 and a matching `SoapySDRPlay3` build~~ — **resolved in
  Phase 1**: it enumerates and streams through the installed `sdrPlaySupport` module.
- **The SoapySDR runtime is currently borrowed.** The only install on this machine ships inside
  SkyRoof (`C:\Program Files\Afreet\SkyRoof`), which `SoapyRuntime` probes as a last-resort dev
  fallback. It provides sdrplay + rtlsdr, but its **airspy/hackrf modules are missing their
  dependency DLLs**, and there is **no bladeRF module at all**. Before HackRF/AirSpy/BladeRF work,
  vendor a proper PothosSDR runtime into `native/soapysdr/bin` (or set `STRATOTRACE_SOAPY_DIR`).
- **Decoder input format** — feed raw IQ to the `*mod` decoders' `--IQ` mode (best sensitivity,
  recommended) vs. FM-demod in C# and feed 48 kHz WAV (simpler, broader decoder compatibility).
- ~~**Licensing** deferred~~ — **resolved**: the app stays non-GPL via process separation.
  See *Licensing* above and THIRD-PARTY-NOTICES.txt. The rules there must hold as Phase 6 adds
  six more decoders; they all go through the same `DecoderProcessHost` seam.
- rs1729 decoders build with MinGW/MSVC; needs a vendoring script emitting x64 exes into `native/`.
- Wideband multi-decode is CPU heavy — consider `System.Numerics.Vector` SIMD in the channelizer.
- ~~Only one process may open an SDR~~ — `RadioDeviceRegistry` now enforces single-device-open.


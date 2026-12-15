# StratoTrace

A Windows app for receiving, decoding and tracking weather-balloon radiosondes.

StratoTrace drives an SDR through SoapySDR and scans the 400–406 MHz band for sondes. It works out each sonde's type and decodes several at once. As each flight goes up, it plots the track on a map and predicts where the sonde will land.

**Using StratoTrace?** See the [User Manual](UserManual.md) for installing it, every part of the window, and how to get good reception. This README is about building it from source.

## Features

- **Radio:** works with HackRF, RTL-SDR or Airspy through SoapySDR, SDRplay radios (RSPdx and others) through SDRconnect or the SDRplay API, and bladeRFs through Nuand's libbladeRF. It shows a live spectrum and waterfall with the frequency and level under the mouse, and has controls for gain, antenna, frequency correction and bias-T. Radios without DC offset correction (such as the HackRF) get a software DC blocker, so the centre frequency has no spike. You can record IQ or replay a capture.
- **Find sondes:** scans the band, finds carriers, and classifies each one with rs1729's `dft_detect` before decoding it.
- **Multi-decode:** splits one wideband IQ stream into several narrowband channels. Each channel feeds its own rs1729 decoder, run as a separate process.
- **Supported sondes:** RS41, RS92, DFM-09/17, M10/M20, iMet-4, iMet-54, Meisei iMS-100/RS-11G, LMS6 and MRZ. RS41s are decoded with soft-decision error repair (`--ecc3`), which recovers about three times as many frames near the limit of reception.
- **Map:** a live track and a landing prediction, plus Follow mode, which moves to a flight still being received when the current one lands or goes quiet. The trace marks each position where a frame was received, so gaps in reception show. Flights are reloaded from their logs when the app restarts. You can pick any flight, or show every flight at once, each in its own colour.
- **Sonde catalogue:** a SQLite database of every sonde heard live, searchable, with one-click retuning, plus a built-in list of common sonde frequencies by region.
- **Rotator (library only):** `StratoTrace.Rotator` has clients for Hamlib `rotctld` and Easycomm, but the app has no rotator controls yet.
- **Simulator:** shows what each sonde type's signal looks like on the spectrum and waterfall, one type alone or all ten side by side, with no radio attached. On the Radio tab, pick a type and click **Simulate**. Each signal uses its type's real symbol rate, line coding and sync header; deviations are typical values. Like replays, simulated sondes are never saved or uploaded.
- **Export:** flights to KML or GPX from the Map tab. Every live frame is also logged to a CSV file per flight.
- **SondeHub upload (disabled for now):** SondeHub only accepts data from new software once it has checked samples, so this version sends nothing to SondeHub and the upload box in Settings is greyed out. With a callsign entered, StratoTrace logs each frame it would upload, in SondeHub's format, to `%LOCALAPPDATA%\StratoTrace\sondehub`; these logs are the samples for SondeHub to check. Once approved, live frames will go up in gzipped batches every 15 s. Replays, simulated sondes, encrypted sondes and frames without a fix are never sent or logged.

## Installing

Download `StratoTrace-<version>-Setup.exe` from [Releases](https://github.com/fredfeldman/StratoTrace/releases) and run it. It installs just for you, with no administrator prompt. The installer includes the .NET runtime and the decoders; you also need [PothosSDR](https://downloads.myriadrf.org/builds/PothosSDR/) (or another SoapySDR install) to open a radio, and SDRplay's API for SDRplay radios. See [Installing](UserManual.md#2-installing) in the User Manual.

## Requirements for building

- Windows 10/11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [PothosSDR](https://downloads.myriadrf.org/builds/PothosSDR/), which provides SoapySDR and the driver modules. If you install it somewhere other than `C:\Program Files\PothosSDR`, set `STRATOTRACE_SOAPY_DIR` to the folder that holds `SoapySDR.dll`.
- To build the decoders, a GCC toolchain: MinGW-w64, MSYS2 (`C:\msys64\mingw64`), or WSL with `gcc-mingw-w64-x86-64`.
- [Git LFS](https://git-lfs.com/), to fetch the reference IQ capture.

## Getting started

```powershell
git lfs install
git clone https://github.com/fredfeldman/StratoTrace.git
cd StratoTrace
```

### 1. Build the decoders

The decoders are GPL-3.0 programs from [rs1729/RS](https://github.com/rs1729/RS). They are not stored in this repo; you build them into `native/bin`:

```powershell
git clone https://github.com/rs1729/RS.git SDRReferences/rs1729-RS
.\native\build-decoders.ps1 -Decoders rs41mod,rs92mod,dfm09mod,m10m20mod,imet54mod,meisei100mod,lms6Xmod,mp3h1mod,mts01mod,imet4iq
```

The script copies the sources into `native/build` and patches them so the decoders can read a live stream from stdin. It then compiles them with `-DCYGWIN` so stdin is read in binary mode.

The script also builds `dft_detect.exe`, the type detector behind "Find sondes" and the check that runs before decoding. To leave it out, add `-SkipDftDetect`.

To keep the decoders somewhere else, set `STRATOTRACE_DECODER_DIR`.

### 2. Build and run

```powershell
dotnet build StratoTrace.slnx
dotnet run --project src/StratoTrace.App
```

### 3. Try it without a radio

On the Radio tab, click **Simulate** to see what each sonde type looks like, or click **Replay capture...** and choose an IQ recording of a sonde (a `.wav` file, or a `.cf32` file with its `.json` next to it). Then click **Find sondes** and **Decode**, and the sonde appears on the Decode and Map tabs.

## Building the installer

```powershell
.\installer\build-installer.ps1
```

This writes `artifacts\installer\StratoTrace-<version>-Setup.exe`. It needs Inno Setup 6 (`winget install JRSoftware.InnoSetup`) and the decoders built in step 1. The app is published self-contained, so the target PC needs no .NET runtime, but it does need PothosSDR (or another SoapySDR install) to open a radio. The version comes from `<Version>` in `Directory.Build.props`.

Because the installer ships the GPL-3.0 decoders, it also installs their licence and a zip of their complete source (the patched sources they were compiled from, the patch and the build script) in the `licenses` folder.

## Tests

```powershell
dotnet test StratoTrace.slnx
```

Some tests replay the reference WAV, and the decoder host tests run against `tests/StratoTrace.StubDecoder`. A test skips itself if what it needs is missing.

## Project layout

```
src/
  StratoTrace.App        WPF shell (Radio | Decode | Map | Sondes | Settings), DI, view models
  StratoTrace.Core       telemetry model, sonde types, geo maths, landing prediction
  StratoTrace.Sdr        SoapySDR P/Invoke, device registry, IQ replay and recording, WAV reader
  StratoTrace.Dsp        NCO + decimating FIR channel extractor, FFT, carrier detection, FM demod
  StratoTrace.Decoders   decoder process host, JSON parser, dft_detect classifier
  StratoTrace.Data       EF Core SQLite catalogue, SondeHub upload, SondeHub site import (not yet used by the app)
  StratoTrace.Mapping    placeholder (the map currently lives in StratoTrace.App)
  StratoTrace.Export     CSV / KML / GPX writers
  StratoTrace.Rotator    rotctld and Easycomm clients
tests/                   xUnit tests, plus a stub decoder used by the process-host tests
installer/               Inno Setup script and build-installer.ps1
native/                  decoder build script and stream-read patch (binaries are git-ignored)
```

`StratoTracePlan.md` is the design document. `UserManual.md` is the user guide.

## Data locations

| What | Where |
|---|---|
| Settings, sonde database, logs | `%LOCALAPPDATA%\StratoTrace` |
| IQ captures, flight logs | `Documents\StratoTrace` (`captures`, `flights`) |

Earlier versions were called RadioSonde. On first start, StratoTrace moves the old `RadioSonde` folders to these locations.

## Licensing

Copyright (C) 2026 Fredric Feldman.

StratoTrace is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version. It is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See [LICENSE](LICENSE) for the full text.

The rs1729 decoders are GPL-3.0. StratoTrace keeps them at arm's length: they run as separate processes and exchange only IQ samples and JSON over stdio, and none of their code is linked into the app. `native/patches/rs-stream-read.c.inc` changes GPL code, so it is GPL-3.0 itself. [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) sets out the rules that keep this boundary in place, and what you must do if you distribute the decoder binaries.

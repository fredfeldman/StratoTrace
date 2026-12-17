# StratoTrace User Manual

Version 1.5.0

StratoTrace receives weather-balloon radiosondes with a software-defined radio (SDR), decodes their telemetry, and tracks each flight on a map. It can decode several sondes at once, predicts where each one will land, keeps a catalogue of every sonde it has heard, and can share what it receives with [SondeHub](https://tracker.sondehub.org).

This manual covers installing StratoTrace, each part of the window, and how to get the best reception. To build StratoTrace from source, see the [README](README.md).

## Contents

1. [What you need](#1-what-you-need)
2. [Installing](#2-installing)
3. [Quick start](#3-quick-start)
4. [Trying it without a radio](#4-trying-it-without-a-radio)
5. [The main window](#5-the-main-window)
6. [Radio tab](#6-radio-tab)
7. [Decode tab](#7-decode-tab)
8. [Map tab](#8-map-tab)
9. [Sondes tab](#9-sondes-tab)
10. [Settings tab](#10-settings-tab)
11. [Getting good reception](#11-getting-good-reception)
12. [Supported sondes](#12-supported-sondes)
13. [Files and folders](#13-files-and-folders)
14. [Troubleshooting](#14-troubleshooting)
15. [Licence](#15-licence)

---

## 1. What you need

- **A Windows 10 or 11 PC (64-bit).**
- **An SDR** that SoapySDR supports, such as a HackRF One, an SDRplay RSP (RSPdx, RSP1A and others), an RTL-SDR, an Airspy or a bladeRF.
- **An antenna for 400–406 MHz.** A simple vertical or a discone works. A sonde high in the sky can be heard 200–300 km away with a good antenna.
- **SoapySDR,** which StratoTrace uses to talk to the radio. The easiest way to get it is [PothosSDR](https://downloads.myriadrf.org/builds/PothosSDR/), which includes SoapySDR and drivers for most radios. Some other SDR programs install their own copy of SoapySDR, and StratoTrace can use that too.
- **For SDRplay radios,** SDRplay's own API from [sdrplay.com](https://www.sdrplay.com), and preferably SDRconnect from the same place. StratoTrace reaches SDRplay radios through them directly, not through SoapySDR (see **Use SDRconnect** below).
- **For bladeRF radios,** Nuand's bladeRF software for Windows from [nuand.com](https://www.nuand.com), which installs `bladeRF.dll`, the USB driver and the FPGA images. StratoTrace opens bladeRFs through it directly, so no SoapySDR module is needed for them.

You don't need .NET: the installer includes everything StratoTrace runs on.

## 2. Installing

1. Install PothosSDR (or another SoapySDR) and, for SDRplay radios, the SDRplay API.
2. Run `StratoTrace-1.5.0-Setup.exe`.
3. Accept the licence (GPL-3.0), read the notes page, and choose where to install. StratoTrace installs just for you, with no administrator prompt; the default folder is `%LOCALAPPDATA%\Programs\StratoTrace`.
4. Optionally tick **Create a desktop shortcut**, then finish. StratoTrace can start straight away.

The installer adds StratoTrace and a **Licences** shortcut to the Start menu.

**Where StratoTrace looks for SoapySDR.** It checks, in order: the `STRATOTRACE_SOAPY_DIR` environment variable, the `bin` folder under `SOAPY_SDR_ROOT`, a `native\soapysdr\bin` folder inside the install folder, `C:\Program Files\PothosSDR\bin`, and a SkyRoof install in `C:\Program Files\Afreet\SkyRoof`. If SoapySDR is somewhere else, set `STRATOTRACE_SOAPY_DIR` to the folder that holds `SoapySDR.dll`.

**Upgrading.** Run the newer installer over the old one. Your settings, sonde history, flights and recordings are kept.

Versions 1.0.0 and 1.0.1 installed for all users and needed administrator permission. If one of those is installed, the installer offers to remove it first. Removing it asks for administrator permission this one time.

**Installing for all users.** To install in Program Files for everyone on the PC, run the installer from a command prompt with `/ALLUSERS`. This needs administrator permission.

**Uninstalling.** Use **Settings → Apps** in Windows. Your data stays in your user folders (see [Files and folders](#13-files-and-folders)); delete those folders yourself if you want it gone.

## 3. Quick start

Receiving your first sonde:

1. Connect the radio and start StratoTrace.
2. Go to **Settings** and enter your station's latitude, longitude and altitude. This is what azimuth, elevation and distance are measured from.
3. On the **Radio** tab, choose your radio under **Device** and click **Start**. The spectrum and waterfall start moving.
4. Set **Frequency (MHz)** to the middle of the range where sondes are launched near you, for example `403.0` or `404.5`, and press Tab.
5. Set the gain by hand: untick **AGC** and raise **Gain** until the noise floor on the spectrum lifts by a few dB. See [Getting good reception](#11-getting-good-reception).
6. Wait for a sonde to appear: a narrow signal that shows on the waterfall as a steady line or a series of short bursts about one second apart.
7. Click **Find sondes in window**. After about two seconds, the list on the right shows what it found.
8. Click **Decode** under a candidate. StratoTrace identifies the sonde type and starts a decoder.
9. Go to the **Decode** tab to see the telemetry, and the **Map** tab to see the track.

If you know the sonde's frequency, you can skip steps 7–8: on the **Decode** tab, pick the type, type the frequency and click **Add decoder**.

## 4. Trying it without a radio

**Replay a recording.** Click **Replay capture...** on the Radio tab and choose an IQ recording. Use one you made with **Record IQ**, or a stereo IQ `.wav` recorded by another SDR program. Click **Find sondes in window**, then **Decode**, and the sonde appears on the Decode and Map tabs.

**Use the simulator.** Pick a sonde type in the box next to **Simulate**, or **All types**, and click **Simulate**. StratoTrace makes up sonde signals in receiver noise, so you can see what each type looks like on the spectrum and waterfall. Each simulated signal has its type's real symbol rate, line coding and sync header, and is labelled on the spectrum. The data inside is random, so simulated signals show what a type looks like but don't decode into telemetry.

Sondes from a replay or the simulator are never saved to your history or sent to SondeHub. While you replay, the Map tab marks the flight **(replay, not saved)**.

## 5. The main window

The window has five tabs:

| Tab | What it is for |
|---|---|
| **Radio** | Choose and control the radio, watch the spectrum and waterfall, find sondes, record and replay IQ, simulate. |
| **Decode** | Run decoders and see each sonde's telemetry. |
| **Map** | Each flight's track, its altitude profile, and the landing prediction. |
| **Sondes** | Every sonde ever heard, and a list of common sonde frequencies. |
| **Settings** | Your station's position, display units and SondeHub uploading. |

The status bar along the bottom shows what the app is doing, and any problem found at startup, such as a sonde catalogue that couldn't be opened. Each tab also has its own status line at the bottom.

**Keyboard:** press Ctrl+Tab to move between tabs. Underlined letters show when you hold Alt: press Alt and the letter to use that button or jump to that box. Text boxes and lists are labelled for screen readers, and secondary text uses the Windows grey, so high-contrast themes apply.

StratoTrace remembers your radio, frequency, sample rate, antenna, gain, map options, settings, the window's size and position, and the tab you had open between sessions. They're saved a moment after you change them, so they survive a crash or Windows shutting down. Replaying a recording or running the simulator doesn't change the radio frequency and sample rate that are saved.

## 6. Radio tab

### Choosing the radio

- **Device:** the radios SoapySDR can see, plus SDRplay radios and bladeRFs, which StratoTrace opens itself. Click **Refresh** after plugging a radio in. Looking for radios and opening one can take a few seconds; the window stays usable meanwhile.
- **Use SDRconnect:** shown for an SDRplay radio when SDRconnect is installed, and on by default. StratoTrace then receives the radio through SDRconnect's engine, started hidden in the background, instead of SDRplay's API service. On some PCs the API service loses the radio after a while; SDRconnect reaches it over USB itself and is steadier. It also makes an unplugged radio easy to recover: the engine is restarted with a clean slate. Starting takes about 5 seconds. SDRconnect sets the IF gain itself, so **Gain** only sets the LNA, and it has no bias-T or **PPM** control. Untick it to use the API service instead. SDRconnect's own window must not be using the radio at the same time. The setting applies at the next **Start**.
- **Start / Stop:** open the radio and start or stop receiving. You can't change the device or sample rate while receiving. **Stop** also stops every decoder and any recording, since they use the radio's samples. If the radio is unplugged or its stream fails while receiving, StratoTrace says why and keeps trying to open it again: after 2, 5, 10 and 20 seconds, then every 30 seconds. When the radio is back, the decoders that were running start again on the same frequencies. A recording isn't restarted. Press **Stop** to give up waiting. A replayed recording or the simulator just stops when it ends.
- The line under the plots describes the open radio and its settings. The line below that shows the tab's status.

### Tuning

- **Centre frequency (MHz):** the centre of the window the radio receives, where its DC spike is. Type a value and press Tab or click elsewhere to apply it. You can retune while receiving, except while recording, sweeping the band or replaying a recording; the box is greyed out then, and its tooltip says why. If the tuning frequency would end up outside the new window, or on the spike, it moves with the centre to just above it. A frequency outside the radio's range is changed to the nearest one it can tune, and the status line says so. If a value can't be read, the box gets a red border and its tooltip says why.
- **Tune (MHz):** the signal you're interested in, marked with an orange line on the spectrum and waterfall. **Listen** plays it, and it's the Decode tab's **Frequency**, so **Add decoder** decodes it. While it's inside the window and at least 30 kHz from the centre, the radio is left alone. Tune onto the DC spike or outside the window and the centre moves so the signal sits a little above it (a fifth of the sample rate, at most 250 kHz), clear of the spike. Decoders keep running across the move. While recording, sweeping or replaying, the centre can't move, and the status line says so.
- **Step (kHz):** how far one arrow click, key press or mouse-wheel notch moves the centre or tuning frequency, and what a click on the spectrum snaps to: 1, 5, 10 (the default), 25 or 100 kHz.
- **Listen, volume and Mute:** the same controls as on the Decode tab; see [Listen](#listen).
- **Sample rate:** how wide the window is. At 2 MS/s you see 2 MHz, for example 403.0–405.0 MHz around 404.0. A wider window covers more sondes at once but uses more CPU. Once a radio has been started, only rates it supports are offered, and StratoTrace remembers them, so you can choose one before pressing **Start** next time. Before a radio has ever been started, typical rates are offered; if the radio doesn't support the one you pick, it uses the nearest one it has and the status line says so. The HackRF needs at least 2 MS/s, so lower rates aren't offered for it.
- **Antenna:** the radio's antenna input. It's listed as soon as you choose the radio: for bladeRF, SDRplay (through its API), RTL-SDR, HackRF and Airspy radios straight away, and for other radios once they've been started once, after which StratoTrace remembers it. On a bladeRF 2.0 micro, choose **RX1** or **RX2**; the bias-T powers whichever is selected.
- **PPM:** frequency correction for the radio's crystal, in parts per million. If sondes consistently appear a little off the frequencies you expect, set this to compensate. Most modern radios need 0.
- **AGC:** the radio's own automatic gain control. It's greyed out for radios without it. Ticking it turns **Auto** off.
- **Auto:** once the radio is running, StratoTrace sets the gain itself, for the best signal level. Twice a second it checks the IQ peak and steps the gain towards a peak between −25 and −10 dBFS: as much gain as possible while leaving the radio's converter room before it clips. Near clipping it comes down 6 dB at a time; when the level is low it goes up 3 dB (6 dB when very low), and after each change it waits a second for the radio to settle. It works on every radio, including ones without AGC. The gain slider shows what it chose and is greyed out while it's on. Ticking it turns **AGC** off, since the two would fight. It isn't used while replaying a recording.
- **Signal indicator:** the coloured dot after the gain rates the signal at the tuning frequency, by its SNR (signal-to-noise ratio): green **Good** (15 dB or more) decodes reliably, yellow **Fair** (8 dB or more) may drop frames, orange **Weak** is barely above the noise, and red **Overload** means the radio is clipping, so lower the gain or tick **Auto**. Grey means the radio is stopped or the tuning frequency is outside the window.
- **Gain (dB):** manual gain, used when AGC is off. The range depends on the radio; on a HackRF it covers the LNA, VGA and amplifier stages together. On an SDRplay, the first part of the slider takes away the LNA's attenuation, one LNA state per step (0 = most gain), and the rest raises the IF gain, 0–39 dB. Through SDRconnect, only the LNA part is there.
- **Bias-T:** sends DC power up the antenna cable to power a mast-head preamplifier. Only turn this on if you have a preamplifier that needs it. On some radios it can damage equipment that isn't expecting it. StratoTrace can switch the bias-T on SDRplay (not through SDRconnect), HackRF, Airspy, RTL-SDR (Blog V3 and later) and bladeRF 2.0 micro radios. The bladeRF has no PPM setting: its clock is trimmed at the factory, so the PPM box is ignored for it. On other radios, such as the Airspy HF+, the box is greyed out. If the radio doesn't accept the setting, the status line says so.

### Spectrum and waterfall

The upper plot is the **spectrum**: signal strength (dBFS) across the window. The lower plot is the **waterfall**: the same spectrum over time, newest at the top, with brighter colours for stronger signals. The axis along the bottom is in MHz.

**Tuning without typing.** You don't need to type frequencies:

- **Click** the spectrum or waterfall to tune there, snapped to the step.
- **Turn the mouse wheel** over either plot to step the tuning frequency up or down.
- **Right-click** either plot to move the radio's centre there.
- **The ▲ and ▼ buttons** beside **Centre frequency** and **Tune** step them up or down; hold one to keep going.
- **The mouse wheel, or the Up and Down keys,** over either box do the same.

Everything steps by **Step**. Hold Shift to go ten steps at a time, or Ctrl for a hundred. The plots stay fixed on the radio's window; they don't pan or zoom.

**Reading a frequency.** Move the mouse over either plot. A dashed line follows the mouse on both plots, and a label shows the frequency under it. On the spectrum the label also shows the signal level.

**What sondes look like.** Most sondes send one frame per second. On the waterfall that's a narrow trace, usually 5–15 kHz wide, either continuous or broken into regular bursts. Each type has its own shape; the simulator shows them side by side.

**The centre spike.** Radios such as the HackRF have no built-in correction for a DC offset, which shows as a spike at the exact centre frequency. StratoTrace removes it in software for those radios. It also avoids putting a sonde on the exact centre: when you tune to a sonde from a candidate or the Sondes tab, the radio is tuned a little to one side so the sonde sits clear of the middle.

### Decode status

The box above the status lines shows what reception is like right now, so you can watch it while you change the gain, antenna or frequency. It refreshes twice a second.

- **IQ peak:** the strongest sample from the radio, in dB below full scale (dBFS). At −1 dBFS or above the radio is clipping, and the line turns red and says to lower the gain. Below −45 dBFS it says to raise the gain. Anything in between is fine.
- **One line per running decoder:** its type and frequency, the sonde's serial number, **SNR** (the sonde's signal above the noise floor, smoothed over a few seconds), **Frames** (decoded in the last minute; about 60 /min is a perfect link for most types), **Last frame** (how long ago one arrived), and the decoder's status. "outside window" means the sonde isn't in the tuned window.

When you change something, **Last frame** shows the effect within seconds; **Frames** takes up to a minute to settle.

### Finding sondes

The panel on the right finds sondes for you.

- **Find sondes in window:** averages about two seconds of spectrum across the current window and lists the signals above the noise. Sondes use two-tone frequency-shift keying (FSK), so signals that show a matching pair of tones are listed first.
- **Watch for new sondes:** looks at the window every 30 seconds while the radio runs and identifies any signal that isn't already being decoded, so a sonde launched later is found without another click. The line below the switches says what it last did. A new sonde is added to the candidate list; a signal that isn't recognised as a sonde is left alone for 5 minutes before it's tried again. The setting is remembered.
  - **Decode them automatically:** start a decoder for each new sonde instead of only listing it. Decoders started this way stop on their own after 3 minutes without a single frame, once their sonde has been silent for 15 minutes (landed or out of range), or if their decoder keeps crashing; that signal is then left alone for 10 minutes. Decoders you start yourself are never stopped for you.
- **Band (from – to MHz) and Sweep band:** retune the radio step by step across the band, 400–406 MHz by default, and list everything found. Sweeping interrupts reception, so it's only available while no decoders are running and nothing is being recorded. A recording can't be swept.
- **Cancel sweep:** stop a sweep part-way through.
- **Decode all candidates:** identify and decode every candidate inside the current window that isn't already being decoded, one after another, until the decoder limit is reached.

Each candidate in the list has two buttons:

- **Decode:** identify the sonde type and start a decoder for it, without retuning. Other decoders keep running.
- **Tune here:** retune the radio so the candidate is in the window, and set up the Decode tab with its frequency and type. The sonde is placed off-centre, away from the spike at the centre of the window, even if you tune before clicking **Start**. Retuning moves the window, so decoders whose sondes fall outside it lose them.

**How identification works.** Before decoding, StratoTrace records a few seconds of the signal and runs it through `dft_detect`, which recognises each type by its sync pattern. If it can't identify the signal, the status line says so; you can still choose a type yourself on the Decode tab.

### Recording IQ

The box above the plots records exactly what the radio receives, so you can replay it later.

- **● Record IQ:** start recording. Only available while receiving.
- **■ Stop:** stop recording. The status shows the file name and the number of samples.
- **Note:** optional text saved with the recording, for example the place or the sonde. It's saved when the recording stops, so you can type it while recording.
- **Open folder:** open the recordings folder, `Documents\StratoTrace\captures`.

Recordings are saved as raw 32-bit float IQ (`.cf32`) named by date, time, frequency and sample rate, for example `20261206-143000_404.000MHz_2000ksps.cf32`. Next to each one, a `.json` file records the frequency, sample rate, radio, antenna and note. Recordings grow quickly: about 16 MB per second at 2 MS/s.

### Replaying a recording

- **Replay capture...:** play back a `.wav` or `.cf32` recording as if it were the radio. A `.cf32` file has no frequency or sample rate of its own, so it needs its `.json` file next to it; a `.wav` file carries them in its header.
- **Open IQ Wave...:** play back a stereo IQ `.wav` file, such as one recorded by another SDR program.

During a replay, everything works as with a real radio, except that nothing is saved or uploaded.

### Simulating

- **Simulation type box:** **All types** (one sonde of each type, spread across the window) or a single type. Hover over the box to see a description of the chosen type's signal.
- **Simulate:** start the simulator in place of the radio. Each signal is labelled with its type on the spectrum.

The simulated sondes stay on fixed frequencies; retuning moves the window over them, as with a real radio. To change the sample rate, stop and start the simulator again.

## 7. Decode tab

### Starting and stopping decoders

- **Sonde type:** the type to decode. Only types whose decoder is installed are listed.
- **Frequency (MHz):** the sonde's frequency. It's the same as the Radio tab's **Tune**: changing either changes both, and clicking the spectrum sets it.
- **Add decoder:** start a decoder for this type and frequency, alongside any already running.
- **Stop selected:** stop the decoder selected in the Active decoders list.
- **Stop all:** stop every decoder.
<a id="listen"></a>
- **Listen:** plays the tuning frequency on your sound device: the radiosonde buzz, handy for checking by ear that a signal is really a sonde. Clicking a decoder in the Active decoders list tunes to its sonde, so you hear that one; clicking the Radio tab's spectrum tunes anywhere else. The slider next to it sets the **volume**, and **Mute** silences it without stopping. Volume and mute are remembered, and the same controls are on the Radio tab. Listening reads the radio on its own, so it never slows a decoder down; if the computer can't keep up, the sound breaks up first. It stops when the radio stops.

**Decoding on the centre spike.** On a radio without DC offset correction, such as the HackRF, the exact centre frequency carries the radio's own spike, which can hide a sonde completely. If you start a decoder within 10 kHz of the centre on such a radio, the decoder still starts, but the status line, **Decoder output** and the decoder's Status column warn you. If nothing decodes, retune so the sonde is at least 50 kHz off-centre; **Tune here** on the Radio tab does this for you.

The radio must be running first, and the frequency must be inside the radio's window. StratoTrace runs up to half as many decoders as your PC has processor cores, between 2 and 8. It won't start a second decoder on a frequency that already has one.

### Active decoders

Each running decoder has a row:

| Column | Meaning |
|---|---|
| Type, Frequency | What it decodes and where. |
| Serial | The sonde's serial number, once a frame is decoded. |
| Frames | Frames decoded so far. |
| Rate | Frames per minute over the last minute. About 60 means every frame is getting through. |
| Alt | The latest altitude. |
| From station | Azimuth, elevation and distance from your station. |
| Lost | The share of the radio's samples this decoder lost over the last minute because the PC couldn't keep up. Lost samples mean missed frames: run fewer decoders or a lower sample rate. |
| Restarts | How often the decoder program has been restarted after stopping unexpectedly. |
| Status | What the decoder is doing. |

### Latest frame

The panel on the left shows the newest frame from the decoder selected in the Active decoders list:

- serial and subtype;
- altitude, position (latitude and longitude), climb rate and ground speed;
- azimuth, elevation and distance from your station;
- temperature and humidity, where the sonde reports them;
- the number of GPS satellites and the battery voltage.

Values the sonde doesn't send show **—**.

### Frames and decoder output

- **The frames table** lists the decoded frames: frame number, time (your PC's local time, as everywhere in StratoTrace), position, altitude, climb, speed, heading, temperature, humidity, satellites, and azimuth, elevation and distance from your station.
- **Decoder output** shows the decoders' own messages. It's useful when something isn't decoding.

## 8. Map tab

The map shows OpenStreetMap, or aerial imagery if you choose it. Map and aerial tiles are downloaded from the internet and kept on disk for 60 days, each in their own folder, so any area you have looked at before still shows without a connection, which helps when chasing a sonde out of mobile coverage. To prepare for a chase, look over the area at the zoom levels you'll want while you're still online. The map opens on your station if you've entered its position in Settings.

### Controls

- **Flight:** the flight the summary, altitude plot and prediction describe. Flights reloaded from earlier sessions show the date they were first heard. A flight from a replay is marked **(replay, not saved)**.
- **All flights:** draw every flight, each in its own colour, instead of only the selected one.
- **Follow:** keep the map centred on the selected flight as new positions arrive, and when that flight lands or hasn't been heard for 2 minutes, switch to the next flight that is still being received. If you pick a flight yourself, Follow stays on it; turn Follow off and on again to hand the choice back. You can pan the map freely between positions.
- **Show track:** draw the flight's path.
- **Received frames:** mark each position where a frame was received. Gaps in the dots show where reception dropped out.
- **Predict landing:** calculate and draw the predicted descent and landing spot.
- **Chase vehicles:** show the cars chasing sondes, as reported to SondeHub by other users' chase apps. Each one is drawn as a purple car with its callsign. Only cars within 300 km (186 mi) of your station, a sonde heard in this session or the predicted landing spot are shown. StratoTrace fetches the last half hour of reports once, then follows SondeHub's live feed, so cars move as soon as they report. It drops a car that hasn't reported for 10 minutes. It only reads positions; it never sends anything to SondeHub. A note beside the box says how many cars are shown, or why there are none, for example if SondeHub can't be reached. It's off by default.
- **Range ring:** draw a ring around your station at the farthest distance a sonde has been received, with a dot where that was. The note beside the box gives the distance, the sonde and the date. Every flight saved from a live radio counts, including flights you've cleared from the map; replays never count. The record is measured from your station's position in Settings, so it's worked out again if you change that. Positions more than 1,000 km away are ignored as corrupt. It's on by default.
- **Base map:** choose **Map** for OpenStreetMap's roads and towns, or **Aerial** for satellite imagery. The imagery is EOxCloudless by EOX, a cloud-free picture made from Copernicus Sentinel-2 images. It shows fields, woods, rivers and towns, but not single trees or cars, and it isn't sharper past a certain zoom. It's free for non-commercial use, and the credit in the corner of the map must stay visible. Map is the default.

These options take effect straight away and are remembered.
- **Zoom to flight:** fit the selected flight on the map.
- **Clear:** remove all flights from the map, after asking you to confirm. The flight logs stay on disk, but flights from before you cleared aren't reloaded when you restart. A sonde still being received starts a new track.
- **Export KML:** save the selected flight for Google Earth.
- **Export GPX:** save the selected flight as a GPX track for mapping and GPS apps.

The flight's phase (Ascent, Burst, Descent or Landed) is shown at the end of the controls.

The latest position of the selected flight shows what the sonde is doing: a red balloon while it rises, an orange parachute once the balloon has burst, and the sonde on the ground with its parachute beside it once it has landed. The sonde box marks the exact position.

### Summary and altitude plot

- **The summary line** gives the serial, altitude, climb rate, number of points, burst altitude once the balloon has burst, and azimuth, elevation and distance from your station. If the flight hasn't been heard recently, it says when it was last heard.
- **The prediction line** gives the predicted landing spot, its distance and bearing from your station, and the local time of landing with a countdown that keeps running between frames. If the sonde hasn't been heard for 2 minutes, it says how old the data is. Once the sonde has landed, it gives where it landed instead. A prediction needs at least 10 positions covering 30 seconds of flight.
- **The altitude plot** under the map shows altitude over time for the selected flight.

### How the landing prediction works

StratoTrace predicts the landing without any weather forecast or internet connection. On the way up, the sonde measures the wind at every altitude it passes through; StratoTrace uses those winds to work out how far the sonde will drift as it falls back down.

- **After burst,** it uses the sonde's own measured descent rate.
- **Before burst,** the prediction is hypothetical. It continues the climb to an assumed 32,000 m burst and then assumes a parachute descent of 5.5 m/s at sea level, faster in the thinner air higher up. The prediction line says "If it bursts at ..." to show this.
- **The landing is worked out for sea level.** Over high ground the sonde lands sooner and closer to the track than predicted.

The prediction gets better as the flight goes on. Near the end of the descent it's usually within a few kilometres.

### Flights after a restart

Every frame decoded from a live radio is logged, and the map reloads those flights when StratoTrace starts. This means a flight you were tracking is still on the map after you restart. A sonde heard in several sessions is joined into one flight.

## 9. Sondes tab

### The sonde catalogue

The left side lists every sonde StratoTrace has decoded from a live radio, newest first. For each sonde it shows the serial, type, frequency, when it was last heard, frames received, last and highest altitude, last position, azimuth and distance from your station, and subtype.

- **Search:** filter by serial number or notes.
- **Type:** show one sonde type only.
- **Last 24h only:** hide sondes not heard in the last day.
- **Refresh:** reload the list. It also reloads by itself every 30 seconds.
- **Tune to sonde:** retune the radio to the selected sonde's last frequency, and set up the Decode tab with its frequency and type. Double-clicking a row does the same. Click **Add decoder** on the Decode tab to start decoding.

The line under the list says how many sondes are shown, and how many there are in all when a filter hides some. If the catalogue can't be opened, the line says why and the status bar shows it too; decoding, the map and SondeHub still work.

Sondes from replays and the simulator are never added to the catalogue.

### Frequency plan

The right side lists common sonde frequencies, as a starting point for where to listen:

- **Europe:** every 100 kHz from 400.5 to 406.0 MHz.
- **North America:** every 500 kHz from 400.5 to 406.0 MHz.
- **Common:** a few frequencies used in many places.

Choose a **Region** to filter the list. Select a frequency and click **Tune to channel** to retune the radio and set up the Decode tab.

The list is a general guide, not your local schedule. To find out what's launched near you, look at [SondeHub's tracker](https://tracker.sondehub.org) for sondes in your area and their frequencies.

## 10. Settings tab

### Station

- **Receiver latitude / longitude:** your station's position in decimal degrees. Use negative numbers south of the equator and west of Greenwich. Type the decimal separator Windows uses for your region (a comma in much of Europe). A latitude outside ±90 or a longitude outside ±180 is shown in red and isn't saved.
- **Receiver altitude:** your antenna's height above sea level, in the display units.

Azimuth, elevation and distance to each sonde are measured from this position. It's also your station's position on the SondeHub map, if you choose to share it.

### Display

- **Units:**
  - **Metric:** m, km, km/h, m/s, °C.
  - **Imperial:** ft, mi, mph, ft/min, °F.

  Positions are always in decimal degrees. The change applies everywhere straight away.

### SondeHub

[SondeHub](https://tracker.sondehub.org) collects sonde telemetry from receiving stations worldwide and shows it on a live map. Your data helps chasers and other listeners follow flights.

- **Upload decoded sondes to SondeHub:** turn uploading on. **For now this is greyed out and nothing is sent to SondeHub**, until SondeHub has checked StratoTrace's sample data (see below).
- **Callsign:** your station's name on SondeHub, usually your amateur radio callsign. It's required for uploading.
- **Antenna:** a short description of your antenna, shown with your station.
- **Contact e-mail (optional):** lets SondeHub contact you about your uploads.
- **Show my station on the SondeHub map:** share your station's position from the Station settings above. It isn't sent while test mode is on.
- **Test mode:** SondeHub checks the sonde data but doesn't store it, and your station isn't listed.
- **Open upload logs:** open the folder where each batch is saved: what was sent, or while uploads are disabled, what would have been sent.

Uploads are sent in batches every 15 seconds (every 30 seconds for DFM sondes). Frames from replays and the simulator, encrypted sondes and frames without a GPS fix are never sent.

**New software needs SondeHub's approval.** SondeHub only accepts data from software it has checked, so uploading is disabled in this version. While it is, StratoTrace still writes each frame it would upload to the upload logs whenever a callsign is entered, without sending anything. Collect at least 30 minutes of logs for each sonde type and send them to support@sondehub.org. Uploading will be turned on in a later version once SondeHub has approved StratoTrace. The status line next to **Open upload logs** shows how uploading is going, including any refusals and why frames were held back (for example, a PC clock that is wrong or a sonde without a GPS fix). The status bar at the bottom of the window also shows a short SondeHub summary while uploading is on.

Data uploaded to SondeHub is shared under the CC BY-SA licence.

### AeroHub

[AeroHub](https://github.com/fredfeldman/AeroHub) is an aviation monitoring console. StratoTrace can share the sondes it decodes with it, so they appear live on AeroHub's map and in its RadioSonde Telemetry panel alongside aircraft.

- **Share decoded sondes with AeroHub:** turn sharing on. StratoTrace then serves a small read-only feed that AeroHub connects to.
- **Port:** the port the feed listens on, 5158 unless you change it. Choose another if the status line says the port is in use.
- **Allow AeroHub on other computers on my network to connect:** off, only AeroHub on this computer can connect. Turn it on when AeroHub runs on another PC; Windows may ask whether to let StratoTrace through the firewall. Only private network addresses are accepted by AeroHub.
- **Copy address:** copies the address to enter in AeroHub, for example `http://localhost:5158`.

In AeroHub, go to **RadioSonde Telemetry**, enter the address under **StratoTrace Receiver Feed**, and select **Connect**. AeroHub remembers it and reconnects by itself whenever StratoTrace is running; the status line here shows whether AeroHub is connected.

Each sonde's latest frame is sent when AeroHub connects, then every new frame as it is decoded. Frames from replayed recordings and frames without a GPS fix aren't shared. For programs other than AeroHub: `GET /api/sondes` returns the latest frame of each sonde heard in the last 15 minutes as JSON, and `GET /events` is a server-sent event stream with one `sonde` event per frame.

## 11. Getting good reception

A sonde you can see on the waterfall isn't always strong enough to decode. Decoders need roughly 8–10 dB of signal above the noise within the sonde's own 10 kHz or so. A trace that is only just visible on a wide waterfall is usually below that.

### Gain

Gain matters more than anything else you can change in the app.

- **Set gain by hand.** AGC tends to react to the sonde's bursts and to strong signals elsewhere in the window, and can wipe out frames. Untick **AGC** and set **Gain** yourself.
- **Find the right level.** Raise the gain until the noise floor on the spectrum rises by a few dB. Beyond that point, more gain only adds overload and spurious signals. Watch [Decode status](#decode-status) on the Radio tab as you go: keep the IQ peak out of the red, and settle where SNR and Frames are highest.
- **HackRF One:** a low gain such as 20 dB is far too low. Start with LNA around 32–40 dB and VGA around 20–30 dB. Add the 14 dB amplifier only if there are no strong transmitters nearby.
- **SDRplay (RSPdx and others):** turn AGC off and set the gain by hand; this works noticeably better.

### Hardware

- **A preamplifier (LNA) at the antenna** with a 400–406 MHz band-pass filter usually gains 5–10 dB, more than any software setting. It also stops strong signals outside the band from overloading the radio. Use **Bias-T** to power it if it's designed for that.
- **A better or higher antenna,** with a clear view of the sky and the horizon.
- **Shorter or lower-loss cable** between the antenna and the radio.

### Tuning

- **Keep the sonde inside the window,** away from the edges. Decoders can't use the outer 2.5% of the window at each side.
- **Use a narrower window** if your PC struggles; it also reduces strong signals elsewhere in the band.
- **Set PPM** if sondes consistently sit off their published frequency.

### What the decoders do

StratoTrace runs the decoders with error correction on. RS41 sondes, the most common type, also get an extra repair step that guesses the least reliable bits when ordinary correction fails. On a weak test recording this got about three times as many frames through near the limit of reception.

## 12. Supported sondes

| Type | Decoded | Notes |
|---|---|---|
| Vaisala RS41 | Yes | The most common sonde worldwide. Encrypted military RS41s (RS41-SGM) can't be decoded. |
| Vaisala RS92 | Yes | Older Vaisala sonde. |
| Graw DFM-09, DFM-17 | Yes | |
| Meteomodem M10, M20 | Yes | |
| InterMet iMet-54 | Yes | |
| Meisei iMS-100, RS-11G | Yes | Used mainly in Japan. |
| Lockheed Martin LMS6 (403 MHz) | Yes | Used mainly in the United States. |
| InterMet iMet-4 | Yes | The sonde sends no serial, so StratoTrace names it IMET- and 8 characters, worked out from when it was switched on and its frequency, the same way radiosonde_auto_rx does, so both name a sonde alike on SondeHub. |
| Meteo-Radiy MRZ | Yes | Used mainly in Russia and nearby countries. |

## 13. Files and folders

| What | Where |
|---|---|
| Settings | `%LOCALAPPDATA%\StratoTrace\settings.json` |
| Sonde catalogue (database) | `%LOCALAPPDATA%\StratoTrace\stratotrace.db` |
| Program logs | `%LOCALAPPDATA%\StratoTrace\logs` |
| SondeHub upload logs | `%LOCALAPPDATA%\StratoTrace\sondehub` |
| Flight logs (one CSV per sonde per session) | `Documents\StratoTrace\flights` |
| IQ recordings | `Documents\StratoTrace\captures` |
| Exported KML and GPX | wherever you choose when exporting; the suggested name uses local time |
| Map tiles | `%LOCALAPPDATA%\StratoTrace\tiles` |
| Aerial tiles | `%LOCALAPPDATA%\StratoTrace\tiles-aerial` |

To open `%LOCALAPPDATA%`, type it into the File Explorer address bar.

**Flight logs** are plain CSV files with one row per frame, and open in Excel or any spreadsheet program. They're also what the map reloads flights from.

**Program logs** record what StratoTrace did, including the exact decoder commands. Include the latest one when reporting a problem. If something goes wrong unexpectedly, StratoTrace says where the logs are and offers to open the folder.

## 14. Troubleshooting

| Problem | What to try |
|---|---|
| **"SoapySDR was not found"** | Install PothosSDR, or set `STRATOTRACE_SOAPY_DIR` to the folder that holds `SoapySDR.dll`, then restart StratoTrace. Replay and Simulate work without it. |
| **No devices in the Device list** | Check the radio is plugged in and works in another SDR program, then click **Refresh**. Make sure SoapySDR is installed (PothosSDR), and for SDRplay radios the SDRplay API, or SDRconnect, and for bladeRFs Nuand's bladeRF software. A bladeRF can only be open in one program at a time, so close bladeRF-cli, SDR# or other programs using it. If SoapySDR is installed somewhere unusual, set `STRATOTRACE_SOAPY_DIR`. |
| **Start fails** | Another program may be using the radio; close it. Try a different sample rate. |
| **"SDRplay's API service ... isn't running"** | Without **Use SDRconnect**, StratoTrace reaches SDRplay radios through SDRplay's API service, and Windows doesn't restart it if it crashes. Close programs using the radio, run `Restart-Service SDRplayAPIService` in an administrator PowerShell, then click **Refresh**. If the radio still doesn't appear, restart StratoTrace. StratoTrace checks the service when you click **Refresh**, when a radio fails to start, and when an SDRplay radio stops while receiving. |
| **A spike in the middle of the spectrum** | That's the radio's DC offset. StratoTrace removes it for radios without built-in correction. If it still shows, the radio's driver may be reporting that it corrects DC offset itself when it doesn't. |
| **"Scan found no signals above the noise floor"** | No sonde may be in the air in your window. Most sites launch shortly before 00:00 and 12:00 UTC, and many launch at other times too. Try **Sweep band**, raise the gain, or check SondeHub's tracker for flights near you. |
| **"Could not identify the signal"** | The signal may be too weak, or not a sonde. Raise the gain and try again, or pick the type yourself on the Decode tab. |
| **"... is outside the tuned window"** | Retune so the sonde is inside the window, or use **Tune here**. |
| **"Channel limit reached"** | Stop a decoder you don't need. |
| **"No decoder built for ..."** | The decoder for that type isn't installed. Reinstall StratoTrace. |
| **The sonde is visible but won't decode** | Set the gain by hand (see [Getting good reception](#11-getting-good-reception)). Check **Decoder output** on the Decode tab for messages. Check the frequency matches the signal on the waterfall, using the mouse readout. |
| **"Warning: ... is on the radio's centre frequency"** | The decoder is on the HackRF's centre spike, which is usually not a sonde. Find the sonde on the waterfall, then use **Tune here** or retune so it's at least 50 kHz off-centre. |
| **Decoding stops when I retune** | Decoders only receive sondes inside the window. Retune back, or start new decoders for sondes in the new window. |
| **The map is blank** | Map tiles need an internet connection the first time an area is shown. Areas viewed in the last 60 days are kept and show offline. |
| **No landing prediction** | The flight needs at least 10 positions over 30 seconds first. Check **Predict landing** is ticked. A landed sonde shows where it landed instead. |
| **SondeHub refuses uploads ("This software is unknown to us")** | SondeHub hasn't approved StratoTrace yet. See [SondeHub](#sondehub). |
| **My replay isn't in the Sondes list or on SondeHub** | That's intended: replays are decoded but never saved or uploaded. |

## 15. Licence

StratoTrace is Copyright (C) 2026 Fredric Feldman. It's free software: you can redistribute it and change it under the terms of the GNU General Public License, version 3 or (at your option) any later version. StratoTrace comes with NO WARRANTY. The full licence is installed in the `licenses` folder, and is in [LICENSE](LICENSE) in the source.

The sonde decoders are separate programs from [rs1729/RS](https://github.com/rs1729/RS), also licensed under GPL-3.0. Their licence and complete source code are in the `licenses` folder. See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) for every third-party component StratoTrace uses.

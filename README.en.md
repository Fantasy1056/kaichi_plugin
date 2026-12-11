# SNAP Standalone

Language / 语言: **English** | [中文](README.md)

Turns the **SNAP v1.2.4 (Kaichi) VST3** guitar effect into a **standalone Windows application**:
the window *is* the plug-in's own editor, and the app drives the audio interface directly, so you
can play without opening a DAW.

![Screenshot](screenshot.png)

---

## Quick start

1. Double-click `SNAP Standalone.exe`. Lookup order (**root = the folder holding the exe**):
   1. a path passed on the command line (`"SNAP Standalone.exe" "D:\x\SNAP.vst3"`)
   2. **`root\SNAP_v1.2.4_Windows.vst3`** ← recommended: drop the plug-in next to the exe
   3. `root\SNAP.vst3`, `root\SNAP.vst3\Contents\x86_64-win\SNAP.vst3`
   4. the path remembered from a previous run (`plugin=` in `settings.ini`)
   5. development-tree fallbacks: `..\SNAP_v1.2.4_Windows.vst3`, `..\test\SNAP.vst3\...`

   So the easy layout is: `SNAP Standalone.exe` and `SNAP_v1.2.4_Windows.vst3` in the same folder.
2. The plug-in editor is live immediately (knobs, footswitches and the preset menu all work).
3. Audio defaults to the system capture/render devices (Focusrite USB Audio on the test machine),
   48 kHz, 64-frame buffer. Change it in **Audio Settings...**.

## User interface

| Item | What it does |
| --- | --- |
| **Preset ▸ Load preset...** | Load a `*.snappreset` (full component + controller state) |
| **Preset ▸ Save preset...** | Save the current sound to `*.snappreset` |
| **Preset ▸ Reset to default** | All parameters back to their defaults |
| **Bypass** | Input straight to output, bypassing the plug-in (best way to check the input path) |
| **Audio Settings...** | Driver mode (shared / exclusive / ASIO), devices, buffer, sample rate; reloads the plug-in on change |
| **Input gain** | -12 … +30 dB, to lift quiet pickups |
| **Language** | Auto (system) / 中文 / English; the app restarts to apply |
| **Info** | Plug-in name/vendor/version/VST SDK/buses/latency/parameter count/driver mode |
| **Status bar** | driver mode · sample rate · buffer · estimated latency · input/peak-hold/output level · CPU · parameters |

## How the UI language is chosen

* By default the app **follows the Windows display language** (Chinese Windows → Chinese UI,
  anything else → English).
* The **Language** menu in the toolbar pins it to `中文` or `English`. The choice is stored as
  `lang=auto|zh|en` in `%APPDATA%\SNAP Standalone\settings.ini`.
* Switching language restarts the app (the plug-in editor cannot be re-created in place);
  sound and device settings are preserved.

## The three audio modes (Audio Settings → Driver mode)

| Mode | Measured latency (48 kHz) | Good for | Notes |
| --- | --- | --- | --- |
| **WASAPI shared** | 64 frames ≈15 ms; 128 ≈19 ms; 256 ≈31 ms (host estimate) | default, most compatible | shares the device with everything else |
| **WASAPI exclusive** | ≈1 buffer (64 frames ≈1.3 ms + device) | onboard audio | takes the device; requires "Allow applications to take exclusive control" |
| **ASIO** | **≈17 ms** (Focusrite USB ASIO, driver reports in 301 + out 397 samples @128 frames) | audio interfaces | bypasses the Windows mixer; buffer is decided by the driver |

> The `≈ xx ms` figure in the status bar is an estimate: shared/exclusive use the host-side buffer
> (excluding the interface's AD/DA), ASIO uses the driver-reported numbers.
>
> **Easiest latency win:** in shared mode drop the buffer from 256 to 64/128. Focusrite USB ASIO
> only accepts 128 frames (`min=max=pref=128`); change the ASIO buffer in the driver's control panel.

### ASIO results on this machine

| Driver | Result |
| --- | --- |
| **Focusrite USB ASIO** | ✅ PASS — 128 frames, 374.8 callbacks/s (48000÷128 = 375, i.e. real time), CPU 0.12% |
| **ASIO4ALL v2** | ✅ PASS — 256 frames, 184.4 callbacks/s |
| Focusrite Thunderbolt ASIO | ❌ no matching hardware, `init` fails, host reports the error safely |
| Realtek ASIO | ❌ driver faults inside `init`, host catches it and reports the error |

Implementation notes: ASIO drivers are apartment-threaded COM classes, so they must be created on a
dedicated **STA thread** and instantiated with **the driver's own CLSID used as the IID**
(`IClassFactory::CreateInstance`). Drivers come with two vtable layouts (`0=init` or
`0=QI,1=AddRef,2=Release,3=init,…`), which the host detects at run time. A driver that faults during
`init` is contained with `[HandleProcessCorruptedStateExceptions]`, so it only fails the start
instead of killing the app.

## Troubleshooting

### 1. Wall of noise / level meter never moves (found and fixed)

The `audio diag` lines in `bin\app.log` showed what was happening:

* **The ASIO driver lies about its sample format.** Read the way the driver claims (float32), the
  input was "all-positive small values jumping around" — broadband noise at rms≈0.02. With the input
  forced to silence the plug-in output was **exactly 0**, proving the noise came entirely from the
  input data. The engine now probes raw bytes at run time (`asio detect:` in the log) and switches
  to int32 when int data is being read as float.
* **A floating input sits on a slowly drifting DC offset** (measured ≈ -54 dB). A high-gain amp model
  turns that into a constant hiss. A **~30 Hz one-pole high-pass (DC blocker)** now sits on the
  input — far below a guitar's low E (82 Hz), so no tone is lost.

If you still hear only hiss and plucking does nothing, check the signal path in this order:

1. Switch **Bypass** on: the host then sends the captured signal straight to the output.
   You hear the guitar → the input is fine and the issue is plug-in settings (turn the GATE knob to
   about -50, lower Drive/Level). You hear nothing → the signal never reaches Windows; continue.
2. On the interface: guitar in **INPUT 1**, **INST** LED on, **GAIN** at least 1/3.
3. In **Focusrite Control 2**, watch the Input 1 meter while you play (proves the ADC sees the guitar).
4. Windows: Settings → System → Sound → Input → "Analogue 1 + 2" → Properties: not muted, volume 100%
   (the host measured exactly that endpoint at 100%, unmuted).
5. The status bar's `in` / `pk` (peak hold) are the levels the host actually receives. `pk` should
   jump above -30 while you play; if it stays around -50 there is no signal at the capture side and
   the plug-in is not involved.

### 2. No sound after switching to ASIO / exclusive?

1. Make sure nothing else is holding the device (DAWs, browsers, OBS all grab ASIO). ASIO is exclusive.
2. The ASIO buffer is decided by the driver — use **Control panel...** to change it.
3. If the app vanishes when switching (some drivers fault during init), the next launch automatically
   falls back to shared mode and logs the reason.

### 3. "Exclusive mode rejected"?

Enable Settings → System → Sound → device → Properties → Advanced → **Allow applications to take
exclusive control of this device**. Some interfaces (Focusrite among them) never expose WASAPI
exclusive — use shared mode or ASIO instead.

## Requirements

* Windows 10 / 11 x64 (verified on Windows 11 10.0.26300)
* .NET Framework 4.8 (built into Windows 10 1903 and later)
* Any WASAPI device; capture is optional (the app runs output-only with silent input when absent)

## Layout

```
SNAP_Standalone\
  bin\SNAP Standalone.exe            ← the application
  bin\SNAP Host Diagnostics.exe      ← console self-test (load / window / audio / state)
  bin\app.log                        ← runtime log (load, sizes, parameter edits, audio stats)
  dist\                              ← packaged release (exe + docs + screenshots)
  build.ps1                          ← one-command rebuild
  src\                               ← all sources
  ref\vst3sdk\                       ← VST3 3.8 headers and reference implementation
  test\SNAP.vst3\                    ← the plug-in as a proper bundle
  tools\                             ← helper scripts (header fetch, screenshots, click tests)
```

### Sources (`src\`)

| File | Purpose |
| --- | --- |
| `Vst3Interop.cs` | VST3 ABI: IIDs (COM-compatible byte order), structs, delegate types |
| `HostObjects.cs` | Host-side COM objects (IHostApplication / IComponentHandler / IPlugFrame / IParameterChanges / IEventList / IBStream) |
| `Vst3Host.cs` | Plug-in lifecycle, buses, processing, editor view, state, input high-pass |
| `Wasapi.cs` | WASAPI shared/exclusive full-duplex audio engine |
| `Asio.cs` / `AsioBackend.cs` | ASIO engine (STA thread, layout + sample-format detection) |
| `AudioEngineApi.cs` / `AppSettings.cs` / `Localization.cs` | engine abstraction, settings, zh/en strings |
| `MainForm.cs` / `AudioSettingsForm.cs` / `Program.cs` | UI |
| `HostTest.cs` | self-test (built into `SNAP Host Diagnostics.exe`) |
| `Probe*.cs` / `Diag.cs` … | one-off reverse-engineering probes, kept for reference |

## What is (and is not) in this repository

Sources and docs only:

* **No plug-in binary.** `SNAP_v1.2.4_Windows.vst3` belongs to Kaichi - download it from
  <https://kaichi-naito.github.io/website/Plugin.html>.
* **No Steinberg VST3 SDK headers** (`ref\vst3sdk\`). Run `tools\fetch_vst3_ref.ps1` to fetch them.
* **No build output** (`bin\`, `dist\`) - `build.ps1` produces it.

After cloning: put the plug-in at `test\SNAP.vst3\Contents\x86_64-win\SNAP.vst3` (or next to the
executable) and run `build.ps1`.

## Rebuilding

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Only the .NET Framework 4.8 `csc.exe` that ships with Windows is used (C# 5 syntax). No Visual
Studio, no .NET SDK, no C++ toolchain, no network access. `/define:HAVE_ASIO` is added automatically
when `src\Asio.cs` is present.

## Known limitations

* Tuned for **SNAP v1.2.4**; other VST3 plug-ins should load but are untested.
* The editor is shown at the plug-in's fixed size (SNAP: 1034×659, not resizable).
* No MIDI input, no offline rendering, no plug-in scanner.
* Changing device/sample rate reloads the plug-in (save a preset first).
* Switching language restarts the app.

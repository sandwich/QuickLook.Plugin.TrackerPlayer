# QuickLook.Plugin.TrackerPlayer

QuickLook preview plugin that plays tracker music modules:

| Extension | Format |
|---|---|
| `.mod` | ProTracker / Soundtracker / multi-channel (xCHN, xxCH) MOD |
| `.s3m` | Scream Tracker 3 |
| `.xm`  | FastTracker 2 Extended Module |
| `.it`  | Impulse Tracker (including IT214/IT215 compressed samples) |
| `.669` | Composer 669 and UNIS 669 |
| `.stm` | Scream Tracker 2 |
| `.mtm` | MultiTracker |

It uses its own C# player engine, so it needs no native libraries and nothing to download. It is a single DLL that targets .NET Framework 4.6.2, like QuickLook itself.

## Install
1. Download `QuickLook.Plugin.TrackerPlayer.qlplugin` from the [latest release](https://github.com/sandwich/QuickLook.Plugin.TrackerPlayer/releases/latest).
2. Select the file in Explorer and press **Space**.
3. Click **Install** in the QuickLook window, then restart QuickLook (right-click the tray icon, Quit, and start it again).

## Features
- Playback starts automatically, with Play/Pause, a seek bar, a Loop toggle and elapsed/total time.
- Shows the current order, pattern and row, plus the song message and the instrument and sample names (where trackers often hid messages).
- Detects multiple sub-songs (such as game music packs or songs separated by end-of-song markers) and lets you switch between them.
- Rendering runs ahead in the background (about 300–1500× real time), so seeking is instant.
- The plugin checks the file header, so camcorder `.mod` videos still go to the built-in video viewer.

## Engine coverage
- Amiga and linear frequency modes, finetune / C2SPD / C5Speed / relative-note tuning.
- Instruments with volume, panning and pitch envelopes (loops and sustain loops), fadeout, key-off and note fade, and auto-vibrato.
- IT New Note Actions (cut, continue, note off, fade), duplicate-check actions, and `S7x` controls.
- Forward, ping-pong and sustain sample loops, with 8- and 16-bit, signed or unsigned, and delta-encoded samples.
- Volume column commands for XM and IT.
- Effects: all of ProTracker's; FT2's `G H K L P R T X`; ST3/IT `A`–`Y` including `M N P T0x/T1x W Y` and `S5x S6x S7x SAx`. ST3-style shared effect memory and FT2/IT per-effect memory.
- Mixing: linear interpolation with volume ramping, at 44.1 kHz stereo. Playback stops when the song loops, or after 20 minutes at most.

Not supported: IT resonant filters (the filter envelope and `Zxx` MIDI macros), Y panbrello in S3M, AdLib channels, and MIDI output.

## Build
`powershell -ExecutionPolicy Bypass -File build.ps1` builds `bin\QuickLook.Plugin.TrackerPlayer.qlplugin`. It needs the Roslyn `csc.exe` from Visual Studio Build Tools. The build copies `QuickLook.Common.dll` from your QuickLook install into `lib\`.
`bin\RenderTest.exe <file> [out.wav]` renders a module offline. Set `TRACE=1` to also print the order progression, or `SUBSONG=<index>` to render a specific sub-song.

## License
GPL-3.0, the same as QuickLook. See [LICENSE](LICENSE).

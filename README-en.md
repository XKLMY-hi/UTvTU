# UTvTU · Vocal Production Workstation

**Edit, synthesize, mix and deliver vocals in one workspace.**

Built on [OpenUTAU](https://github.com/openutau/OpenUtau), currently targeting **Windows 10 / 11 x64**. Maintained by [XKLMY](https://github.com/XKLMY-hi), formerly OpenUTAU Plus.

[Download](https://github.com/XKLMY-hi/UTvTU/releases) · [Report an issue](https://github.com/XKLMY-hi/UTvTU/issues) · [简体中文](README.md)

**Upstream reference:** [OpenUTAU 0.1.577.16-alpha](https://github.com/openutau/OpenUtau/releases/tag/0.1.577.16-alpha) (`66810195`, 2026-12-12). Relevant upstream changes are selectively ported to UTvTU's architecture rather than merged wholesale.

## ✨ UTVocal 2.1 Alpha #1 (2026-12-25)

**The first UTvTU preview with our own UTVocal AI singing synthesis engine.** An experimental Windows x64 release with a bundled local CPU runtime and encrypted model assets. No separate Python installation or model download is required.

### UTVocal AI Singing Engine

[**UTVocal repository · XKLMY-hi/UTVocal**](https://github.com/XKLMY-hi/UTVocal) · [UTvTU integration and user guide](docs/UTVOCAL-21.md)

UTVocal is a neural singing synthesis engine for Japanese UTAU voicebanks. Unlike traditional per-note resampling, it extracts timbre characteristics from voicebanks, models timbre and singing performance separately, and controls neural synthesis using editable performance trajectories.

- **Fast UTAU voicebank conversion:** Right-click an installed voicebank in Resources to convert it into `.utvocal` without altering the original; supports multiple voice mappings and reuse.
- **AI-generated parameters:** Generate editable pitch trajectories from the score while preserving manual tuning and expression control.
- **48 kHz singing synthesis:** Edit expression parameters such as dynamics, pitch offsets, vocal tension, gender and breathiness in the piano roll.
- **Offline operation:** The Alpha includes a CPU inference environment and encrypted model assets. GPU support will be added in a future update.
- See the UTVocal repository for architecture details and training reports.
- UTVocal 3.0 is training at full speed, meow\~ It'll substantially rebuild the 2.1 architecture, so stay tuned, meow\~

> This is the first public integration preview of the 2.1 engine. Synthesis quality, some emotion/breath controls and cross-voicebank consistency remain under development. Feedback is welcome.

## What's new since the last stable release

### Refreshed GUI · UTvTU NEXT

- New NEXT startup animation, welcome page, project album cards and recent-project browser, with drag-and-drop, new and open-project actions.
- Redesigned workspace, main window shell, top navigation and preferences; improved Material Design 3 dynamic colours, theme editing and custom fonts.
- Improved track headers, piano roll, mixer, singer picker and resource centre, with voicebank categorisation, search, conversion and phrase rendering progress.
- **NEXT opens by default.** Use the version/fallback button to return to the Classic welcome page, or launch “UTvTU Classic” directly from the Start menu. The full tuning and production workspace remains available while the new editor is under development.

### Native `.utv` projects · Persistent undo across sessions

UTV saves supported edit history alongside the project state and media. Close and reopen a project to continue undoing or redoing supported earlier edits.

- SQLite project manifest and content-addressed WAV media avoid duplicate storage. Keep the complete project directory together when moving it.
- Persistent history covers supported note, lyric, duration and pitch edits, expression curves, track/clip operations, mixer settings, effects racks and supported VST3 parameter gestures.
- Step-based recovery logs, snapshots and transactional saves support crash recovery. Unsupported history is reported; not every edit can be replayed across sessions yet.
- UTV is the default for first saves and Save As. Existing USTXP projects can be opened and saved in place or migrated with Save As; originals are not automatically overwritten.

### DAW and synthesis workflows

- Polyphonic VST3 instrument MIDI clips, MIDI import, independent-process offline freezing and undoable re-rendering. Live instrument monitoring is still in development.
- Multi-project drag-and-drop merging, whole-track piano roll, cross-clip navigation, split/merge notes, drag audition, expression graphs and masked pitch.
- Integrates WORLDLINE R1.1, HiFiSampler and selected upstream updates for DiffSinger, ENUNU, VOICEVOX, MusicXML and multilingual phonemizers.
- Improved mixer, effect operations, project recovery, import/export and render workflows.

### Download and try

Get the Alpha installer from [GitHub Releases](https://github.com/XKLMY-hi/UTvTU/releases). Standard Inno Setup includes .NET and the UTVocal runtime. Back up your existing projects and voicebanks, and avoid overwriting your only production project copy with Alpha.

## Product Screenshots

> **Screenshot notice:** The Windows screenshots below are from the 2026-10-17 stable release and are now outdated. They do not represent the current UTVocal 2.1 Alpha or NEXT interface. Updated screenshots will follow.

![UTvTU welcome page](screenshots/readme-2026-10-17/welcome.png)

<table>
  <tr>
    <td width="50%" align="center"><strong>Arrangement workspace</strong><br><a href="screenshots/readme-2026-10-17/workspace.png"><img src="screenshots/readme-2026-10-17/workspace.png" alt="UTvTU tracks and library" width="640"></a></td>
    <td width="50%" align="center"><strong>Piano roll</strong><br><a href="screenshots/readme-2026-10-17/piano-roll.png"><img src="screenshots/readme-2026-10-17/piano-roll.png" alt="UTvTU note, pitch and expression editing" width="640"></a></td>
  </tr>
  <tr>
    <td width="50%" align="center"><strong>Mixer and effects rack</strong><br><a href="screenshots/readme-2026-10-17/mixer-effects.png"><img src="screenshots/readme-2026-10-17/mixer-effects.png" alt="UTvTU mixer with built-in effects and a VST3 card" width="640"></a></td>
    <td width="50%" align="center"><strong>Rendering and delivery</strong><br><a href="screenshots/readme-2026-10-17/render.png"><img src="screenshots/readme-2026-10-17/render.png" alt="UTvTU offline mixdown and stem export" width="640"></a></td>
  </tr>
</table>

<details>
<summary>More views: mixer, preferences and package manager</summary>

**Mixer**

![UTvTU mixer with per-track FX buttons](screenshots/readme-2026-10-17/mixer.png)

**Preferences**

![UTvTU appearance and dynamic-colour settings](screenshots/readme-2026-10-17/preferences.png)

**Package manager**

![UTvTU dependency-package resource centre](screenshots/readme-2026-10-17/packages.png)

</details>

Screenshots captured on Windows, build `UTvTU-26.10.17-011138`. Click an image in the main gallery to view its full size.

## Features

### Vocal Editing and Synthesis

- Edit notes, lyrics, pitch, portamento, vibrato and expression curves in the piano roll.
- Use OpenUTAU's voicebank, phonemizer and synthesis workflows, including classic UTAU voicebanks, third-party resamplers and engines such as DiffSinger.
- WORLDLINE R1.1 and built-in hifisampler, with hnsep / vocoder models supplied as dependency packages; ENUNU capability negotiation and legacy-server fallback.
- Expression graphs map curves, phoneme parameters and pitch, with renderer defaults, track overrides, `.ougraph` import/export and RPIT / PITO masked pitch.
- JavaScript phonemizer packages and developer tools for templates, log filtering and optional live reload.
- Arrange vocal parts and backing audio across tracks, with undo / redo.
- New projects use `.utv` with persistent undo for supported edits and media management. Retain legacy `.ustxp`, `.ustx`, UST, MIDI, VSQx and SVP/SV2 import workflows.

### A Connected Workspace

Switch between arrangement, piano roll and mixer in the main window, or detach the piano roll and mixer. The welcome page provides new, open, recent-project and template entries. Resources, rendering and preferences share the main-window workspace. Smaller tools and confirmations use embedded overlays with keyboard focus, cancellation and reduced-motion support.

### Shared Effects Rack and Mixer

- Track faders, pan, mute, solo, live meters and master output controls.
- **EQ, compressor and reverb are independent built-in effects**. Add multiple instances, remove, bypass, reorder and use presets.
- The editor and mixer share a horizontal bottom rack. Open it from a track's FX entry, including **FX · count** at the bottom of each mixer strip.
- **VST3 audio effects appear as named cards**. Add, replace, bypass, remove or reorder them; double-click a card to open the plugin's native GUI.
- Plugin windows stay above their UTvTU owner and follow its minimize / restore state, without being globally always-on-top.
- Undo / redo effect-chain edits and save built-in parameters and VST state with the project.

### Offline Rendering and Delivery

Offline export is the default, with separate plugin instances for the export job. Choose a stereo mixdown or individual stems, the whole song, a loop or a custom range, and the required effect tail.

| Setting | Options |
|---|---|
| Format | WAV 16-bit, 24-bit, 32-bit float |
| File sample rate | 44.1 / 48 / 96 kHz |
| Processing | VST, built-in effects, track gain / pan and master settings |
| Task controls | Progress, cancellation and output-folder access |
| Plugin compatibility | Manually selected real-time compatibility mode |

Synthesis and effects use the internal project rate; delivery files can be resampled independently. Offline export aligns selected tracks for plugin latency. Third-party compatibility depends on each plugin's implementation.

### Material Design 3 and DAW Controls (Scheduled for deprecation)

> The Classic workspace still uses this design system and legacy DAW controls. As NEXT's GUI redesign progresses, the design system and control implementations will be phased out in favour of NEXT's new GUI. The underlying production features are not being removed.

- HCT / CAM16 role colours, custom seeds, the Windows accent, light / dark themes, palette variants and contrast settings.
- Shared buttons, inputs, selectors, knobs, faders, menus and overlays, with compact controls where music editing needs them.
- Consistent primary, secondary, cancel and close controls in embedded dialogs.
- A track singer picker with real avatars, favorites, recent singers, metadata / folder / custom keyword search and arrow-key, Enter and Esc controls. Large catalogs use a virtual list and background thumbnail caching.
- The resource centre provides voicebank search, OTO / subbank details, audition controls and a warning listing active and ignored locations for duplicate voicebank IDs.
- Missing vocoders or transcription models can be installed through the resource centre after confirmation, with local `.oudep` installation available when the registry is unavailable.

### Installation and Use

Get installers from [Releases](https://github.com/XKLMY-hi/UTvTU/releases). Alpha uses standard Inno Setup and includes .NET and the UTVocal CPU runtime. See [legacy packaging](installer/README.md) or [building from source](docs/BUILDING.md).

In-app update checks understand UTvTU build timestamps and show official releases from this repository. Users download updates from GitHub.

This page describes the Alpha preview branch `codex/utvocal-2.1`. Alpha uses the separate application directory in portable data mode; existing stable-install voicebanks and preferences are not automatically migrated. Back up first.

Windows production is the current focus. VST3 instruments support offline freezing. Live instrument monitoring, aux / send buses, sidechains and full playback delay compensation remain incomplete; offline track alignment is available.

## Acknowledgments

UTvTU builds on upstream code, open standards, design resources and community knowledge. The following credits cover direct dependencies and major technical sources. Versions, licenses and additional notices are recorded in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

### Projects and Contributors

| Project / contributors | Contribution |
|---|---|
| [OpenUTAU](https://github.com/openutau/OpenUtau), [StAkira](https://github.com/stakira) and [all upstream contributors](https://github.com/openutau/OpenUtau/graphs/contributors) | Vocal editing, project models, synthesis, phonemizers and long-term maintenance |
| [UTAU](https://utau2008.xrea.jp/), Ameya / Ayame and the UTAU community | Voicebanks, resamplers, creative tools and shared experience |
| [UTvTU contributors](https://github.com/XKLMY-hi/UTvTU/graphs/contributors) and earlier OpenUTAU Plus contributors | Branch features, UI, audio workflows, fixes and documentation |
| [DiffSinger](https://github.com/MoonInTheRiver/DiffSinger), [OpenVPI](https://github.com/openvpi) and related maintainers | Neural singing synthesis and its model ecosystem |
| [CREPE](https://github.com/marl/crepe), Jong Wook Kim and contributors | Pitch-analysis implementations and resources |
| Phonemizer, dictionary, language-resource and translation contributors | Pronunciation, compatibility and localization |
| Users sharing reports, test projects and reproduction steps | Real production feedback and compatibility testing |

### Application, UI and Audio Components

| Project | Use |
|---|---|
| [Avalonia](https://github.com/AvaloniaUI/Avalonia), including Desktop, Fluent, DataGrid, ColorPicker and HarfBuzz integration | Desktop UI and controls |
| [ReactiveUI](https://github.com/reactiveui/ReactiveUI), [ReactiveUI.Avalonia](https://www.nuget.org/packages/ReactiveUI.Avalonia/14.7.1), [Fody](https://github.com/Fody/Fody) / ReactiveUI.Fody, [Splat](https://github.com/reactiveui/splat), [DynamicData](https://github.com/reactivemarbles/DynamicData), [Reactive Extensions](https://github.com/dotnet/reactive) | Reactive MVVM, collections and property notifications |
| [SkiaSharp](https://github.com/mono/SkiaSharp), [HarfBuzz](https://github.com/harfbuzz/harfbuzz) | Rendering and text shaping |
| [.NET](https://github.com/dotnet/runtime) / System.* | Runtime, base libraries, JSON, encodings and packaging |
| [NAudio](https://github.com/naudio/NAudio), [NAudio.Vorbis](https://github.com/naudio/Vorbis), [NAudio.Flac](https://github.com/BunLabs/NAudio.Flac), [NLayer](https://github.com/naudio/NLayer), [Concentus.OggFile](https://github.com/lostromb/concentus.oggfile) | Audio devices, processing and file formats |
| [NWaves](https://github.com/ar1st0crat/NWaves) | Signal processing and analysis |
| [FftFlat](https://github.com/sinshu/fftflat) / Nobuaki Tanaka | C# FFT and resampler signal processing |
| [Jint](https://github.com/sebastienros/jint) / Sebastien Ros, [Acornima](https://github.com/adams85/acornima) / Adam Simon | JavaScript phonemizer interpreter and parser |
| [hifisampler](https://github.com/openhachimi/hifisampler) and OpenUTAU port contributors | Basis of the built-in hifisampler; [Apache-2.0 license](OpenUtau.Core/Classic/Hifisampler/LICENSE) |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) / DirectML | Model inference |
| [DryWetMidi](https://github.com/melanchall/drywetmidi) | MIDI files |
| [YamlDotNet](https://github.com/aaubry/YamlDotNet), [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | Projects and configuration |
| [Serilog](https://github.com/serilog/serilog), with Console / Debug / File sinks | Structured logging |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress), [Ignore](https://github.com/goelhardik/ignore) | Archives and ignore rules |
| [csharp-kana](https://github.com/wolfgitpr/csharp-kana), [csharp-pinyin](https://github.com/wolfgitpr/csharp-pinyin), [WanaKana-net](https://github.com/MartinZikmund/WanaKana-net), [UTF.Unknown](https://github.com/CharsetDetector/UTF-unknown) | Language conversion and encoding detection |
| [K4os.Hash.xxHash](https://github.com/MiloszKrajewski/K4os.Hash.xxHash), [NumSharp](https://github.com/SciSharp/NumSharp), [NeoLua](https://github.com/neolithos/neolua), [NetMQ](https://github.com/zeromq/netmq), [TextCopy](https://github.com/CopyText/TextCopy) | Hashing, numerics, scripting, messaging and clipboard |

### Native Audio and Design Sources

| Project / resource | Use |
|---|---|
| [Steinberg VST3 SDK](https://github.com/steinbergmedia/vst3sdk) | VST3 effect hosting and native-editor bridge |
| [Worldline](cpp/worldline), [WORLD](https://github.com/mmorise/World), [libgvps](https://github.com/Sleepwalking/libgvps), [libpyin](https://github.com/Sleepwalking/libpyin) | Native synthesis and audio analysis |
| [miniaudio](https://github.com/mackron/miniaudio), [libnpy](https://github.com/llohse/libnpy), [spline](https://github.com/ttk592/spline), [Abseil](https://github.com/abseil/abseil-cpp), [xxHash](https://github.com/Cyan4973/xxHash) | Native audio, data and algorithms |
| [Google Material Design](https://m3.material.io/), [Material Color Utilities](https://github.com/material-foundation/material-color-utilities) | MD3 design and HCT / CAM16 colour algorithms |
| [AndroidX](https://github.com/androidx/androidx) MaterialShapes, graphics-shapes and state tokens | Shape geometry, morph parameters and interaction references |
| [Phosphor Icons](https://github.com/phosphor-icons/core) | Interface icons |
| Huawei [HarmonyOS Sans](https://developer.huawei.com/consumer/cn/design/resource/) | Application font, under the [HarmonyOS Sans Fonts License Agreement](OpenUtau/Assets/Fonts/LICENSE.txt) |
| Voicebank, plugin and character-art creators | Their voices, tools and artwork, under their respective ownership and usage terms |

Thanks also to [xUnit](https://github.com/xunit/xunit), [Avalonia.Headless](https://github.com/AvaloniaUI/Avalonia), [Microsoft Test Platform](https://github.com/microsoft/vstest), [coverlet](https://github.com/coverlet-coverage/coverlet), [GoogleTest](https://github.com/google/googletest), [Bazel](https://github.com/bazelbuild/bazel), [CMake](https://github.com/Kitware/CMake) and [GitHub Actions](https://github.com/features/actions) for development and validation tools, and to projects used in earlier development stages, including [SukiUI](https://github.com/kikipoulet/SukiUI) and [Dotnet.Bundle](https://github.com/egramtel/dotnet-bundle).

The main project uses the [MIT License](LICENSE.txt) and retains upstream copyright notices. Third-party code, fonts, voicebanks, models and plugins retain their own licenses.

## Vibe Coding Statement

UTvTU uses **vibe coding / AI-assisted development**. The maintainer supplies product goals, interaction requirements and practical feedback; AI tools assist with design discussions, implementation, refactoring, debugging and documentation.

This describes UTvTU's development process. Existing OpenUTAU code, third-party components and community resources retain their authorship and credits; UTvTU extends and refactors those foundations. The maintainer is responsible for project direction, change selection and release decisions. Feature descriptions follow implementation and validation results.

Reproductions, code reviews and improvements are welcome through [Issues](https://github.com/XKLMY-hi/UTvTU/issues) and pull requests.

**By XKLMY · Built with vibe coding**

## Thanks to OpenUTAU and the UTAU Community

Thank you to StAkira and every OpenUTAU contributor. UTvTU's editing, phonemizers, project formats and synthesis are built on your accumulated work. This project will continue to preserve upstream credits and respect those contributions.

Thank you to the UTAU community's voicebank authors, recording contributors, OTO creators, resampler developers, phonemizer and dictionary maintainers, translators, tutorial writers, vocal editors and musicians. Your shared voices, tools, knowledge and music make singing synthesis a creative practice that people can take part in together.

We hope UTvTU can make editing, mixing and delivery more connected, and help more voices be heard.

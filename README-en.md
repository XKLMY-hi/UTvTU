<h1 align="center">UTvTU</h1>

<p align="center">
  <strong>An open-source digital audio workstation for singing synthesis</strong><br>
  Write vocals and instruments in one piano roll. Arrange, record and mix on the same timeline.
</p>

<p align="center">
  <a href="https://github.com/XKLMY-hi/UTvTU/releases"><strong>Download for Windows x64</strong></a> ·
  <a href="docs/STUDIO-NEXT.md">User guide</a> ·
  <a href="docs/UTVOCAL-21.md">UTVocal 2.1</a> ·
  <a href="docs/BUILDING.md">Build from source</a> ·
  <a href="README.md">简体中文</a>
</p>

[![UTvTU playing bar 40. The melody and backing parts sit above the arpeggio, bass and individual drum hits.](screenshots/next-studio/arrangement.png)](screenshots/next-studio/arrangement.png)

<p align="center"><em>Arrangement study of フロクロ’s 黒塗り世界宛て書簡 · 19 tracks · 185 BPM · 4/4</em><br>
<sub>Captured on Windows in UTvTU-26.12.30-180344. Click any screenshot for the full image.</sub></p>

UTvTU, formerly OpenUTAU Plus, is a fork of [OpenUTAU](https://github.com/openutau/OpenUtau) maintained by [XKLMY](https://github.com/XKLMY-hi). Sketch a melody on the piano, switch to a singer to add lyrics, then double the chorus with another instrument. The notes keep their lyrics and vocal settings as they move between tracks.

This page covers the **NEXT development build**. Check the [release notes](https://github.com/XKLMY-hi/UTvTU/releases) for features in a particular download. The linked guides are currently in Chinese.

## First session

Run the [installer](https://github.com/XKLMY-hi/UTvTU/releases) on Windows 10 or 11 x64. It includes the .NET runtime. To hear a sound right away, choose **Studio Piano** from the instrument picker on the home screen. It works without a voicebank or plugins.

| If you have… | Start with | Try this |
| --- | --- | --- |
| A melody | Write a melody | Draw notes now and choose a singer later |
| A voicebank | Write vocals | Pick a singer and enter lyrics in the first four-bar clip |
| A MIDI keyboard | Play an instrument | Choose a sound, then set the input device and count-in in the piano roll’s MIDI panel |
| A backing track | Import audio | Drop in one or more files and position the playhead where the vocal begins |

Click the house at the top left to return home. The record on the left takes you back to the open project. [Installation and data folders](installer/README.md) · [First vocal session](docs/STUDIO-NEXT.md)

## From melody to arrangement

### Compare two takes of a phrase

Double-click a vocal clip, select a phrase in the lyrics lane and preview syllable placement and ties. Press **Ctrl + Enter** to apply. Save a version before changing a slide, vibrato or pitch curve. Audition A and B with the same singer, backing tracks and effects.

- **Synthesis** · [UTVocal 2.1](docs/UTVOCAL-21.md) runs locally with a matching engine and voicebank. Import a `.utvocal` file or extract a voice from a UTAU bank you have permission to convert. Classic UTAU and DiffSinger workflows are also available.
- **Pitch** · With UTVocal 2.1, select notes and press **Ctrl + R** to generate editable pitch. By default, this fills gaps in the selected PITD curve and preserves manual edits.
- **Harmony** · Generate a harmony from the lead using the key or chord markers. Outlined notes show the reference part so you can line up entrances and releases.

### Switch between singers and instruments

Click the sound source in a track header to change it. Drag a clip to another track, or drag selected notes onto a track header to keep their timing. Switching back to a singer restores the lyrics. Notes added on an instrument track start with `a` when sung. For piano chords, you can extract the highest voice as a vocal melody.

<table>
  <tr>
    <td width="50%" valign="top">
      <a href="screenshots/next-studio/piano-roll.png"><img src="screenshots/next-studio/piano-roll.png" alt="Studio Piano chords on track 4 with outlined reference notes and a velocity lane"></a>
      <br><strong>Track 4 · Piano</strong><br>
      Filled notes belong to the active part. Outlines show the other voices. Edit velocity below the keys and adjust duration, MIDI channel and per-note fades in the inspector.
    </td>
    <td width="50%" valign="top">
      <a href="screenshots/next-studio/sample.png"><img src="screenshots/next-studio/sample.png" alt="Separate snare and rim hits above the 0.84-second crash waveform from track 19"></a>
      <br><strong>Track 19 · Crash</strong><br>
      This cymbal hit lasts 0.84 seconds. Change gain, duration or pitch, or reverse the clip. Preview it against the arrangement before applying the edit.
    </td>
  </tr>
</table>

The study uses sine-wave samples for the vocal line and keeps a muted melody sketch on track 2. Track 9 holds 508 arpeggio slices. Tracks 11–19 contain 1,052 individual drum hits. To move one snare hit behind the beat, drag just that clip. The song project, recordings and sample packs are excluded from this repository.

Built-in instruments and [VST3 instruments](docs/VST-INSTRUMENTS.md) play live and keep their instances across pauses and seeks. Put the left and right hands on separate tracks to give them distinct sounds and pan positions.

### Mix in context

Press **Ctrl + M** to open the mixer and press it again to return to the editor. Select a channel to inspect its effects. Here the piano uses Small Room reverb with the EQ and compressor bypassed.

[![Mixer detail showing channel pans and faders, master loudness and true peak, and Small Room reverb on the piano](screenshots/next-studio/mixer.png)](screenshots/next-studio/mixer.png)

- **Record and edit** · Mark a punch-in range and record over the backing track with headphones. Crossfade overlapping takes. Software input monitoring is unavailable during recording.
- **Mix** · Group the drums to move them together and use sends to share a reverb. The **A** button in the arrangement toolbar opens volume and pan automation. Check loudness and true peak on the master output.
- **Deliver** · Render a stereo mix or separate stems. Export just a loop and allow time for the reverb tail. WAV output supports 44.1, 48 and 96 kHz at 16-bit, 24-bit or 32-bit float. Selections with third-party VST3 instruments default to real-time compatibility mode.

## Save and share

**Save as `.utv` to keep editing.** Move the adjacent `media/` folder with the project. Undo history can still reference recordings removed from the timeline. Install the corresponding voicebanks, plugins and sound libraries on the destination computer.

| Goal | Format and scope |
| --- | --- |
| Resume work | UTV stores phrase versions, instruments, mix settings and supported undo and redo steps. Recover interrupted sessions from the home screen |
| Migrate a legacy project | USTXP migration is one-way into UTV and preserves the original file |
| Exchange with OpenUTAU or UTAU | Use USTX or UST for basic interchange. Keep the UTV original for plugins, mixing and edit history |
| Send audio to a collaborator | Export a WAV mix or stems. The recipient can listen without installing the same voicebanks or plugins |

## Development and feedback

Build with **.NET SDK 9**. The application runs on **.NET 8** and targets Windows x64. Instrument output is stereo. Dedicated MIDI CC lanes, pitch wheel recording, multi-output instrument stems, sidechains and full playback delay compensation remain unsupported.

[Build and test](docs/BUILDING.md) · [Validation notes](docs/STUDIO-VALIDATION.md) · [Engine integration](docs/UTVOCAL-ENGINES.md) · [Interface guidelines](docs/NEXT-DESIGN.md) · [Report an issue](https://github.com/XKLMY-hi/UTvTU/issues)

Include the build number, steps to reproduce and relevant voicebank or plugin names in reports. Pull requests are welcome. UTvTU uses AI-assisted development (vibe coding). The maintainer sets the direction, reviews changes and decides what ships.

## License and credits

UTvTU retains upstream copyright notices under the [MIT License](LICENSE.txt). Thank you to StAkira, the OpenUTAU contributors and the UTAU community’s voicebank authors, recording artists, tool developers, translators and musicians. Third-party components, fonts, voicebanks, models and plugins retain their own licenses. See [third-party notices](THIRD-PARTY-NOTICES.md).

<details>
<summary>All projects, contributors and technical credits</summary>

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
| [Steinberg VST3 SDK](https://github.com/steinbergmedia/vst3sdk) | VST3 instrument, audio effect and native editor bridge |
| [Worldline](cpp/worldline), [WORLD](https://github.com/mmorise/World), [libgvps](https://github.com/Sleepwalking/libgvps), [libpyin](https://github.com/Sleepwalking/libpyin) | Native synthesis and audio analysis |
| [miniaudio](https://github.com/mackron/miniaudio), [libnpy](https://github.com/llohse/libnpy), [spline](https://github.com/ttk592/spline), [Abseil](https://github.com/abseil/abseil-cpp), [xxHash](https://github.com/Cyan4973/xxHash) | Native audio, data and algorithms |
| [Google Material Design](https://m3.material.io/), [Material Color Utilities](https://github.com/material-foundation/material-color-utilities) | MD3 design and HCT / CAM16 colour algorithms |
| [AndroidX](https://github.com/androidx/androidx) MaterialShapes, graphics-shapes and state tokens | Shape geometry, morph parameters and interaction references |
| [Phosphor Icons](https://github.com/phosphor-icons/core) | Interface icons |
| Huawei [HarmonyOS Sans](https://developer.huawei.com/consumer/cn/design/resource/) | Application font, under the [HarmonyOS Sans Fonts License Agreement](OpenUtau/Assets/Fonts/LICENSE.txt) |
| Voicebank, plugin and character-art creators | Their voices, tools and artwork, under their respective ownership and usage terms |

Thanks also to [xUnit](https://github.com/xunit/xunit), [Avalonia.Headless](https://github.com/AvaloniaUI/Avalonia), [Microsoft Test Platform](https://github.com/microsoft/vstest), [coverlet](https://github.com/coverlet-coverage/coverlet), [GoogleTest](https://github.com/google/googletest), [Bazel](https://github.com/bazelbuild/bazel), [CMake](https://github.com/Kitware/CMake) and [GitHub Actions](https://github.com/features/actions) for development and validation tools, and to projects used in earlier development stages, including [SukiUI](https://github.com/kikipoulet/SukiUI) and [Dotnet.Bundle](https://github.com/egramtel/dotnet-bundle).

The main project uses the [MIT License](LICENSE.txt) and retains upstream copyright notices. Third-party code, fonts, voicebanks, models and plugins retain their own licenses.

</details>

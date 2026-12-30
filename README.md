<h1 align="center">UTvTU</h1>

<p align="center">
  <strong>一款为虚拟歌声创作设计的开源数字音频工作站</strong><br>
  在同一个钢琴窗里写人声和乐器，在同一条时间线上编曲、录音和混音。
</p>

<p align="center">
  <a href="https://github.com/XKLMY-hi/UTvTU/releases"><strong>下载 Windows x64 版</strong></a> ·
  <a href="docs/STUDIO-NEXT.md">使用指南</a> ·
  <a href="docs/UTVOCAL-21.md">UTVocal 2.1</a> ·
  <a href="docs/BUILDING.md">构建源码</a> ·
  <a href="README-en.md">English</a>
</p>

[![UTvTU 正在播放第 40 小节。上方是主旋律与和声乐器，下方是琶音、贝斯和逐击编排的鼓组。](screenshots/next-studio/arrangement.png)](screenshots/next-studio/arrangement.png)

<p align="center"><em>フロクロ《黒塗り世界宛て書簡》还原练习 · 19 轨 · 185 BPM · 4/4</em><br>
<sub>Windows 实机录制，UTvTU-26.12.30-180344。点击图片查看原图。</sub></p>

UTvTU 由 [XKLMY](https://github.com/XKLMY-hi) 基于 [OpenUTAU](https://github.com/openutau/OpenUtau) 开发，原名 OpenUTAU Plus。你可以先用钢琴写一段旋律，换成歌手填词，再把副歌复制给另一件乐器。音符上的歌词和演唱参数会跟着走。

本文展示 **NEXT 开发版**。已发布版本包含的功能请查看[发行说明](https://github.com/XKLMY-hi/UTvTU/releases)。

## 第一次打开

在 Windows 10 / 11 x64 上运行[安装包](https://github.com/XKLMY-hi/UTvTU/releases)。安装包自带 .NET 运行时。想先试听，直接从首页选「弹乐器」里的 **Studio Piano**，无需下载声库或插件。

| 手头的素材 | 从首页开始 | 接下来可以做什么 |
| --- | --- | --- |
| 一段旋律 | 先写旋律 | 画出音符，稍后再选歌手 |
| 一个声库 | 写歌声 | 选歌手，打开四小节片段，输入第一句歌词 |
| MIDI 键盘 | 弹乐器 | 选音色，在钢琴窗的 MIDI 面板设置预备拍和录入设备 |
| 一段伴奏 | 导入音频 | 拖入一个或多个文件，对齐起唱位置后录音 |

点左上角的房子可以回到首页。正在编辑的工程会留在左侧唱片上，点唱片即可继续。[安装与数据目录](installer/README.md) · [从首页写第一段歌声](docs/STUDIO-NEXT.md)

## 从一句旋律到多轨编曲

### 把唱法留在乐句里

双击歌声片段，在歌词带里选一句，预览分词和连音，再按 **Ctrl + Enter** 应用。想听听另一种尾音，先在「版本」里保存当前唱法，再改滑音、颤音或音高曲线。试听 A 和 B 时，歌手、伴奏和效果保持一致。

- **合成**　[UTVocal 2.1](docs/UTVOCAL-21.md) 在本机运行，需要匹配的引擎和声库。可以导入 `.utvocal`，或从有权转换的 UTAU 声库提取声线。也可以沿用经典 UTAU、DiffSinger 等工作流。
- **调声**　用 UTVocal 2.1 选中音符，按 **Ctrl + R** 生成可编辑的音高。默认只填选区里空白的 PITD 曲线，留下手调过的部分。
- **和声**　选中主唱，按调式或和弦生成新的声部。钢琴窗用空心音符显示参照轨，可以对着主唱调整和声的进字和收尾。

### 一份乐谱，切换歌手和乐器

点轨道头的音源名就能换音色。也可以把整段拖到另一轨，或只把选中的音符拖到目标轨道头，保留原来的拍位。换回歌手时，原有歌词会恢复，乐器中新写的音符默认唱 `a`。遇到钢琴和弦，可以先提取最高声部作为人声旋律。

<table>
  <tr>
    <td width="50%" valign="top">
      <a href="screenshots/next-studio/piano-roll.png"><img src="screenshots/next-studio/piano-roll.png" alt="第 4 轨 Studio Piano 的和弦、空心参照音符和底部力度栏"></a>
      <br><strong>第 4 轨 · 钢琴</strong><br>
      实心音符是正在编辑的和弦，空心音符来自其他声部。下方看力度，右侧调时值、MIDI 通道和单音淡入淡出。
    </td>
    <td width="50%" valign="top">
      <a href="screenshots/next-studio/sample.png"><img src="screenshots/next-studio/sample.png" alt="军鼓与边击的独立采样块，下方打开了第 19 轨重镲的 0.84 秒波形"></a>
      <br><strong>第 19 轨 · 重镲</strong><br>
      这一下重镲长 0.84 秒。可以在音频草稿里调增益、时长、移调和反向播放，随伴奏试听后再应用。
    </td>
  </tr>
</table>

这次还原用正弦波采样代替原唱，第 2 轨保留静音的旋律底稿。第 9 轨把琶音切成 508 个片段，第 11–19 轨用 1,052 个单击采样块铺鼓。要把某一拍的军鼓推迟一点，只需移动那一块。截图用于展示编辑方式，仓库不附带这首曲子的工程、录音或采样包。

内置乐器和 [VST3 乐器](docs/VST-INSTRUMENTS.md) 随工程实时演奏。暂停和跳转会复用乐器实例。需要分开处理左右手时，可以拆成两轨，分别设置音色和声像。

### 听整首歌，也能只听一条轨道

按 **Ctrl + M** 打开混音台，再按一次回到原编辑区。点通道名查看处理链。图中钢琴轨启用了 Small Room 混响，均衡器和压缩器处于旁通状态。

[![混音台局部，显示各轨声像和推子、主输出响度与真峰值，以及钢琴轨的 Small Room 混响](screenshots/next-studio/mixer.png)](screenshots/next-studio/mixer.png)

- **录音与剪辑**　划出补录范围，戴耳机随伴奏录唱。可以在两段录音交叠处做交叉淡化。录制期间不提供软件返听。
- **混音**　用编组一起推拉鼓组，用发送让多轨共享混响。按编曲工具栏的「A」绘制音量和声像自动化。主输出显示响度和真峰值。
- **交付**　点「渲染」导出立体声混音或独立分轨。可以只选循环区间，给混响留出尾音。支持 44.1 / 48 / 96 kHz 和 16 位、24 位、32 位浮点 WAV。选区含第三方 VST3 乐器时默认采用实时兼容模式。

## 保存工程和交换文件

**继续编辑请保存为 `.utv`。** 备份或移动时，把同级 `media/` 一起带走。撤销历史也可能引用已经从时间线上移除的录音。换电脑还需要安装相应的声库、插件和音色库。

| 目的 | 格式与范围 |
| --- | --- |
| 下次接着做 | UTV 保存乐句版本、乐器、混音和可恢复的撤销与重做步骤。意外中断后可从首页恢复草稿 |
| 迁移旧工程 | USTXP 仅支持单向迁移到 UTV，保留原文件 |
| 与 OpenUTAU 或 UTAU 交换 | USTX、UST 用于基础交换。保留 UTV 原件以继续编辑插件、混音和历史 |
| 交给别人试听或混音 | 导出 WAV 混音或分轨，对方无需安装相同的声库和插件 |

## 开发与反馈

源码构建使用 **.NET SDK 9**，应用运行于 **.NET 8**。当前目标平台为 Windows x64。乐器支持立体声输出，暂不支持独立 MIDI CC 曲线、弯音轮录入、多输出乐器分轨、侧链或完整的实时播放延迟补偿。

[构建与测试](docs/BUILDING.md) · [实测记录](docs/STUDIO-VALIDATION.md) · [合成引擎接入](docs/UTVOCAL-ENGINES.md) · [界面设计约定](docs/NEXT-DESIGN.md) · [反馈问题](https://github.com/XKLMY-hi/UTvTU/issues)

提交问题时请附版本号、复现步骤和相关音源或插件名称。欢迎提交 Pull Request。UTvTU 使用 AI 辅助开发（vibe coding），维护者负责产品方向、代码取舍和发布决策。

## 许可与鸣谢

UTvTU 使用 [MIT 许可证](LICENSE.txt)，保留上游版权声明。感谢 StAkira、OpenUTAU 贡献者，以及 UTAU 社区的声库作者、录音者、工具开发者、翻译者和音乐人。第三方组件、字体、声库、模型及插件遵循各自许可，详见 [第三方声明](THIRD-PARTY-NOTICES.md)。

<details>
<summary>展开完整项目、贡献者与技术来源</summary>

### 项目与贡献者

| 项目 / 贡献者 | 对本项目的贡献 |
|---|---|
| [OpenUTAU](https://github.com/openutau/OpenUtau)、[StAkira](https://github.com/stakira) 与[全部上游贡献者](https://github.com/openutau/OpenUtau/graphs/contributors) | 歌声编辑器、工程模型、合成与音素化框架，以及长期的维护与改进 |
| [UTAU](https://utau2008.xrea.jp/)、飴屋／菖蒲与 UTAU 社区 | 声库与重采样器生态、创作工具及使用经验 |
| [UTvTU 贡献者](https://github.com/XKLMY-hi/UTvTU/graphs/contributors)与历史 OpenUTAU Plus 贡献者 | 分支功能、界面、音频工作流、修复与文档 |
| [DiffSinger](https://github.com/MoonInTheRiver/DiffSinger) / [OpenVPI](https://github.com/openvpi) 与相关维护者 | 神经网络歌声合成及模型生态 |
| [CREPE](https://github.com/marl/crepe)、Jong Wook Kim 与贡献者 | 音高分析相关实现与资源 |
| 音素化器、词典、语言资源与翻译贡献者 | 多语言发音、工程兼容和本地化支持 |
| 提交反馈、测试工程和复现步骤的使用者 | 实际制作流程验证、兼容性反馈与交互改进 |

### 界面、音频与应用组件

| 项目 | 用途 |
|---|---|
| [Avalonia](https://github.com/AvaloniaUI/Avalonia)，含 Desktop、Fluent、DataGrid、ColorPicker 与 HarfBuzz 集成 | 桌面界面与基础控件 |
| [ReactiveUI](https://github.com/reactiveui/ReactiveUI)、[ReactiveUI.Avalonia](https://www.nuget.org/packages/ReactiveUI.Avalonia/14.7.1)、[Fody](https://github.com/Fody/Fody) / ReactiveUI.Fody、[Splat](https://github.com/reactiveui/splat)、[DynamicData](https://github.com/reactivemarbles/DynamicData)、[Reactive Extensions](https://github.com/dotnet/reactive) | 响应式 MVVM、集合与属性通知 |
| [SkiaSharp](https://github.com/mono/SkiaSharp)、[HarfBuzz](https://github.com/harfbuzz/harfbuzz) | 界面绘制与文字整形 |
| [.NET](https://github.com/dotnet/runtime) / System.* | 应用运行时、基础类库、JSON、编码和文件封装 |
| [NAudio](https://github.com/naudio/NAudio)、[NAudio.Vorbis](https://github.com/naudio/Vorbis)、[NAudio.Flac](https://github.com/BunLabs/NAudio.Flac)、[NLayer](https://github.com/naudio/NLayer)、[Concentus.OggFile](https://github.com/lostromb/concentus.oggfile) | 音频设备、处理与格式支持 |
| [NWaves](https://github.com/ar1st0crat/NWaves) | 音频信号处理与分析 |
| [FftFlat](https://github.com/sinshu/fftflat) / Nobuaki Tanaka | C# FFT 与采样器信号处理 |
| [Jint](https://github.com/sebastienros/jint) / Sebastien Ros、[Acornima](https://github.com/adams85/acornima) / Adam Simon | JavaScript 音素化器解释与解析 |
| [hifisampler](https://github.com/openhachimi/hifisampler) 及 OpenUTAU 移植贡献者 | 内置 hifisampler 的基础实现；[Apache-2.0 许可](OpenUtau.Core/Classic/Hifisampler/LICENSE) |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) / DirectML | 合成模型推理 |
| [DryWetMidi](https://github.com/melanchall/drywetmidi) | MIDI 文件处理 |
| [YamlDotNet](https://github.com/aaubry/YamlDotNet)、[Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | 工程与配置序列化 |
| [Serilog](https://github.com/serilog/serilog) 及 Console / Debug / File sinks | 结构化日志 |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress)、[Ignore](https://github.com/goelhardik/ignore) | 压缩包与忽略规则处理 |
| [csharp-kana](https://github.com/wolfgitpr/csharp-kana)、[csharp-pinyin](https://github.com/wolfgitpr/csharp-pinyin)、[WanaKana-net](https://github.com/MartinZikmund/WanaKana-net)、[UTF.Unknown](https://github.com/CharsetDetector/UTF-unknown) | 语言转换与编码检测 |
| [K4os.Hash.xxHash](https://github.com/MiloszKrajewski/K4os.Hash.xxHash)、[NumSharp](https://github.com/SciSharp/NumSharp)、[NeoLua](https://github.com/neolithos/neolua)、[NetMQ](https://github.com/zeromq/netmq)、[TextCopy](https://github.com/CopyText/TextCopy) | 哈希、数值、脚本、通信与剪贴板 |

### 原生音频与设计来源

| 项目 / 资源 | 用途 |
|---|---|
| [Steinberg VST3 SDK](https://github.com/steinbergmedia/vst3sdk) | VST3 乐器、音频效果器与原生编辑器桥接 |
| [Worldline](cpp/worldline)、[WORLD](https://github.com/mmorise/World)、[libgvps](https://github.com/Sleepwalking/libgvps)、[libpyin](https://github.com/Sleepwalking/libpyin) | 原生歌声合成与音频分析 |
| [miniaudio](https://github.com/mackron/miniaudio)、[libnpy](https://github.com/llohse/libnpy)、[spline](https://github.com/ttk592/spline)、[Abseil](https://github.com/abseil/abseil-cpp)、[xxHash](https://github.com/Cyan4973/xxHash) | 原生音频、数据读写与基础算法 |
| [Google Material Design](https://m3.material.io/)、[Material Color Utilities](https://github.com/material-foundation/material-color-utilities) | MD3 设计、HCT / CAM16 与动态颜色算法参考 |
| [AndroidX](https://github.com/androidx/androidx) 的 MaterialShapes、graphics-shapes 与状态令牌 | 几何图形、形变参数及交互状态参考 |
| [Phosphor Icons](https://github.com/phosphor-icons/core) | 界面图标 |
| 华为 [HarmonyOS Sans](https://developer.huawei.com/consumer/cn/design/resource/) | 应用字体；使用 [HarmonyOS Sans Fonts License Agreement](OpenUtau/Assets/Fonts/LICENSE.txt) |
| 声库、插件和截图中角色形象的创作者 | 各自的声音、工具与视觉作品；相关权利和使用条件归各权利人 |

感谢 [xUnit](https://github.com/xunit/xunit)、[Avalonia.Headless](https://github.com/AvaloniaUI/Avalonia)、[Microsoft Test Platform](https://github.com/microsoft/vstest)、[coverlet](https://github.com/coverlet-coverage/coverlet)、[GoogleTest](https://github.com/google/googletest)、[Bazel](https://github.com/bazelbuild/bazel)、[CMake](https://github.com/Kitware/CMake) 与 [GitHub Actions](https://github.com/features/actions) 提供的开发和验证工具。也感谢历史开发阶段使用过的 [SukiUI](https://github.com/kikipoulet/SukiUI) 与 [Dotnet.Bundle](https://github.com/egramtel/dotnet-bundle) 等项目。

主项目使用 [MIT 许可证](LICENSE.txt)，并保留上游版权声明。第三方代码、字体、声库、模型及插件分别遵循各自许可。

</details>

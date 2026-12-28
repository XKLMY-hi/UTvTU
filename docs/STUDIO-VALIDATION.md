# NEXT 验证记录 · 2026 年 12 月

本文记录 Windows 上的歌声合成、VST3 常驻播放、跳转和跨会话导出。所有计时只代表注明的测试场景。

在 Windows x64 上使用 SDK 9.0.321 构建，应用和测试运行时为 .NET 8。除特别标明的 Release 复测外，数据来自本机 Debug 测试进程。公开代码只包含测试方法，不包含声线、模型、插件和运行时环境。

## 把歌声和乐器交付到同一文件

`UTVocalTests.LocalVoiceAndInstrumentSurviveReopenAndReachTheSameDelivery` 使用本机 UTVocal 2.1 声线和 Vital VST3。它把一个日语「あ」和一个乐器单音放到两个分开的时间段，避免只有一条轨道发声也能通过检查。

1. 分别以实时和冻结模式保存 UTV 并重开。检查歌手关联、乐器实例、音色状态、音符力度。实时片段只需乐谱与音色，冻结片段同时检查重新定位的音频。
2. 对重开的歌声片段重新生成音素，确认使用 UTVocal 渲染器，通过编辑器使用的整曲导出流程生成 WAV。
3. 检查双声道和采样率。在两个时间段分别读取浮点样本，检查数值有限且峰值非零。一次独立运行得到 3.000 秒、44.1 kHz 的文件，歌声区间峰值为 0.18882，乐器区间峰值为 0.25289。

测试使用临时目录并在结束时清理。非零峰值能识别丢轨和静音问题。音色、咬字、听感平衡和硬件播放仍需人工试听。

## UTVocal 2.1 首次准备和后续合成

三次分别启动新测试进程，串行运行 `LocalModelPreviewsAndSingsOneSyllable`，使用同一声线和 CPU。每轮都产生了 33,075 个样本，含边界留白共 0.75 秒，峰值均为 0.26703。

| 轮次 | 首次准备 | 预览 | 合成 |
| --- | ---: | ---: | ---: |
| 1 | 8.43 s | 102.55 ms | 222.81 ms |
| 2 | 7.18 s | 68.54 ms | 204.29 ms |
| 3 | 7.00 s | 76.07 ms | 212.52 ms |

首次准备占用最多等待时间。为使用该引擎的歌声轨提前准备工作进程，可以让一部分等待与编写音符重叠。首次启动应用、批量长乐句和其他设备的速度需另测。

## 对照组 · 逐块请求独立试听音频

三次串行启动测试进程，使用本机 Vital。每轮按顺序发出 128 次请求，前 127 块各 512 帧，最后 128 帧。每个请求的耗时包含调度、进程间通信、插件处理和读取共享区。为便于比较，所有请求用 44.1 kHz、512 帧对应的 11.61 ms 作判定线。

| 轮次 | 启动 | 中位数 | P95 | 最慢 | 超时块数 | 子进程工作集峰值 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 1104 ms | 0.595 ms | 3.928 ms | 5.378 ms | 0 / 128 | 186.5 MiB |
| 2 | 1002 ms | 0.686 ms | 3.807 ms | 4.744 ms | 0 / 128 | 187.5 MiB |
| 3 | 873 ms | 0.524 ms | 0.951 ms | 3.317 ms | 0 / 128 | 186.7 MiB |
| 一次全量回归并发运行 | 757 ms | 12.553 ms | 33.684 ms | 43.565 ms | 73 / 128 | 191.6 MiB |

单独测量预热后的双声道共享区读写，每轮 1024 块，托管分配均为 0 字节，每块平均 23.65 至 40.82 微秒。这只覆盖共享区读写。

逐块请求在并发负载下可能长时间等待。当前编曲路径由子进程连续供给，主输出只取已完成的音频。两种测试统计的工作不同，不能直接用两列 P95 相除来计算加速比。详见[乐器工作方式](VST-INSTRUMENTS.md#实时播放)。

## 插件发现与发行构建

用插件管理器的 `BuildIndex` 单独检查本机 Windows 标准 VST3 目录，保留结果后立即复查相同目录。使用最终 Release 的探针和核心库，首次检查 31 项、登记 28 个插件，用时 21.70 秒。第二轮复用 31 项，无需启动探针，用时 8.83 毫秒。一个文件可以提供多个插件，多个文件也可能登记相同标识。这个计时只覆盖目录检查。首次发现已经放到工作区打开后执行。

- 真实工厂信息将 Vital、Kontakt 8 识别为乐器，将 Guitar Rig 7、Fresh Air、Heatwave 识别为效果器。一个 VST3 文件在 Windows 加载模块时失败，两次扫描都显示为加载失败。一次单独探测 Kontakt 8 用了 7.5 秒。
- `VstStartupScanTests` 覆盖超过 100 MiB 的单文件、旧缓存迁移、故障重试、输出限长和取消。`StudioHomeTests` 检查扫描期间能否进入编辑。`InstrumentPanelTests` 检查结果到达时的音符及音色保留。`RenderWindowWorkflowTests` 验证导出时对未识别效果器的提示和旁通操作。

## 较早的冻结版验证

`UTvTU-26.12.28-010314` 使用 SDK 9.0.321 以 Release 配置构建，供本机测试。用独立目录中的测试宿主加载核对过文件摘要的 Release 程序集与原生组件，22 项验证通过。声线、模型以及 Vital 均来自本机。测试移除了进程环境中的 `UTVOCAL_HOME` 和 `UTVOCAL_DEVICE`，按测试版的 `utvocal.home` 和自动设备选择走完整流程。

- 在保存、重开、导出测试中，3 秒立体声文件的歌声区间峰值为 0.18546，乐器区间为 0.25289。该次运行的设备选择与前面指定 CPU 的测试条件不同。
- 这组验证并发运行时，Vital 的 128 个处理块有 2 个超过 11.61 ms，最慢 21.11 ms。此数据反映旧版逐块请求在并发负载下的波动。
- 检查了加载失败与上次缓存的错误分类、160 个带中文名的乐器条目、探针清单恰好为 64 KiB 和超过上限时的行为。长清单测试使用模拟工厂数据。界面测试在 800 × 480 的设置页验证文件名与故障说明都能显示。
- 直接运行两次 `OpenUtau.exe --instrument-worker` 驱动 Vital。第一次冻结单音，第二次传回保存的音色状态。两次 WAV 都是 44.1 kHz 双声道浮点数据，每声道 110,250 个有限样本，峰值均约为 0.35764。两次启动用时分别为 370 ms 和 410 ms。

## 复测方法

按[构建说明](BUILDING.md)编译测试工程。按[歌声测试](UTVOCAL-ENGINES.md#验证)配置本机可信的 2.1 运行时和声线，按[乐器测试](VST-INSTRUMENTS.md#验证方式)指定本机插件路径和 UID。CPU 测试指定 `UTVOCAL_DEVICE=cpu`。缺少必要环境时真实模型或插件用例会标记跳过，请核对测试结果。

```powershell
$project = 'OpenUtau.Test/OpenUtau.Test.csproj'
$env:UTVOCAL_DEVICE = 'cpu'
dotnet test $project --no-build --filter 'FullyQualifiedName~LocalVoiceAndInstrumentSurviveReopenAndReachTheSameDelivery' --logger trx
dotnet test $project --no-build --filter 'FullyQualifiedName~LocalModelPreviewsAndSingsOneSyllable' --logger trx
dotnet test $project --no-build --filter 'FullyQualifiedName~InstrumentPcmTests|FullyQualifiedName~ConfiguredSingleFileSynthIsProbedOnce' --logger trx
```

各项测量见 TRX 中相应用例的 `StdOut`。界面验证覆盖 Avalonia 无头控件交互、布局和明暗主题状态。显示器上的最终观感、第三方插件原生窗口与声卡输出仍待实机体验。

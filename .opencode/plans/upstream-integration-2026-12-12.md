# 2026-12-12 Windows 上游选择性移植

审查范围为 [08222cb7 到 66810195](https://github.com/openutau/OpenUtau/compare/08222cb7...66810195)，共 31 个提交。按批准清单整合，未整体合并。下次检查新提交从 668101955c8f018985d3b58ab3ca281586db8c2d 开始。保留 USTXP。

## 已整合

- d58a3185 覆盖 #2582、#2595、#2642、#2650、#2589、#2654、#2633、#2634。DiffSinger 音高和 .ds 导出按实际拥有音素的音符及其延音建立时间线。测试中的跨空白合句使用显式帧预算，本地 DiffSinger 仍按原有策略分句。VOICEVOX 增加连接超时、失败冷却和重新加载，e188ab18 验证连接拒绝。直接编辑名称以 -autosave.ustxp 结尾的文件会提示另存，不产生嵌套备份。
- d7b5bee9、c6bd2ab7 移植 #2585 的同轨歌声片段展示、音素显示、滚动、播放高亮和点击切换，以及 #2637 的拖动试听。#2636 在上游是空提交。保留既有 MIDI 发声、指针取消、MD3 几何和编曲区，没有引入上游编曲区视口拖柄。键盘插入最早从当前片段起点开始。歌手资源中心已有 SingerSearch 过滤，保留原入口。
- f66d8d89、83714dfa 适配 #1923。欢迎页拖入单文件直接打开，多个工程合成未命名工程，使用第一个工程的速度和拍号。编辑中选择追加保留当前撤销队列，工程轨道和片段整组撤销。混合拖放的独立音频仍按原路径分别导入。UTV 含导入设置步骤时历史版本为 11，恢复写快照。旧版本程序可能无法读取新版历史。
- 06837506 补充合并工程的文件路径、无效来源、未保存状态和卷帘卸载测试。单次 GC 可能碰到待处理的 UI 回调，测试改为有界等待，仍断言画布最终必须释放。

## 评估结论

### HifiSampler #2630

21433dff 的可选测试用 220 Hz 合成谐波输入，取 490 ms、辅音段 50 ms、目标 2000 ms，44.1 kHz、128 个 Mel 频带。用本地时长映射及 pc_nsf_hifigan_44.1k_hop512_128bin_2025.02 ONNX 模型做 CPU 推理。跳过 HNSEP 和声库预处理，仅比较拉伸后的 Mel 与声码器输出。两次不加噪，再用上游阈值和标准差 0.1 的高斯噪声独立运行六次。

首轮基线重复的波形差 RMS 为 0.00000，加噪后相对基线为 0.00551 到 0.00647，噪声计算中位耗时约 0.80 ms。测试与回归并行，计时只作量级参考。两段试听未显示明确改善，随机扰动会使相同输入的渲染结果变化。保留当前默认算法。后续宜用相同声库长元音做盲听，并评估以渲染键固定种子。

### CUDA #2624、#2659

本机 nvidia-smi 显示 GTX 1050 Ti，计算能力 6.1，4 GiB 显存，驱动 582.78。上游 Windows 构建独立引用 Microsoft.ML.OnnxRuntime.Gpu.Windows 1.24.4，检查 CUDA 12.8 驱动接口和运行库。当前 PATH 未找到 cudart64_12、cublas64_12、cublasLt64_12、cufft64_11、cudnn64_9，NuGet 缓存没有该 GPU 包。没有安装运行库或测试 CUDA 推理，驱动显示的 CUDA 13.0 不能证明模型可运行。保留 DirectML 1.23.0 和 CPU 回退。若后续做 CUDA 独立包，先验证实际算子、显存峰值、长工程和回退，再决定是否发布。

### DAW #2644

上游依赖 OpenUtau Bridge、实例公告和 DawManager。文件事件防抖 250 ms，轮询周期 5 秒，手动断开后尊重用户选择。当前工程没有该通信层，本轮没有新增后台扫描或自动连接。未来可将外部 DAW 连接与本地 VST 实例表分离，按用户选择启用。保留现有选区导出、主题和更新器。

## 验证

Windows、SDK 9.0.321，最终相关回归 345 项通过，0 失败、0 跳过。已还原依赖。配置可信的 Vital 和上述 HiFi-GAN 模型后运行。以下命令从仓库根目录执行，需确认 dotnet --version 为 SDK 9。

```powershell
$env:UTVTU_TEST_SYNTH = 'C:/Program Files/Common Files/VST3/Vital.vst3'
$env:UTVTU_TEST_SYNTH_UID = 'vst3:56535456697461766974616c00000000'
$env:UTVTU_HIFI_MODEL = (Get-ChildItem (Join-Path ([Environment]::GetFolderPath('Personal')) 'OpenUtau Plus/Dependencies/pc_nsf_hifigan_44.1k_hop512_128bin_2025.02') -Filter '*.onnx').FullName
$env:UTVTU_HIFI_OUT = Join-Path $PWD.Path 'work/hifi-eval'
dotnet build OpenUtau.Test/OpenUtau.Test.csproj --no-restore -m:1 -p:RuntimeIdentifiers= -p:UsedAvaloniaProducts= -o work/vst-check
dotnet vstest work/vst-check/OpenUtau.Test.dll --TestCaseFilter:"FullyQualifiedName~DiffSingerPitchTimeline|FullyQualifiedName~USubbankToneRange|FullyQualifiedName~VietnamesePhonemizer|FullyQualifiedName~MusicMathTest|FullyQualifiedName~Voicevox|FullyQualifiedName~VoiceEditorLifetime|FullyQualifiedName~CurveCommandsInPart|FullyQualifiedName~PianoRoll|FullyQualifiedName~NoteEdit|FullyQualifiedName~NotesViewModel|FullyQualifiedName~NotesCanvas|FullyQualifiedName~SingerSearch|FullyQualifiedName~Hifisampler|FullyQualifiedName~.Format.|FullyQualifiedName~HnsepCacheTest|FullyQualifiedName~RecoveryPersistence|FullyQualifiedName~SingerPicker|FullyQualifiedName~DiffSingerUtils|FullyQualifiedName~DiffSingerTiming|FullyQualifiedName~DiffSingerScript|FullyQualifiedName~DocManager|FullyQualifiedName~SineFallback|FullyQualifiedName~RecoveryPersistenceTests|FullyQualifiedName~TrackMixEditingTests|FullyQualifiedName~PitchWrite|FullyQualifiedName~MaskedCurve|FullyQualifiedName~TrackRack|FullyQualifiedName~UnifiedEffectRackTests|FullyQualifiedName~UCurveTest|FullyQualifiedName~UstxYamlTest|FullyQualifiedName~.Vst.|FullyQualifiedName~VstProcessAllocation|FullyQualifiedName~OfflineVstExport|FullyQualifiedName~EffectsTabTests"
```

手动检查同轨左右滚动、切换相邻和重叠歌声片段、拖音试听开关与失去焦点时停音、多工程拖放的打开和追加。未实机核对界面，未连接运行中的 VOICEVOX 服务。

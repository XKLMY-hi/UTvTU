# UTVocal 引擎接入约定

应用只注册 2.1。3.0 在此阶段没有模型、适配器或可选择的入口。工程的渲染器 ID 保持 `UTVOCAL`，实际引擎由声库内 `singer.json` 的 `Version` 精确选定，未知版本拒绝加载。

## 本地运行时

UTVocal 2.1 按以下顺序解析运行时。编辑器不会执行工程、声库或压缩包指定的程序。

1. 安装目录下的 `UTVocal21/engine/python.exe`，使用随包 CPU 运行时。
2. 环境变量 `UTVOCAL_HOME`。
3. 在偏好设置中明确选择的本地目录，记录在 `%LOCALAPPDATA%/UTvTU/UTVocal/2.1/runtime.home`。只选可信来源。清除设置会删除这个记录，保留运行时文件。
4. 安装目录 `utvocal.home` 中的绝对路径。

手动选择时，发行目录应包含 `engine/python.exe`、`worker.py` 和 `convert.py`。开发目录应包含 `.venv/Scripts/python.exe` 和 `private/gen2/editor/utvtu21` 下的两个脚本。路径或组件校验失败时保留原设置。修改期间的合成继续使用原进程，下次合成取得工作锁后再切换。开发环境可通过 `UTVOCAL_DEVICE` 指定 `auto`、`cpu` 或 `cuda`。

## 接入下一个版本

1. 在 `OpenUtau.Core/UTVocal` 实现受信代码 `IUTVEngine`，在 `UTVEngines` 的内置清单注册。声库与工程不能传入程序、脚本或程序集路径。
2. 提供 `UTVEngineCapabilities`，声明声线数、最长乐句、支持的音符参数和曲线、可合成唱法的持久化 ID，以及音高预览支持。不得重排已有唱法和声线 ID。另加参数时同步扩展 `UTVControls` 的描述符、不可变音符快照、哈希、工程往返与撤销测试。
3. `Inspect` 只核实按功能所需的文件与配置，分别返回转换、渲染条件。实际设备和模型可用性由工作进程握手确认。按引擎实现 `ExtractAsync`、`EncodeVoice`、`DecodeVoice`。目前通用包格式为 1，图像、账户保护和原子写入由宿主管理，声线参数编码归各引擎。
4. `Layout` 必须在启动模型前给出位置、前导和总时长。合成结果与预留前导对齐，使用宿主输出采样率。音高预览的 tick 相对乐句，音高以 MIDI 半音表示，并返回可编辑帧掩码。引擎自行处理时钟和重采样。2.1 的 48 kHz、240 帧步长和工作进程协议仅用于 2.1。
5. 合成与音高预览只能读取乐句快照。排队、进程启动和工作中的取消均须释放占用，下一次请求可重试。缓存以版本和各声线参数摘要区分。手动音高、PITD、动态和包络分别只应用一次。

## 验证

运行 `OpenUtau.Test.App.UTVocalTests`。测试中的模拟引擎只注入一个临时声库，不会注册到应用。单音模型测试另需设置 `UTVOCAL_TEST_VOICE` 为本地 2.1 的 `.uv21` 参数文件，开发运行时还需 `UTVOCAL_HOME`。不提供测试声线时该项明确跳过。验证使用独立的日语「あ」音符，不导出声音或模型文件。

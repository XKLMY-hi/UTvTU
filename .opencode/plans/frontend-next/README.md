# UTvTU 第二代前端 · P0 / P1 审计

2026-12-12 · Windows · 分支 `codex/frontend-next` · 旧版 [60a68815](https://github.com/XKLMY-hi/UTvTU/tree/60a68815)（产品代码 0aa6b12d）。本次只有审计和验证工具，未改程序。下文的迁移步骤均待实施。

**建议先让旧界面调用可独立测试的应用逻辑，再从新窗口调用同一份逻辑。** 第一批从导出任务和编辑手势开始。旧版继续可运行。控件外观、工作区布局、导航方式和动效留给设计稿决定。

[源文件、输入事件、27 个命令和测试索引](inventory.md) · [复核脚本](inventory.py)

后续架构决策见 [NEXT 前端架构](architecture.md)，包含职责划分、控件库、主题覆盖和替换旧窗口的验收条件。

## P0 · 现有覆盖范围

按 Git 跟踪的文件统计。主程序 Views 有 40 份 AXAML，Controls 有 24 份（包括样式），ViewModels 有 50 份 C#。窗口、工具页、可分离宿主和对话框会复用同一内容，文件数不能当作窗口数。索引还覆盖纯 C# 控件、资源、命令、组件库和旧版应用层测试文件。下面按功能列出全部 40 份 Views 的文件主名，作为迁移核对表。每项都要记录新入口、行为测试及用户验收结果，允许合并入口。

|功能|旧 Views|验收操作与风险|
|---|---|---|
|启动与工作区|SplashWindow、WelcomeView、MainWindow、ToolWorkspaceView、LoadingWindow|启动、最近工程、拖入打开、未保存关闭、欢迎页和偏好遮罩、工具页返回、面板折叠与布局复位。重挂后焦点恢复，计时器和订阅不叠加。|
|工程与轨道|TimeSignatureDialog、ExpressionsDialog、TrackSettingsDialog、TrackColorDialog、VoiceColorMappingDialog|新建、模板、UTV 默认保存、历史范围提示、USTXP 另存和转换、媒体引用、中断恢复、导入轨道及音频。变速、拍号、重映射时间轴、歌手和渲染设置可回读。|
|音符与歌词|PianoRollDetachedWindow、LyricsDialog、LyricsReplaceDialog、NoteDefaultsDialog、PasteParamDialog、PhoneticAssistant|编曲双击进入、整轨与片段坐标、搜索替换、拼音和音素、选择性粘贴、工具切换、拆分与合并、分离和贴回后选区及播放位置。|
|混音与插件|MixerWindow、MixFxDialog、TrackEffectRack、VstEditorWindow、InstrumentDialog|轨道头与混音台联动、主输出、旁路和效果顺序、扫描路径、原生窗口关闭、参数撤销与重开、独立进程乐器冻结及失败清理。只承诺已有冻结能力。|
|导出与转录|RenderWindow、DsScriptExportDialog、TranscribeDialog|检查范围、路径和重名、分轨与混缩、取消和重试、转录结果归属。保留 MIDI、UST、干净 USTX、DS 及音频导出各自的入口。|
|声库与外部工具|SingersDialog、SingerSetupDialog、EditSubbanksDialog、MergeVoicebankDialog、SingerPublishDialog、ExeSetupDialog|试听、OTO 图与外部编辑器、子音源、安装与合并发布、渲染工具安装。避免写错声库，原文件写入需专门测试。|
|偏好与维护|PreferencesView、ThemeEditorWindow、PackageManagerDialog、UpdaterDialog、ShortcutOverviewWindow|保留音频设备、语言、路径、包、更新及快捷键查询。主题编辑器处置待设计确认，旧主题文件与偏好原样保留。|
|通用输入与开发|TypeInDialog、SliderDialog、DebugWindow、ControlGalleryWindow、DawUiGalleryView|确认与取消、键盘输入、日志和调试入口。旧画廊作为参考，用户设计稿到位后建立新组件预览。|

### 不能只按页面重写的交互

- **编曲**。PartsCanvas、PartControl、TrackHeaderCanvas 与 PartEditStates 分担选框、跨轨移动、伸缩、淡入淡出、擦除、平移。验证捕获丢失、临时选择、移除轨道后旧控件失效。MainWindow 还负责资源库、采样试听、VST 扫描、导入导出、自动保存和恢复。
- **钢琴卷帘**。PianoRoll、NotesCanvas、NotesViewModelHitTest、NoteEditStates 共用坐标与选区。分别验证绘制、试听键松开、曲线框选与水平或垂直拉伸、音高点和平滑、颤音起点/深度/周期、音素先行与重叠、歌词候选。检查滚动、缩放或换片段后的命中位置。
- **生命周期**。WorkspaceDialogHost、WorkspaceToolView、WindowEx 的宿主并不相同。对页面内嵌、弹出、重挂、关闭和切换工程分别测试。隐藏期间停无用计时器，重挂后订阅一次，彻底关闭后释放。VST 原生窗口单独核验焦点与销毁顺序。
- **音频和编辑事务**。混音台读数刷新不得新增历史。一次推子拖动形成一组，静音和独奏验证多轨影响。插件参数手势、预设、替换插件后撤销及 UTV 保存重开都要检查插件实例身份。

### 输入分派核对

窗口命令的 ID、键值、优先标记和目标方法见索引。MainWindow.axaml.cs 的 ShouldYieldShortcutToFocus、OnWindowKeyDown、OnKeyDown 与 PianoRoll.axaml.cs 的 OnKeyDown、OnKeyExtendedHandler 都参与处理。菜单显示文字还可能直接来自 AXAML。迁移时按焦点、修饰键、遮罩、编辑状态测试同一按键只执行一次。

|上下文|需要保留或单独确认的行为|
|---|---|
|窗口|优先标记共六条，Ctrl+S、Ctrl+M、Ctrl+W、Ctrl+1/2/3。Ctrl+W 控制混音台分离与贴回。另存 Ctrl+Shift+S，导出 Ctrl+Shift+R。快捷键总览无默认键。|
|输入与遮罩|纯文本输入、按钮空格、菜单 Enter、推子方向键与 0、数值字段 Enter/F2 先核对焦点。带 Ctrl/Alt 的组合走不同分支。工具页、欢迎或偏好遮罩及歌词候选框分别验证 Esc、Tab、Enter。|
|卷帘数字与显示|1–5 和 Shift+1–5 选工具，Alt+数字切表达式。R/T/U/I/O/L 切最终音高、提示、颤音、音高、音素和参数显示。P 切吸附，Alt+P 打开细分，W 切波形，Y 切试听。|
|卷帘编辑|上下移半音，Ctrl+上下移八度。左右移光标，Shift 扩选、Ctrl 移动音符、Alt 调长度。S 拆分、Ctrl+U 合并、Ctrl+R 载入渲染音高。复制和剪切区分音符与曲线，Ctrl+Shift+V 纯粘贴、Alt+V 选参数。|
|导航与手势|Home/End 在窗口与片段的范围不同，方括号跳转，PageUp/PageDown 切片段。调节音高曲线时 Enter 应用。拖动中 Esc 调用 FinishNoteEdit，先清状态再释放捕获；DocumentEditGesture.Dispose 会结束自己拥有的组，不能把所有 Cancel 都理解成回滚。|

上表是高风险分支摘要。动态插件命令、系统输入法、原生插件窗口和各种组合键的实际优先级仍需运行验证。源码索引只提供候选入口。

## P1 · 依赖与拆分顺序

### 现有边界

- OpenUtau 引用 Core、内置插件和 UTvTU.DawUI。Core 与 DawUI 均直接引用 UTvTU.Md3。主程序项目没有直接引用 SukiUI，TrackEffectRack 中的 SukiWindow 是历史注释。现有 FluentTheme、MD3 资源、颜色投影、自定义主题和业务代码中直接求色的地方需要分别处理。
- Views、Controls、ViewModels 的 C# 文件中，66 个命中 DocManager.Inst，33 个命中命令提交或撤销分组，29 个命中 MessageBus.Current，81 个命中订阅、计时器、卸载或释放。类别重叠，通知也会走 ExecuteCmd。优先逐个检查写操作，不能批量替换。
- WorkspaceCommandContext 已划分编辑和窗口操作。CommandRegistry 使用 Avalonia KeyGesture，AppSurface 定义在 ViewModels。保留稳定 ID 和启用条件；让前端解析键盘并提供文件选择、焦点和原生窗口句柄。应用层接收操作参数、返回结果与错误，避免引用控件、颜色或对话框。
- DocManager.Inst 代表当前工程。第一版仍按单活动工程设计。会话检查工程对象、目标对象和必要时的版本号，避免旧窗口或异步任务写入新工程。多工程并发另行评估。

### 建议实施卡

|顺序|改动边界|完成条件|
|---|---|---|
|1 导出任务|先为 RenderInputParser 和 RenderWindowJobOwner 建立无窗口测试，再移至独立应用层。旧 RenderWindow 继续负责选择路径、显示进度与请求取消。|新层无需 Avalonia 或旧主程序引用即可编译；输入无效、重复启动、关闭后迟到回调、取消后重试全部有测试。RenderInputValidationTests、RenderWindowJobOwnershipTests、RenderWindowWorkflowTests 同时通过。|
|2 编辑会话|沿用 DocumentEditGesture 和 TrackMixEditSession，先保留 DocManager 作为唯一写入端。将控件捕获、指针坐标和值提示留给旧前端适配。|空拖动不留历史，保存会封组，继续拖动开新组，不结束其他控件的组。切工程或删目标后旧手势失效。重开 UTV 后逐步撤销、重做结果一致。|
|3 工程操作|从 MainWindow 抽取保存决策、导入和恢复流程。窗口负责展示历史缺口、覆盖和失败提示。|取消不改路径和保存标记；等待确认期间工程或历史变化则重查；未命名工程、媒体引用、USTXP 和 UTV 中断恢复全部覆盖。|
|4 插件和异步发布|从 InstrumentDialog 提取冻结结果校验和发布，保留进程隔离。原生编辑器句柄继续由 Windows 宿主管理。|关闭、取消、工程或修订变化、存在活动撤销组、目标已移除、静音输出时丢弃结果并清理临时文件；成功时新增或替换可撤销。|
|5 输入和导航|保留命令 ID，把 KeyGesture 解析留在 UI；将编辑器、工具页、输入框和主窗口的分派规则写成表驱动测试。|同一快捷键在编曲、卷帘、歌词、推子和遮罩下只触发正确目标。旧版菜单提示与实际行为逐项核对。|
|6 绘制与主题|先分离时间轴坐标、命中与可见区计算。新设计系统接收用户提供的图像和 HTML，图标沿用原始 SVG 路径与描边。|新旧宿主分别启动；新前端无旧主题资源依赖。移除 Core 的 MD3 引用前查清传递引用并做独立构建。旧前端和旧样式测试在替代覆盖通过后再清理。|

第一张卡选择导出是因为这两个类当前只依赖基础库或 Core，生命周期清晰，能先验证应用层依赖方向。不要在同一提交里同时改渲染器、窗口和工程格式。

### 性能与退出条件

原基线万音符工程单独测量，首次保存 3564 ms、首次恢复快照 2044 ms、后续 20 次音量编辑平均 104.54 ms、保存 1726 ms、重开 2958 ms。DocManager.EndUndoGroup、Undo、Redo 直接调用 RecordRecovery，增量达到 64 条后下次重建快照。先分别测序列化、媒体处理和 SQLite 提交耗时。若异步化，须保证写入顺序、失败可见、保存和关闭时等待正确版本，并做中断恢复验证。避免仅调低同步级别。

现有数据没有覆盖帧率、输入延迟与显存。重建绘制前用相同机器、DPI、窗口尺寸和工程固定脚本测试平移、缩放、连续拖音符、播放时滚动及混音台开关。报告帧时间中位数和 P95、输入到呈现延迟、分配量、反复重挂后的存活对象。Headless 测试只用于行为与布局，视觉和听感由用户实机验收。

### 验证记录

- 旧版全量与补测合计 1554 通过，ENUNU 实机服务未验证。本次复用该提交的 Windows 测试程序集，选取下列 12 个测试类，116 通过，0 失败，0 跳过。没有重新运行全部测试。
- 在完整仓库根目录执行 `python .opencode/plans/frontend-next/inventory.py --check` 可核对固定版本索引。使用 .NET SDK 9 和基线构建产物复跑选集。

```powershell
$cases = 'WorkspaceCommandContextTests|ViewShortcutRegistryTests|WindowShortcutFocusTests|ShortcutOverviewTests|DocumentEditGestureTests|MixGestureCaptureTests|NoteGestureLifetimeTests|WorkspaceSessionTests|TrackMixEditingTests|RenderWindowJobOwnershipTests|TrackHeaderCanvasLifetimeTests|UtvProjectTests' -split '\|'
$filter = ($cases | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
dotnet vstest work/baseline-check/OpenUtau.Test.dll --TestCaseFilter:"$filter"
```

旧界面退出前逐项复核功能表、保留兼容格式和必要的旧文件读取路径，补齐新前端行为测试、性能对照和用户验收。停靠、多工程和实时乐器等新功能独立排期。

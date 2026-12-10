# UTV 独立工程框架（实验 schema 3）

需要本机已有 Python 3、PyYAML 和 mido。SQLite 由 Python 标准库提供。在解压目录执行：

    python -B test_slice.py
    python -B utv.py import fixtures/phrase.mid my-song
    python -B utv.py inspect my-song
    python -B utv.py sing my-song <MIDI轨道ID> la --channel 2
    python -B utv.py save my-song
    python -B utv.py pack my-song song.zip
    python -B utv.py unpack song.zip relocated

inspect 中 order 和 tracks 给出轨道 ID。--channel 使用 0 至 15。示例 MIDI 故意包含同音高重叠。用单声部样件验证导出：

    python -B utv.py import fixtures/melody.ustx vocals
    python -B utv.py inspect vocals
    python -B utv.py export vocals <歌声轨道ID> vocal.ust
    python -B utv.py export vocals <歌声轨道ID> vocal.ustx

操作报告为 JSON，包含位置、原因和详情；需要归档时可重定向标准输出。undo/redo/save 均接受工程目录。输出目标须为新路径。

## 存储与历史

日常工程目录包含 project.utv（SQLite schema 3）和 media/（按 SHA256 命名）。作曲素材、轨道、放置实例各有 ID。拍点位置使用工程 PPQ，绝对锚点使用纳秒，音频裁剪使用源采样帧。两种锚点的变速映射、设备运行和音频处理留待后续。混音通道、主总线、发送和自动化以 ID 引用；缺插件保留标识与不透明状态。移除轨道的测试采用离线占位策略。外链仅保留定位信息，本轮没有自动搜索外部磁盘。

一次手势用一笔 SQLite 事务保存带版本的分区变化、完整快照、时间线与游标；保存点独立。撤销后新编辑替换活动 redo，先前快照保留。素材先写临时文件再发布，数据库随后引用。便携 ZIP 使用 SQLite backup 快照，带入历史快照所引用的嵌入资源并逐项校验，只接受白名单路径。解包到新目录；便携包上限 128 MiB，当前是小样件实验。没有旧版 schema 自动迁移。缓存、宿主设置、SQLite 日志不随包交付。

## 交换边界

MIDI 读取 PPQ 与 tempo/meter，保留源字节和每轨同刻事件顺序。显示音符按通道、音高 FIFO 配对，原事件保留。另行选择轨道、通道与默认歌词可生成歌声素材。SMPTE 分时和独立序列 type 2 未实现，未验证任意元事件语义。UST 支持 UTF-8/CP932 输入、CP932 严格输出；选轨导出遇重叠、不可编码歌词或变速直接报错。USTX 只实现干净的 0.10 基本音符子集，要求初始单一拍号；原生 USTXP、旧版迁移、完整调声与跨版本兼容尚未验收。非 480 PPQ 导出直接拒绝；自动换算与舍入报告待实现。导出只投影选定歌声轨。通用字段按白名单生成。

## 验证

三组 unittest 使用随包合成文件。覆盖 UST/USTX 两读两写内部回读、音符和片段绝对位置、字段损失、相同 tick 的 tempo/note/CC 顺序、重复音配对、program/pitch bend 类型、源字节保留、复音 UST 拒绝、跨域保存重开撤销与重做、轨道占位和重排、事务中断、活跃 WAL 下打包、资源重定位、路径和摘要拒绝。大工程性能、音频播放、真实设备、完整桌面应用交互尚未验证。基线 NEXT 31e28cd8，仅用作只读参考；本框架不能替代已发布软件的保存入口。

## 独立读取验收

运行全部回归：`python -B -m unittest discover -v`。在本地用官方 OpenUtau 0.1.577.6 的 OpenUtau.Core.dll 独立读取了本模块导出的 CP932 UST 与 USTX 0.10 单音样件，逐项检查绝对位置 120 tick、时长 240 tick、音高 62、歌词「あ」和 120 BPM。验收仅调用核心读取器，覆盖此合成子集；未做桌面播放或任意工程兼容认证。USTX 写出补齐中性音高点和禁用的颤音，并拒绝会被该读取器自动延长的短音。该实验不参与桌面软件的构建与保存。

## Windows 桌面歌声副本

从文件菜单另存实验 UTV 副本，打开新目录中的 project.utv 后开始记录。再次另存到新目录时，桌面扩展 utvtu_desktop_v2 在同一 SQLite 事务中保存当前内容、保留的手势和游标。打开新版桌面目录后，普通保存会在同一个 project.utv 内提交事务，并检查是否已有其他会话更新。普通新建工程仍保存为 USTXP。框架的 revision 表记录该副本的一次修订；桌面手势位于扩展的版本 1 历史中。

歌声音符移动和改词、WAV 片段移动和两端裁剪、淡入淡出，以及轨道音量、声像、静音和独奏均可恢复。同一手势可包含多个领域的操作并一起撤销。扩展历史版本 2 用于包含音频或混音的手势；旧版歌声历史继续可读。首次打开旧桌面副本从零步开始。执行其他种类的编辑后仍可在当前会话撤销，但历史副本保存会报告限制，可以将作品另存为 USTXP。轨道、起点、名称完全相同的片段，以及同一片段中起点、音高、歌词、时值完全相同的音符，目前无法唯一绑定；保存或重开时会报告身份歧义。

## USTXP 迁移检查清单

文件菜单的「只读转换 USTXP 到新 UTV 工程」保留原文件字节和 SHA-256（桌面扩展 migration），不会在源目录写迁移备份。当前只嵌入可读取的 RIFF/WAVE；迁移前缺文件会报告并停止。已生成工程缺媒体时保留片段及相对引用。调声、插件和未知字段依赖桌面 YAML；归档的原件不会随当前编辑更新。

切换默认格式之前需通过以下验收：

- 所有桌面音频格式都能往返，缺失素材可定位、重新关联，长素材打包与恢复通过测试。
- 现有轨道上的 WAV 新增、删除及替换可通过历史版本 3 恢复；右键片段选择「在此片段后添加音频…」可复用当前轨道。桌面「导入音频」追加末轨与 WAV 片段，历史版本 4 把两步作为一次手势保存，撤销后关闭再打开仍可重做。末轨为空或仅含 WAV 时也可持久撤销删除。轨道及其混音通道按稳定 ID 恢复。历史版本 5 支持在中间插轨、删除空轨或仅含 WAV 的轨道，以及相邻轨道上下移动。回放先验证轨道和邻轨 ID，再按原属轨道重算活动 WAV 的位置编号。重排经过歌声轨道时保留歌声片段及音符身份。历史版本 6 将已删除歌声片段的桌面 YAML、音符绑定和编排实例 ID 随轨道保留。载入后校验已保存字段；无法无损还原或身份有歧义时拒绝写入。中间布局变更受影响的轨道若配置了 VST 插槽（含缺失插件），仍要求回退；实际宿主按轨道编号管理实例。待验收加载中插件重排、路由及自动化回放。内容相同的实例共享媒体文件。保存会保留重做或撤销仍引用的素材，另存副本也包含这些素材。当前不自动清理废弃媒体。下一步用合成插件验证效果器参数手势及恢复后输出，用两轨发送到同一总线的样例验证路由与自动化往返。声轨 VST 插槽的 UID、旁路和处理器状态仍由桌面 YAML 保存；实际加载插件后的声音与自动化回放待验收。UTV 公共编排目前写出每轨到主通道的输出，devices 和 automation 为空。任意总线、发送和自动化尚未完成桌面往返验收。
- 从真实旧版本样本生成字段级迁移报告，并通过旧工程长期只读、另存 USTXP、外部格式兼容导出三条路径的回归。
- 在多会话冲突、进程中断、磁盘写满和自动恢复场景下检验保存点与历史，完成桌面文件选择器及大工程验收。
- 用户另行批准切换默认；保留旧读取器和显式 USTXP 导出。发生兼容问题时可打开原件，或将当前桌面工程另存 USTXP。

### 桌面日常编辑与持久历史

| 操作 | 当前行为 | 桌面或核心入口 |
| --- | --- | --- |
| 移音符、改词，含复合手势 | 保存并跨会话撤销、重做 | MoveNoteCommand、ChangeNoteLyricCommand，UtvHistory.Execute |
| 新增、删除、缩放音符 | 本次会话使用这些命令后拒绝保存 UTV，可另存 USTXP | NotesViewModel、NoteEditStates、ResizeNoteCommand |
| 绘制音高或表情曲线、修改速度 | 既有值随工程保存；执行编辑命令后拒绝保存 UTV | NoteEditStates 的 SetCurveCommand、PlaybackViewModel 的 BpmCommand |
| 音频片段、轨道增删与排序、音量声像及静音独奏 | 已接入历史的命令可跨会话恢复，已配置插件槽的布局限制见上文 | UtvArrangementHistory、UtvTrackHistory |
| VST 插槽已保存的 UID、旁路、状态字节 | 可作为轨道快照保存。插件自身状态更新没有独立历史；换插件和切旁路的桌面命令会触发不支持编辑保护 | TrackMixCommands.SetVstPlugin、ToggleVstBypass；VstPluginManager.SaveAllStates |
| 独立混音自动化、任意发送与总线 | 此桌面 UTV 路径尚无完整写入、回放及验收；框架布局已有 automation 或 devices 时，轨道布局更新受保护 | UtvProject.UpdateTrackOrder |

切默认前优先打通新增、删除与缩放音符：仅仅录入一段新旋律就会触发保存回退。其次验收绘制曲线与变速，并验证真实插件宿主的状态和轨道重排。

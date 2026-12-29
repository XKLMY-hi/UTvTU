# UTvTU NEXT 工作区界面约定

## 按用户正在做的事组织界面

创作过程中，工程、播放位置和选区保持可见。修改当前轨道的属性留在检查器，多步骤任务在工作区内打开，完成后回到原选区。全局资源管理与工程内容分开，声库缺失、转录模型未安装等问题在用到它们的位置提供入口。

对话框标题由宿主显示一次。正文说明操作对象、即时预览或必要的风险信息。主要操作只保留一个，放在右下角。用固定的操作区配合可滚动的内容区，保证窗口变矮、说明换行和按键导航时依然能完成任务。

## 共用资源

颜色与尺寸在 [Palette.axaml](../UTvTU.Next/Palette.axaml)，控件样式在 [DialogActions.axaml](../OpenUtau/Styles/DialogActions.axaml)，输入与列表在 [FrontendTools.axaml](../OpenUtau/Styles/FrontendTools.axaml)。下面的资源名都带 `Next.` 前缀。XAML 使用 `DynamicResource`，绘图代码通过 `NextPalette` 获取当前主题。

| 用途 | 表面 | 前景 |
| --- | --- | --- |
| 窗口、分栏、编辑画布 | StudioBase、StudioPanel、StudioCanvas | StudioText |
| 组内工具、输入域 | StudioTool、Insert | StudioText、StudioMuted |
| 提交、新建等主要操作 | StudioAction | OnPrimary |
| 当前选中行或范围 | Selection | OnSelection |
| 冲突、移除操作 | StudioPanel 或 StudioTool | Warning |

轨道颜色表达内容归属，选中状态与键盘焦点分别使用独立的选中色和焦点描边。告警同时给出文字。标准色板下正文与表面的对比度目标至少为 4.5∶1，禁用项另有透明度。

| 项目 | 资源或样式类 | 默认值 |
| --- | --- | --- |
| 标题、分组、正文、提示 | nextTitle、nextHeading、nextBody、nextHint | 18、14、13、12 |
| 字号 | TitleSize、HeadingSize、BodySize、CaptionSize | 同上 |
| 标签、密集读数 | LabelSize、ReadoutSize | 11、10 |
| 控件高度 | ControlHeight、CompactHeight | 34、28 |
| 圆角 | SmallRadius、ControlRadius、PanelRadius | 4、6、8 |
| 间距 | SmallGap、Gap、GroupGap、SectionGap | 4、8、12、16 |

`Button.nextAction` 可放图标和文字组合，`primary` 用于主要操作，`quiet` 用于低优先级动作，`danger` 用于移除，`compact` 用于密集工具条。`Button.dialogAction` 用于对话框底部的纯文本操作。窗口内的旧工具使用 `WorkspaceToolView` 和 `refinedTool`，便于局部应用文本输入、列表与焦点样式。

```xml
<Grid RowDefinitions="*,Auto" RowSpacing="{DynamicResource Next.SectionGap}">
  <ScrollViewer HorizontalScrollBarVisibility="Disabled" VerticalScrollBarVisibility="Auto">
    <StackPanel Spacing="{DynamicResource Next.Gap}">
      <!-- 放置可编辑内容或预览 -->
    </StackPanel>
  </ScrollViewer>
  <StackPanel Grid.Row="1" Classes="dialogActions">
    <Button Classes="text dialogAction" Content="{DynamicResource button.cancel}" Click="OnCancel"/>
    <Button Classes="primary dialogAction" Content="{DynamicResource button.save}" Click="OnSave"/>
  </StackPanel>
</Grid>
```

对长列表或数据表格，直接把带内部滚动的控件放进星号行。表头和按钮保留自动尺寸。需要键盘激活的入口使用可聚焦的 Button，标签通过 Content 或 AutomationProperties.Name 和控件关联。

## 通道优先的轨道头

[轨道头](../OpenUtau/Controls/TrackHeader.axaml)与编曲内容共用垂直偏移和轨高。标准布局以 264 × 84 为参考。改变高度时只调整已有控件的可见性和位置，避免打断改名、拖动和音源菜单。

| 轨高 | 保持可见的操作 |
| --- | --- |
| 小于 63 | 轨号、轨名、实际增益、M、S、更多操作和双声道电平 |
| 63 至 95 | 增加音源、音量推子和 FX 数量 |
| 96 及以上 | 增加声像和设置，歌声轨显示渲染器与音素器，其他轨道提供对应的片段操作 |

列宽降至 214 及以下时先收紧边距、字号和图标。小于 186 时进一步缩小 M 和 S 的占位。长轨名截断后可悬停查看，F2 打开行内编辑。选轨和改名分别使用单击与双击。

亮暗主题共用 `Next.TrackHeader`、`TrackSelected`、`TrackSecondary`、`TrackSeparator` 等资源。M、S 用字母和状态色共同表达。编曲与混音台独立消费左右峰值，电平变化只重绘表面，避免牵动整排控件重新布局。主输出的响度与真峰值取自主推子之后，节拍提示音单独叠加。

验证入口为 `TrackHeaderLayoutTests`、`TrackHeaderMeterTests`、`TrackMixEditingTests` 和 `MixerTrackStripTest`。真机重点检查高缩放下的长中文名、窄列下的 M/S 命中，以及轨道滚动时的键盘焦点。

## 合成引擎与插件设置

「合成引擎」中，UTVocal 的合成、转制各有一项检测结果。显示“已找到组件”只代表当前版本的文件与设备配置通过检查。重新检测可在安装或修复环境后手动触发，无需加载模型或开始合成。仅从用户明确选择的可信目录配置本地运行环境。内置环境或 `UTVOCAL_HOME` 生效时，显示当前来源并保留清除用户指定目录的操作。

「VST 插件」、首页与资源库共用后台扫描。启动令牌只等缓存就绪。扫描期间仍可编辑，未识别的 VST3 文件在设置中按名称和具体原因列出，悬停显示路径。探针缺失的全局提示只显示一次。设置页显示已发现的乐器和效果器，不受资源库当前的搜索词影响。关闭设置保留后台扫描，返回时读取最新列表。列表数量、类型和文件路径取自同一份结果。

搜索框固定在分类列表上方。`Ctrl+F` 聚焦并选中查询文字。`Esc` 在搜索框中先清空非空查询。设置页中的选项、按钮和标题都可用于查找分类。

## 迁移与验收

[WorkspaceTheme](../OpenUtau/Theming/WorkspaceTheme.cs) 将旧主题键映射到编辑器子树，跟随宿主切换亮暗色。新页面直接使用 NEXT 资源，避免扩散兼容键。默认工作区与 `--classic` 兼容首页共用颜色和字号，兼容入口仍保留模板、最近工程和工作区导航。

首页使用 [StudioHome](../OpenUtau/Views/StudioHome.axaml)，由主窗口维护会话和返回动作。分离钢琴窗、混音台、主题编辑和调试窗口通过 [WorkspaceChildFrame](../OpenUtau/Controls/WorkspaceChildFrame.axaml) 共享标题区域。分离窗口的「停靠」与系统关闭按钮使用同一个归还流程，先从原窗口摘下控件并完成布局，再挂回主窗口。插件原生编辑器由插件提供，打不开时使用宿主的内嵌诊断页。

- `StudioHomeTests` 覆盖首页与正在编辑的作品、快捷键、模板、恢复和歌手选择。
- `DetachReparentLayoutTests` 与 `MixFxDialogTests` 覆盖跨窗停靠、混音表刷新和效果模块颜色。
- `NextStudioDesignTests` 验证真实控件尺寸、两种主题下的对比度，以及小窗口的输入域与操作区。
- `NextNoteDefaultsTests` 检查滑音曲线、颤音淡入淡出、预设增删，以及连续拖动只在结束编辑时持久化。
- `NextVoiceToolTests` 检查转录依赖的安装入口、声库工具的短窗口布局，以及映射文件空字段和读取中断。
- `NextSettingsTests` 检查 UTVocal 运行环境优先级的界面状态、VST 插件扫描、搜索与窄窗下的时间读数。
- `WelcomeViewTests` 检查兼容首页的导航、焦点顺序、资源与品牌图形。

无头测试用于检查布局、交互与资源。实机评审另看 Windows 高缩放、中文与英文长标签、键盘焦点、长音色名称和异常文件的反馈。

const studies=[
  {
    brand:'Synthesizer V',tag:'歌声编辑',title:'看见音符里唱出的变化',
    observation:'在 Studio 2 的整窗图里，音符有清楚的起止边界，连续的音高线从一个字过渡到下一个字。发音标注与音符分层。',
    choice:'在编曲里就显示起音对齐的歌词。展开后，选中的「り」在卷帘、发音行和检查器互相对应。首音素提前量只在有数据的地方出现。',
    detail:'副歌 A　/　当前字「り」　/　首音素 −38 ms 为示例数据。',
    scene:'voice',sample:'pitch',dir:'A',source:'https://dreamtonics.com/synthesizerv/',
    image:'https://dreamtonics.com/assets/product-hero-2x-c4ggMdar.webp',
    extra:['发音手册','https://sv2.docs.dreamtonics.com/en/phonemes']
  },{
    brand:'ACE Studio',tag:'工作区层级',title:'把编辑器放在原句下面',
    observation:'片段编辑器在编曲画布下方打开，右上角可以展开。打开与收起的说明图特意突出了模式入口和展开按钮。',
    choice:'双击片段后仍保留上方轨道。单击别轨只换检查对象，正在改的副歌保持反白。需要更大卷帘时，点下栏右端的展开键。',
    detail:'上方查找主唱和和声，下方编辑这句。参考图为厂商手册的按钮位置示意。',
    scene:'voice',sample:'split',dir:'A',source:'https://docs.acestudio.ai/project/arrangement-in-canvas/clips/clip-editor',
    image:'https://docs.acestudio.ai/assets/product-wiki/clip-editor-opening-and-closing-the-clip-editor.png',
    extra:['钢琴卷帘原图','https://docs.acestudio.ai/assets/product-wiki/clip-editor-piano-roll.png']
  },{
    brand:'Bitwig Studio',tag:'多轨参照',title:'让主唱留在和声后面',
    observation:'Bitwig Studio 6 的叠层编辑图把灰色音频波形和彩色音符放在同一网格里，能沿拍点比较不同来源。',
    choice:'和声保留实心音符与歌词，主唱退成空心轮廓。两条声部使用相同音域和时间坐标，避免参照文字和当前歌词挤在一起。',
    detail:'空心为主唱参照，实心为和声 L。只允许修改当前声部。',
    scene:'voice',sample:'layers',dir:'A',source:'https://www.bitwig.com/stories/on-another-level-bitwig-studio-6-is-out-now-416/',
    image:'https://assets.bitwig.net/media/image/bitwig-studio_bws6_layered-editing/Bitwig-Studio_BWS6_Layered-Editing_LG-SD.png?v=6TMbRkvyVD'
  },{
    brand:'Cakewalk SONAR',tag:'通道身份',title:'从轨头一路认到推子',
    observation:'Sonar 混音台用底部色条和轨号标识轨道。旧版手册图 97 还说明同一轨色如何贯穿轨道视图、控制台、检查器和片段前景。',
    choice:'和声 L 的 02 号和蓝色一起进入轨头、检查器与混音台。黄色独奏和红色静音单独编码，换轨色不会改变这两个按钮的含义。',
    detail:'找出 02 和声 L，观察它在编曲、右栏与混音台的对应位置。',
    scene:'mix',sample:'routing',dir:'A',source:'https://legacy.cakewalk.com/Documentation?help=Playback.34.html&language=3&product=SONAR',
    image:'https://www.cakewalk.com/_next/static/media/sonar-mix-main.ff6f5d03.webp',
    extra:['Sonar 产品页','https://www.cakewalk.com/sonar']
  },{
    brand:'Cubase',tag:'混音与刻度',title:'分清电平和增益',
    observation:'Cubase 的 MixConsole 实图在上下两端重复通道色。中间的电平表和推子各占一列，效果器插槽与控制按钮横向对齐。',
    choice:'控台稿保留通道顶部色签，分出窄电平槽和推子零点，底部用固定宽度数值表示增益。紧凑编曲区只留一条细色线，减少重复色带。',
    detail:'关注每条通道的电平、推子中心线与底部 dB 读数。数据均为示意。',
    scene:'mix',sample:'console',dir:'B',source:'https://www.steinberg.help/r/cubase-pro/15.0/en/cubase_nuendo/topics/project_window/project_window_overview_r.html',
    image:'https://ocl-steinberg-live.steinberg.net/_storage/asset/257428/storage/PNG_extra-large_5500px/257428-extra-large.png',
    extra:['编曲原图','https://ocl-steinberg-live.steinberg.net/_storage/asset/247227/storage/PNG_extra-large_5500px/247227-extra-large.png']
  },{
    brand:'Ableton Live',tag:'片段密度',title:'让每类素材有自己的形状',
    observation:'Live Lite 编曲图里，MIDI 的音符短条、音频波形和压缩轨道排在同一标尺上。即使不读轨道名，也能比较节奏密度。',
    choice:'保留三种图形。歌声看字和转音，乐器看长音或和弦，音频看瞬态。谱纸稿用连续拍线和细上沿划分片段，避免浅底被大块填色占满。',
    detail:'电钢琴、贝斯、鼓组、底噪和弦乐使用不同的预览形状。',
    scene:'arrange',sample:'data',dir:'C',source:'https://www.ableton.com/en/products/live-lite/what-is-live-lite/',
    image:'https://ableton-production.imgix.net/components/text-beside-media/live-lite-arrangement.jpg?auto=compress%2Cformat&w=1920',
    extra:['编曲手册','https://www.ableton.com/en/live-manual/12/arrangement-view/']
  },{
    brand:'FabFilter Pro-Q 4',tag:'线条与读数',title:'让曲线和数值对得上',
    observation:'在 Pro-Q 4 的示例图里，灰色频谱位于后方，彩色频段和黄色总响应曲线有清楚的明度差。控制点帮助识别作用位置。',
    choice:'音高线加细衬线，穿过音符时保留字形。下方张力曲线标出当前音符中点的取样值，右侧把音符偏移、曲线值和合计并排显示。',
    detail:'对照当前「り」的张力。音符 +12，加上曲线 −4，得到 +8。这是概念稿的读数示例。',
    scene:'voice',sample:'curve',dir:'A',source:'https://www.fabfilter.com/help/pro-q/using/eqdisplay',
    image:'https://cdn-b.fabfilter.com/img/products/pro-q-4-screenshot.jpg?v=1733993612'
  }
];

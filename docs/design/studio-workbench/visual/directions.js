// 视觉对照稿。沿用父页的工程模型与命令，所有绘制都只消费示例数据。
(() => {
'use strict';
const base={scene,panel,chrome,head,clipBox,roll,notes,home,vocalAttrs,dock,strip,lane,sync,audioEditor};
const styles=[
  ['A','声迹','trace','把正在唱的这句放在最前面'],
  ['B','控台','desk','比对轨号、电平、通道和推子'],
  ['C','谱纸','score','看清拍点、歌词和字音的对应'],
  ['O','原稿','original','上一版通道优先布局']
];
let mode=styles.find(x=>x[0]===query.get('visual'))||styles[0];
const isBase=()=>mode[0]==='O';
const day={A:false,B:true,C:true,O:false};
const pigments={
  A:['#69e1ca','#94caff','#9bbbe5','#f5c479','#d5db91','#f6a589','#e3ac9b','#e2c19b','#dcebea'],
  a:['#007463','#245f9a','#465a8f','#97510c','#696828','#a64321','#854b3d','#88521e','#193a41'],
  B:['#e4a33d','#e9c37b','#f1d6a4','#73c4bb','#a9c8a2','#e38365','#d1937a','#98beb6','#f6ecda'],
  C:['#124cd8','#265ba5','#39698d','#835a07','#947400','#b2432c','#965441','#746329','#20262e'],
  c:['#92bcff','#97d5ee','#acd9ff','#ffc066','#efd695','#ff917e','#ffb697','#e2c68a','#f1f4fe']
};
function pigmentsFor(s){
  const k=mode[0];
  return pigments[(k==='A'&&s.light||k==='C'&&!s.light)?k.toLowerCase():k];
}
function paint(s){
  const inks=pigmentsFor(s);
  const index=t=>t.name==='主唱'?0:t.name==='和声 L'?1:t.name==='和声 R'?2:t.name==='电钢琴'?3:
    t.name==='贝斯'?4:t.name==='鼓组'||t.src==='Drums.wav'?5:t.name==='弦乐'?7:
    t.kind==='v'?1:t.kind==='i'?3:t.kind==='a'?6:8;
  return {...s,tracks:s.tracks.map(t=>({...t,color:inks[index(t)]})),master:{...s.master,color:inks[8]}};
}
// 品牌几何来自原始 HTML 的 Mark 和 Brace open / close。保留描边、端点与右侧镜像。
const markPath='M8 13 H24 M16 13 V29 M40 13 H56 M48 13 V29 M27 25 L32 35 L37 25 M9 41 V44 Q9 51 16 51 Q23 51 23 44 V41 M55 41 V44 Q55 51 48 51 Q41 51 41 44 V41';
const bracePath='M20 4 H14 Q10 4 10 8 V18 Q10 22 4 22 Q10 22 10 26 V36 Q10 40 14 40 H20';
const sign=(kind='mark',sz=28)=>{
  const isMark=kind==='mark';
  return `<svg class="sign ${kind}" aria-hidden="true" width="${isMark?sz:sz*28/48}" height="${sz}" viewBox="${isMark?'0 0 64 64':'-2 -2 28 48'}" preserveAspectRatio="none"><path d="${isMark?markPath:bracePath}" fill="none" stroke="currentColor" stroke-width="${isMark?sz/8:sz*8.727/52.36}" stroke-linecap="round" stroke-linejoin="round" vector-effect="non-scaling-stroke"/></svg>`;
};
const brackets=(text,sz=15)=>sign('open',sz)+text+sign('close',sz);
const examples=['voice','arrange','mix','many','lyrics','instrument','audio','mixed','repair','library','first','home','delivery'];
scene=(name,light=day[mode[0]])=>{
  const s=base.scene(name,light);
  if(name==='voice'||name==='lyrics')s.cursor=11.17;
  return s;
};
preview=s=>`<nav class="preview visual-nav" aria-label="设计对比，不属于产品界面">
  <b>视觉对照</b>
  <div class="modes">${styles.map(([code,title,theme,tip],i)=>`<button type="button" data-style="${code}" aria-pressed="${mode[0]===code}" title="${tip}"><kbd>${(i+1)%4}</kbd>${title}</button>`).join('')}</div>
  ${line}${sel('scene',examples.map(k=>[k,views[k]]),s.name,'切换示例场景，将重置当前示例')}
  ${ib('reset','rotate-ccw','重置本场景')}
  ${grow}${span('无声概念稿 · 按数字键切换风格','tips quiet')}
  ${b('theme',icon('palette',14)+(s.light?'看暗色':'看浅色'),'theme-btn','切换本方案的明暗外观')}
  ${line}<a class="compare-link" href="visual/comparison.png" target="_blank" rel="noopener">同屏对照</a><a href="visual/references.html" target="_blank" rel="noopener">设计参考 ↗</a>
</nav>`;
panel=s=>isBase()?base.panel(s):base.panel(paint(s)).replace('class="ui ','class="ui art '+mode[2]+' ');
// 仅在宽屏 A 稿显示。同一条时间标尺的缩略视图，复用原有定位命令。
function overview(s){
  const count=s.tracks.length;
  const mini=s.tracks.map((t,i)=>{
    const h=100/count;
    return t.cl.map((p,k)=>{
      const on=s.tab==='edit'&&s.target[0]===i&&s.target[1]===k;
      return `<rect x="${(p.start-1)*100+1.5}" y="${dec(h*i+1)}" width="${Math.max(1,p.len*100-3)}" height="${dec(h*.72)}" opacity="${on?1:muted(s,t)?.14:i===s.selection[0]?.82:.47}" fill="${t.color}"/>`;
    }).join('');
  }).join('');
  return `<div class="overview numbers" ${doIt('seek','全曲概览，拖动定位')}><div>${svg('0 0 1600 100',mini,'palette-map')}</div>${s.loop?loopBar(s):''}${playLine(s,true)}</div>`;
}

chrome=s=>{
  if(isBase())return base.chrome(s);
  const run=(a,g,tip,c='',n=17)=>ib(a,g,tip,c,n);
  const controls=`<div class="transport-keys flex">
      ${run('rewind','skip-back','回到开头')+run('stop','square','停止并返回起点','stop',15)+run('play',s.playing?'pause':'play',s.playing?'暂停':'播放走带 · 无声预览','play'+(s.playing?' running':''),19)+run('loop','repeat-2','循环当前片段',s.loop?'on':'')}
    </div>`;
  const counter=`<div class="time flex"><b class="position">${loc(s)}</b><span class="stamp">${commonTime(s)}</span></div>`;
  const tempo=`<span class="tempo">92.0<small>BPM</small></span><span class="signature mono">4/4</span>${run('metro','timer','节拍器 · 状态演示',s.metro?'on':'')}`;
  return `<header class="app-title flex">
    ${b('home',sign()+'<span>UTvTU</span>','brand','首页与最近工程')}
    ${['文件','编辑','视图','轨道','工具','帮助'].map(t=>b('menu:'+t,t,'menu')).join('')}
    ${grow}<span class="project cut">${html(s.project)}</span>${grow}
    ${ib('settings','settings-2','使用偏好')}
    <span class="win" aria-hidden="true">─</span><span class="win" aria-hidden="true">□</span><span class="win" aria-hidden="true">×</span>
  </header>
  <div class="transport bar">
    ${controls}${line}<div class="display-group flex">${counter}${line}${tempo}</div>${mode[0]==='A'?overview(s):grow}
    ${s.issue?b('locate',icon('triangle-alert')+'1 个声源缺失','warning raised'):s.name==='first'&&!s.tracks[0].src?span('尚未选择歌手','warning small t-wide'):''}
    ${run('undo','undo-2','撤销 Ctrl+Z')+run('redo','redo-2','重做 Ctrl+Y')+run('save','save','保存 Ctrl+S · 预览不写盘')}
    ${line}${b('delivery',icon('audio-lines',17)+'渲染','filled render')}
  </div>`;
};
head=(s,t,i,force=0)=>{
  const h=force||s.row;
  if(isBase()||(s.mode==='source'&&h!==42))return base.head(s,t,i,force);
  const title=html(t.name),sel=s.selection[0]===i;
  const name=b('track:'+i,span(title,'cut'),'t-name',t.name+' · 轨道属性');
  const src=b('src:'+i,span(html(compactSource(t)),'cut')+icon('chevron-down',12),'source '+(t.missing?'warning':''),t.name+' · '+compactSource(t));
  const fx=b('fx:'+i,'FX'+span(t.fx.length,'fx-n mono'),'fx-link '+(t.fx.some(f=>f.on)?'has':''),t.name+' · 处理链');
  const dot=ib('more:'+i,'ellipsis',t.name+' · 更多轨道选项','',15);
  const nameplate=`<div class="nameplate"><span class="mono">${pad(i+1)}</span><span class="${t.missing?'warning':''}">${mark(t,16)}</span></div>`;
  return `<section class="head unit ${sel?'selected':''} ${h===42?'compact':''}" data-track="${i}" aria-label="${title}" style="--track:${t.color};height:${h}px">
    ${nameplate}
    <div class="h-main flex">${name}${readout(t,i)}<div class="switch-pair flex">${ms(t,i,'m')}${ms(t,i,'s')}</div>${dot}</div>
    ${h>42?`<div class="h-sub flex">${src}${slider(t,i)}${fx}</div>`:''}
    ${h>84?`<div class="h-detail flex">${b('precise:'+i+':pan','声像 '+span(panName(t.pan),'mono'),'pan','调节声像',`data-pan="${i}"`)}
    ${grow}${span(stateText(s,t),t.missing?'warning':'quiet')}${span('→ 主输出','quiet')}</div>`:''}
    ${meter(s,t,i)}
  </section>`;
};

// 在编曲缩略图和钢琴卷帘上用同一坐标系。只有示例声线，不执行音频分析。
const dec=x=>Math.round(x*100)/100;
function vocalPath(nn){
  const path=[];
  nn.forEach((n,k)=>{
    const x=n.start*10,w=n.wid*10,y=n.y*10+5;
    const prev=nn[k-1],next=nn[k+1];
    const joined=prev&&(n.start-prev.start-prev.wid)<1.1;
    const link=next&&(next.start-n.start-n.wid)<1.1;
    const end=x+w,delta=link?(next.y-n.y)*10:3.3;
    const vibrato=(w>123||k===nn.length-1);
    if(joined){
      const lastY=prev.y*10+5;
      path.push(`C${dec(x-1)} ${dec(lastY+(y-lastY)*.25)} ${dec(x+1.6)} ${dec(y+(lastY-y)*.08)} ${dec(x+w*.09)} ${dec(y-.72)}`);
    }else path.push(`M${dec(x)} ${dec(y+3.4)} q${dec(w*.04)} -3.2 ${dec(w*.09)} -3.8`);
    path.push(`C${dec(x+w*.15)} ${dec(y-1.8)} ${dec(x+w*.24)} ${dec(y+1.1)} ${dec(x+w*.34)} ${dec(y-.2)}`);
    const cnt=vibrato?6:3;
    for(let q=0;q<cnt;q++){
      const a=x+w*(.34+.55*q/cnt),len=.55*w/cnt;
      const offset=(vibrato?.36+q*.32:.72)*(q%2===0?1:-1);
      path.push(`Q${dec(a+len*.5)} ${dec(y+offset)} ${dec(a+len)} ${dec(y-.12)}`);
    }
    path.push(`Q${dec(end-w*.04)} ${dec(y-.6)} ${dec(end)} ${dec(y+delta*(link?.13:1))}`);
  });
  return path.join(' ');
}
function noteGraph(nn,voiced=true){
  const bars=nn.map(n=>`<rect x="${dec(n.start*10)}" width="${dec(n.wid*10)}" y="${n.y*10+.5}" height="9"/>`).join('');
  if(!voiced)return svg('0 0 1000 120',bars,'note-preview unvoiced');
  const path=vocalPath(nn);
  return svg('0 0 1000 120',`<path class="guide" d="M0 45H1000" stroke="currentColor" stroke-dasharray="2 5" stroke-width="1" fill="none" vector-effect="non-scaling-stroke"/><g class="steps">${bars}</g><path class="melody" d="${path}" vector-effect="non-scaling-stroke" fill="none" stroke="currentColor" stroke-linejoin="round" stroke-linecap="round"/>`,'note-preview sung');
}
function lyricLine(nn,phonetic=false,selection=-1){
  return `<span aria-hidden="true" class="cue${phonetic?' phones':''}">${nn.map((n,j)=>{
    const width=(nn[j+1]?.start??100)-n.start;
    const chosen=selection===j,txt=html(phonetic?vowels[n.word]||'·':n.word);
    return `<span class="${chosen?'word-target':''}" style="left:${dec(n.start)}%;width:${dec(width)}%;--hold:${dec(n.wid/width*100)}%"><i>${chosen?brackets(txt,11):txt}</i></span>`;
  }).join('')}</span>`;
}
// 瞬态只服务视觉辨识。没有声音，也不代表插件或音频文件的实际输出。
function peaks(t,p,stereo=false){
  const count=Math.max(96,Math.round(p.len*(stereo?270:88)));
  const seed=Array.from(p.src).reduce((n,c)=>n+c.codePointAt(0),0)+p.start*7;
  const data=series(stereo?2:1,ch=>{
    const center=stereo?25+ch*50:50;
    const top=[],bottom=[];
    for(let j=0;j<count;j++){
      const u=j/(count-1),beat=u*p.len*4,r=spark(seed+ch*2,j);
      const decay=(offset,span,speed)=>Math.exp(-(((beat+offset)%span)*speed));
      const kick=decay(.008,2,5.5)*.88;
      const snare=decay(1.01,2,9.7)*(.57+r*.5);
      const hats=decay(.018,.5,21)*(.51+spark(seed,Math.floor(beat*2))*.44);
      const noise=.045+.028*Math.sin(beat*2.27)+.021*Math.sin(beat*7.5)+.14*r;
      const amp=t.name==='底鼓'?kick+.018*r:t.name==='军鼓'?snare+.025*r:t.name==='踩镲'?hats+.02*r:
        /room/i.test(p.src)?noise*(.73+.29*Math.sin(beat*.45+seed))+.021:
        /drums/i.test(p.src)?noise*.72+.11*r+kick*.7+snare*.65+hats*.34:
        .08+(.08+.67*r)*(.64+.36*Math.sin(beat*.75+seed));
      const h=Math.min(amp,1)*(stereo?23:47);
      const x=dec(u*1000);
      top.push(x+','+dec(center-h*(.76+r*.24)));
      bottom.push(x+','+dec(center+h*(.7+spark(seed+15+ch,j)*.3)));
    }
    return `<polygon points="${top.concat(bottom.reverse()).join(' ')}" fill="currentColor"/>`;
  });
  return svg('0 0 1000 100',data,'wave');
}
audioEditor=(s,p)=>isBase()?base.audioEditor(s,p):base.audioEditor(s,p)
  .replace(/<svg class="wave".*?<\/svg>/,peaks(s.tracks[s.target[0]],p,true));
function chordSheet(p){
  const count=Math.max(1,Math.ceil(p.len/2)),dx=1000/count;
  return svg('0 0 1000 100',series(count,j=>series(3,i=>{
    const length=dx*(.92+.055*spark(j,i)),y=14+i*26+[4,-6,1,-1][j%4];
    return `<rect x="${j*dx+2}" y="${y}" height="5" width="${dec(length)}" opacity="${1-.14*i}"/>`;
  })),'note-preview');
}
clipBox=(s,t,i,p,k)=>{
  if(isBase())return base.clipBox(s,t,i,p,k);
  const kind=p.kind,sung=kind==='v',words=sung?(p.words||'还没有音符'):kind==='i'?(p.frozen?'已冻结':p.src):'';
  const sel=s.selection[0]===i&&s.selection[1]===k;
  const editing=s.tab==='edit'&&s.target[0]===i&&s.target[1]===k;
  const color=t.kind==='x'?pigmentsFor(s)[{v:0,i:3,a:5}[kind]]:t.color;
  const nn=sung?sequence(p,t):[];
  const showText=sung&&nn.length&&s.row>42;
  const data=kind==='a'?peaks(t,p):sung?noteGraph(nn,!!p.src&&!t.missing):t.src==='LABS'?chordSheet(p):previewNotes(s,p,t,i);
  const title=span(html(p.title),'cut title-text');
  const labelText=t.name+' · '+p.title+(words?' · '+words:'')+(editing?'，正在编辑':'')+'，双击编辑';
  return `<button type="button" class="clip ${kind} ${s.ref?'layered':''} ${sel?'selected':''} ${editing?'editing':''} ${p.frozen?'frozen':''}"
    style="--x:${p.start-1};--len:${p.len};--clip:${color}" data-part="${i}:${k}" draggable="false" ${label(labelText)}>
    <span class="clip-title">${t.kind==='x'?icon(kinds[kind][1],12):''}${editing&&(!showText||s.note<0)?brackets(title,13):title}${!showText&&words&&(!nn.length||!sung)?span(html(words),'words cut'):''}</span>
    <span class="content">${data}</span>
    ${showText?lyricLine(nn,false,editing?s.note:-1)+(s.row>84?lyricLine(nn,true):''):''}
  </button>`;
};
// 只为「雨后的房间」示例的原始 り 设置字音提前量。其余音符不虚构测量值。
function timingExample(s,p){
  return p.start===9&&p.len===4&&p.words==='あめあがりのそら'&&p.src==='澪 · Mio'&&s.note===4&&!s.tracks[s.target[0]].missing?
    {ms:-38}:null;
}
notes=(s,p,v,nn)=>{
  if(isBase()||!v)return base.notes(s,p,v,nn);
  const before=base.notes(s,p,v,nn).split('<svg')[0];
  if(!nn.length||!p.src||s.tracks[s.target[0]].missing)return before;
  const shape=`d="${vocalPath(nn)}" fill="none" stroke-linecap="round" stroke-linejoin="round" vector-effect="non-scaling-stroke"`;
  const pitch=svg('0 0 1000 120',`<path class="pitch-back" ${shape}/><path class="pitch-ink" ${shape}/>`,'pitch');
  return before+pitch;
};
roll=(s,p,v)=>{
  const res=base.roll(s,p,v);
  if(isBase()||!v)return res;
  const nn=sequence(p,s.tracks[s.target[0]]);
  const timing=timingExample(s,p);
  const sy=nn.map(({start,wid,k,word},j)=>{
    const active=s.note===k,offset=active&&timing?100*timing.ms/(p.len*240000/92):0;
    const next=(nn[j+1]?.start??100)+(j+1===s.note&&timing?100*timing.ms/(p.len*240000/92):0);
    return `<span class="phon ${active?'now':''}" style="left:${start+offset}%;width:${next-start-offset}%">${offset?`<i class="pre-onset" style="width:${-100*offset/(next-start-offset)}%"></i>`:''}<b>${html(vowels[word]||'·')}</b>${offset?'<small>−38 ms</small>':''}</span>`;
  }).join('');
  return res.replace(/<div class="phonemes">.*?<\/div>/,`<div class="phonemes">${sy}</div>`);
};
// 曲线取样固定在所选音符中点，移动播放针不改变用户正在检查的数值。
const samples={
  '张力':[-3,5,1,8,-4,2,7,-2],
  '动态':[7,2,-1,6,2,4,8,1],
  '音高':[0,-1,2,-3,3,0,1,-1],
  '性别':[-2,-3,1,1,-2,-1,2,-2],
  '气声':[8,5,1,3,-2,5,2,6]
};
const sample=(key,n)=>samples[key]?.[(n+8)%8]??0;
function equation(s,n){
  const mod=sample('张力',s.note);
  return s.note<0?span('多音选择','quiet'):`音符 <b>${plus(n)}</b>　曲线 <b>${plus(mod)}</b>　合计 <b>${plus(fit(n+mod,-100,100))}</b>`;
}
lane=(s,p,v,nn)=>{
  const body=base.lane(s,p,v,nn);
  if(isBase()||!v||!nn.length)return body;
  const dots=nn.map(({start,wid,k})=>({x:dec(10*(start+wid*.5)),y:50-sample(s.curve,k)*4.25}));
  const pts=[{x:0,y:55},...dots,{x:1000,y:56}];
  let line='M0 55';
  for(let i=1;i<pts.length;i++){
    const a=pts[i-1],b=pts[i],m=dec((a.x+b.x)*.5);
    line+=` C${m} ${a.y} ${m} ${b.y} ${b.x} ${b.y}`;
  }
  const pick=dots[s.note],mark=pick?`<span class="read-point ${pick.x<80?'flip':''}" style="left:${pick.x/10}%;top:${pick.y}%" title="示意值，取自当前音符中点"><b>${plus(sample(s.curve,s.note))}</b></span>`:'';
  const graph=svg('0 0 1000 100',`<path d="${line}" stroke="currentColor" stroke-width="1.7" fill="none" vector-effect="non-scaling-stroke"/>`,'curve');
  return body.replace(/<svg class="curve".*?<\/svg>/,graph+mark+'<span class="axis-zero">0</span>');
};

vocalAttrs=(s,i,t,p)=>{
  const content=base.vocalAttrs(s,i,t,p);
  if(isBase())return content;
  const n=sequence(p,t)[s.note],timing=timingExample(s,p);
  const pitchName=['B4','A♯4','A4','G♯4','G4','F♯4','F4','E4','D♯4','D4','C♯4','C4'];
  const glyph=html(n?n.word:'整段');
  const detail=n?span(html(vowels[n.word]||'·')+'　'+pitchName[n.y],'mono syllable-detail'):span(p.words.length+' 音','small');
  const head=`<div class="object-head vocal-label" style="--track:${t.color}">
    <div class="micro flex"><span class="track-idx mono">${pad(i+1)}</span><span class="cut">${html(t.name)}　/　${html(p.title)}</span></div>
    <h2 class="flex">${brackets(glyph,22)}${detail}${grow}${timing?'<span class="onset" title="示例首音素相对音符起点的提前量">首音素 <b class="mono">−38 ms</b></span>':''}</h2>
    <div class="small quiet cut">${html(p.src)}　·　${engine(p.src)}</div>
  </div>`;
  const attr=p.attrs?.[s.note]||p.attrs?.[-1]||{};
  return head+content.slice(content.indexOf('<section'))
    .replace('张力 · 当前音符','张力')
    .replace(/<span class="small mono total">[^<]*<\/span>/,`<span class="small total">${equation(s,attr[0]??12)}</span>`)
    .replace('合计随下方张力曲线变化。','曲线取当前音符中点的值。');
};
dock=s=>{
  const out=base.dock(s);
  if(isBase()||s.tab!=='edit')return out;
  return out.replace('class="crumb">','class="crumb">'+span(pad(s.target[0]+1),'track-idx mono'));
};
strip=(s,t,i)=>{
  const out=base.strip(s,t,i);
  return isBase()?out:out.replace('class="quiet micro mono"','class="track-idx mono"');
};
home=s=>{
  if(isBase())return base.home(s);
  const lead=s.tracks.find(t=>t.kind==='v'),p=lead?.cl.find(p=>p.words);
  const trace=p&&p.src&&!lead.missing?noteGraph(sequence(p,lead)):'';
  return base.home(s).replace('<span class="cover-base">',`<span class="cover-line">${trace}</span><span class="cover-base">`);
};

// 默认按完整轨道分配上下栏。手动拖动后尊重用户尺寸。
sync=(s=state,ui=$('.ui'))=>{
  base.sync(s,ui);
  if(isBase()||!ui||s.size||s.full||!s.tab||s.page!=='project')return;
  const area=$('.slot-main',ui).clientHeight,split=$('.separator.h',ui)?.offsetHeight||0;
  const max=Math.floor((area-52-split-(s.tab==='mix'?330:354))/s.row);
  if(max<1){ui.style.removeProperty('--lower');return}
  const visible=fit(Math.round((area*(s.tab==='mix'?.46:.45)-52)/s.row),1,Math.min(max,s.tracks.length));
  ui.style.setProperty('--lower',(area-split-52-visible*s.row)+'px');
};
const variants=[
  ['A','voice','声迹','从编曲看见一句歌','上下两处都能认出和声 L 的副歌 A。括号指向正在编辑的内容。'],
  ['B','voice','控台','对齐通道，分出读数','从轨号、音量到片段标题依次扫过去，琥珀色读数留给走带和电平操作。'],
  ['C','voice','谱纸','给拍点和歌词留白','不同音高用蓝色谱线连接，红色播放针独立于轨色。'],
  ['O','voice','原稿','上一版通道优先','同一工程、同一个字。观察第一次抬眼时，能否从整排片段里找到和声 L。'],
  ['A','arrange','声迹','八轨编曲','歌声有字和连续音高，乐器显示音符，音频显示波形。'],
  ['B','arrange','控台','八轨编曲','观察标题色带与深色内容的对比，片段多时色带的存在感最强。'],
  ['C','arrange','谱纸','八轨编曲','大块着色退去后，片段边界主要靠起点和上沿。'],
  ['A','mix','声迹','混音与处理链','找主唱的推子和右侧第一项均衡器，轨号和轨色不变。'],
  ['B','mix','控台','混音与处理链','对照八个通道的刻度、读数和主输出，检查低亮度下的读数。'],
  ['C','mix','谱纸','混音与处理链','保持与编曲区同样的细线、字重和轨号。'],
  ['A','many','声迹','二十轨工程','轨高缩到 42 px 时，优先保留标题、旋律和电平。两条轨道正在独奏。'],
  ['A','voice','声迹','浅色外观','同一套字音标记换到浅色环境，播放针、选中和参照仍可分辨。',true],
  ['A','home','声迹','从封面进入工程','示例封面使用工程首字，沿下沿放置主唱第一句的音符轮廓。']
];
function comparison(){
  const el=document.createElement('section');
  el.className='sheet proof-sheet compare-sheet';
  const studies=[
    ['声迹','整句反白，括号定位到字。'],
    ['控台','读数集中在深色表窗。'],
    ['谱纸','留出纸面，沿着细线读词。']
  ];
  el.innerHTML=`<div class="proof-top">${sign('mark',51)}<h1>UTvTU</h1><span>同一句和声，三种视觉方向</span>${grow}<p>和声 L　·　副歌 A　·　第 5 个音「り」</p></div>
  <div class="triptych">${studies.map(([name,desc],j)=>{
    mode=styles[j];
    const s=paint(scene('voice')),t=s.tracks[1],p=target(s);
    const temp=document.createElement('template');temp.innerHTML=chrome(s);
    const transport=temp.content.querySelector('.transport-keys').outerHTML+line+temp.content.querySelector('.time').outerHTML;
    const tracks=[0,1,5].map(i=>{
      const t=s.tracks[i],k=t.cl.findIndex(c=>c.start===9);
      return `<div class="row lane ${i===1?'active':''}">${head(s,t,i)}<div class="song">${clipBox(s,t,i,t.cl[k],k)}</div></div>`;
    }).join('');
    const keys=roll(s,p,true).split('<div class="lyric-ribbon')[0];
    return `<article>
      <div class="caption"><b>${mode[0]}</b><h2>${name}</h2><span>${desc}</span></div>
      <div class="ui art ${mode[2]} slice ${s.light?'light':''}">
        <div class="transport bar">${transport}</div>
        <div class="sample-lanes">${tracks}</div>
        <div class="voice" style="--track:${t.color}">${keys}</div>
        <div class="console"><div class="strips">${[0,1,3,5].map(i=>strip(s,s.tracks[i],i)).join('')}</div></div>
      </div>
      </article>`;
  }).join('')}</div>
  <div class="proof-foot">UTvTU NEXT　/　工作区局部对照　　${grow}<span>依次查看走带、轨头与片段、歌声编辑、混音通道</span>${grow}<b>01 / ${variants.length+2}</b></div>`;
  root.append(el);
}

function referenceBoard(){
  const page=document.createElement('section'),total=variants.length+2;
  page.className='sheet proof-sheet day study-board';
  page.innerHTML=`<div class="proof-top">${sign('mark',47)}<h1>七个专业音频界面实例</h1>${grow}<p>点击左栏链接查看厂商公开的资料与图片。</p></div>
   <div class="studies">
    <div class="study-cols"><b>参考产品</b><b>值得观察的细节</b><b>UTvTU 的取舍</b></div>
    ${studies.map((s,i)=>`<article class="study-cols">
      <div><h2>${s.brand}</h2><a href="${html(s.source)}">官方资料 ↗</a><a href="${html(s.image)}">原图 ↗</a></div>
      <p>${html(s.observation)}</p><p>${html(s.choice)}</p>
    </article>`).join('')}
   </div>
   <div class="proof-foot">UTvTU NEXT　/　设计参考 ${grow}<span>厂商示例用于界面研究。UTvTU 稿件中的颜色、布局与读数为独立设计。</span>${grow}<b>${total} / ${total}</b></div>`;
  root.append(page);
}
function artBoards(){
  document.body.classList.add('print','proof');
  comparison();
  variants.forEach(([id,name,title,topic,tip,light],i)=>{
    mode=styles.find(x=>x[0]===id);
    const s=scene(name,light??day[id]);
    if(name==='voice')s.size=isBase()?489:513;
    if(name==='mix')s.size=429;
    const el=document.createElement('section');
    el.className='sheet proof-sheet '+(s.light?'day':'night')+' '+mode[2]+'-sheet';
    el.innerHTML=`<div class="proof-top"><b>${id==='O'?'00':id}</b><h1>${title}</h1><span>${topic}</span>${grow}<p>${tip}</p></div>
    ${panel(s)}<div class="proof-foot">${sign('mark',27)} UTvTU NEXT　/　视觉方向研究 ${grow} <span>同一示例工程 　 雨后的房间.utv　·　无声概念稿</span> ${grow}<b>${pad(i+2)} / ${variants.length+2}</b></div>`;
    root.append(el);sync(s,$('.ui',el));
  });
}
function choose(code){
  const next=styles.find(x=>x[0]===code);
  if(!next||next===mode)return;
  day[mode[0]]=state.light;
  mode=next;state.light=day[code];
  show();
}
// 参考册嵌入与交互稿同源的局部，始终离线、仅供观察。
function sampleFrame(key){
  const s=scene(({console:'mix',routing:'mix',rows:'many',data:'arrange'})[key]||'voice');
  if(['pitch','layers','curve','console'].includes(key))s.full=true;
  if(['rows','data','layers','console'].includes(key))s.hide=true;
  if(key==='pitch')s.ref=false;
  if(key==='routing'){s.selection=[1,-1];s.size=425}
  if(key==='split')s.size=460;
  if(key==='data')s.row=84;
  root.inert=true;
  document.body.classList.add('sample-page');
  root.innerHTML=panel(s);
  const ui=$('.ui');
  const height=['data','routing','split'].includes(key)?824:562;
  const width=key==='layers'?976:key==='rows'?1120:1180;
  const adjust=()=>{
    root.style.width=width+'px';root.style.height=height+'px';
    root.style.transform=`translate(-50%,-50%) scale(${Math.min(innerWidth/width,innerHeight/height)})`;
    sync(s,ui);
  };
  adjust();window.addEventListener('resize',adjust);
}
function mount(){
  document.title='UTvTU NEXT · 工作区视觉对照';
  if(query.has('proof')){
    const sources=document.createElement('script');
    sources.src='visual/sources.js';
    sources.onload=()=>{artBoards();referenceBoard()};
    document.head.append(sources);
    return;
  }
  if(query.has('sample')){sampleFrame(query.get('sample'));return}
  root.addEventListener('click',e=>{
    const style=e.target.closest('[data-style]');
    if(style){e.stopPropagation();choose(style.dataset.style)}
  },true);
  window.addEventListener('keydown',e=>{
    if(e.ctrlKey||e.metaKey||e.altKey||e.shiftKey||e.isComposing||e.target.matches('select,input,textarea,[contenteditable=true]'))return;
    if(!['1','2','3','0'].includes(e.key))return;
    e.preventDefault();e.stopImmediatePropagation();
    choose({'1':'A','2':'B','3':'C','0':'O'}[e.key]);
  },true);
  hookEvents();
  root.addEventListener('input',e=>{
    if(!isBase()&&e.target.matches('[data-attr="0"]')&&$('.total'))$('.total').innerHTML=equation(state,e.target.valueAsNumber);
  });
  state.light=query.has('light')||day[mode[0]];
  cutTo(examples.includes(query.get('scene'))?query.get('scene'):'voice');
}
if(document.readyState==='complete')mount();
else window.addEventListener('load',mount,{once:true});
})();

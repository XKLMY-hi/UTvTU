// 精修与原稿共用工程状态。切换只改变绘制，不重新载入示例。
(()=>{
'use strict';
const original={panel,chrome,head,pencilName,wave,sequence,notes,previewNotes,contourPath,clipBox,roll,vocalAttrs,strip,meter,seek,sync,tensionReadout,automationPlot};
let refined=query.get('finish')!=='0';
const dec=x=>+x.toFixed(2);
const modes=['原稿','精修'];
preview=s=>`<div class="preview proofbar">
  <div class="grades flex" role="group" aria-label="对照外观">${series(2,i=>
    `<button type="button" data-grade="${i}" aria-pressed="${refined===!!i}" title="按 ${i} 切换"><kbd>${i}</kbd>${modes[i]}</button>`)}</div>
  ${line}${sel('scene',Object.entries(views),s.name,'切换示例场景，恢复该场景初始状态')}
  ${sel('layout',[['channel','通道优先'],['source','声源优先']],s.mode,'比较轨头布局','proof-layout')}
  ${b('reset',icon('rotate-ccw',13)+'重置','quiet','重置当前示例')}
  ${grow}${span('无声交互稿　·　电平为示意','quiet tips')}
  <a href="visual/index.html?visual=A" target="_top" class="prior">前期探索 ↗</a>
  ${line}${b('theme',icon('palette',14)+(s.light?'暗色':'浅色'),'raised','切换外观')}
  ${ib('help','circle-check','可试操作与评审范围','',15)}</div>`;
panel=s=>{
  const ui=original.panel(s);
  return refined?ui.replace('class="ui ','class="ui fine '):ui;
};
// 仅在自动分屏时按整轨分配上栏。用户拖动分隔条后完全沿用设定值。
sync=(s=state,ui=$('.ui'))=>{
  original.sync(s,ui);
  if(!refined||!ui||!s.tab||s.size||s.full)return;
  const split=$('.separator.h',ui);
  if(!split)return;
  const room=$('.workspace',ui).clientHeight-split.offsetHeight;
  const ruler=$('.ruler-row',ui).offsetHeight;
  const fraction=s.tab==='mix' ? .42 : .45;
  const count=Math.min(s.tracks.length,Math.floor((room*fraction-ruler)/s.row));
  if(count>=1)ui.style.setProperty('--lower',(room-ruler-count*s.row)+'px');
};
function choose(n){
  if(refined===!!n)return;
  refined=!!n;
  show();
}
function compareOnPage(){
  root.addEventListener('click',e=>{
    const grade=e.target.closest('[data-grade]');
    if(!grade)return;
    choose(+grade.dataset.grade);
    if(e.detail===0)$('[data-grade="'+Number(refined)+'"]')?.focus({preventScroll:true});
  });
  document.addEventListener('keydown',e=>{
    if(e.isComposing||e.ctrlKey||e.altKey||e.metaKey||e.shiftKey||state.modal||
      e.target.closest('input,textarea,select,[contenteditable=true]'))return;
    if(e.key==='0'||e.key==='1'){e.preventDefault();choose(+e.key)}
  });
}

// 钢琴窗和编曲缩略图从同一组音符派生。曲线只表达示意音高，不生成声音。
function sungLine(nn){
  let d='';
  for(const {start,wid,y,k} of nn){
    const x=start*10,w=wid*10,cy=y*10+5;
    const point=(x,y)=>dec(x)+' '+dec(y);
    const prev=nn[k-1],py=prev?prev.y*10+5:cy+4;
    const a=Math.min(13,w*.19),end=x+w-Math.min(7,w*.09);
    const join=prev&&x-10*(prev.start+prev.wid)<24;
    const lift=(k%3===0?-1.62:.95);
    d+=join?` C${point(x-3,py)} ${point(x+1,cy-lift)} ${point(x+a,cy+lift)}`:
      ` M${point(x,cy+4)} Q${point(x+a*.42,cy-2.4)} ${point(x+a,cy+lift)}`;
    const span=end-x-a,n=Math.max(4,Math.ceil(span/3.6));
    for(let j=1;j<=n;j++){
      const u=j/n;
      const drift=lift*(1-u)+.62*Math.sin(u*5.8+k*1.74)*Math.sin(Math.PI*u);
      const depth=fit((w-75)/45,0,1)*(k%3===1 ? .75 : 1.95);
      const vibrato=Math.max(0,u-.23)*depth*Math.sin(span*u*.32+.8*k);
      d+=' L'+point(x+a+u*span,cy+drift+vibrato);
    }
    if(k===nn.length-1)d+=' Q'+point(end+2,cy)+' '+point(x+w,cy+2.8);
  }
  return d;
}
contourPath=nn=>refined?sungLine(nn):original.contourPath(nn);
function vocalPreview(nn,p,t,selected){
  const guide=nn.map(({start,wid,y})=>
    `<rect x="${dec(start*10)}" y="${y*10+1}" width="${dec(wid*10)}" height="8"/>`).join('');
  const path=t.missing||!p.src?'':`<path d="${sungLine(nn)}" class="intonation" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round" stroke-linecap="round" vector-effect="non-scaling-stroke"/>`;
  const n=nn[selected];
  const active=n?`<rect x="${dec(n.start*10)}" y="0" width="${dec(n.wid*10)}" height="120" fill="white" opacity=".26"/>
    <rect x="${dec(n.start*10)}" y="${n.y*10-1}" width="${dec(n.wid*10)}" height="12" opacity=".29"/>`:'';
  return svg('0 0 1000 120',`${active}<g opacity="${path ? .28 : .8}">${guide}</g>${path}`,'note-preview');
}
// 保留原稿的乐器草稿索引。总览和卷帘仅用一份时间、音高和音长。
sequence=(p,t,v=true,draft=null)=>{
  const data=original.sequence(p,t,v,draft);
  if(!refined||v)return data;
  const bass=p.patch==='Round Bass',strings=p.patch==='Strings';
  const lens=bass?[3,1,1,2,2,1,1,1,3,1,2,2]:strings?[4,4,3,1,4,4,4,4,4,4,3,1]:[2,1,1,2,1,1,2,1,1,2,1,1];
  const full=lens.reduce((a,b)=>a+b);
  let time=0;
  return data.map(n=>{
    const {k,y}=n;
    const start=100*time/full;
    time+=lens[k];
    const length=100*lens[k]/full;
    const fill=bass ? .52+.34*spark(p.start,k) : strings ? .98 : .79+.17*spark(k,p.start);
    const wid=length*fill;
    const root=bass?y-[0,3,1,4,0,2,1,3,0,2,1,4][k]:y;
    const chord=bass?[root]:strings?[y,y-2,y-4,y-7]:[y,y-3,y-5];
    return {...n,start,wid,y:root,rows:chord.filter(r=>r>=0)};
  });
};
function midiPreview(nn){
  const marks=nn.map(({start,wid,rows})=>rows.map((y,r)=>
    `<rect x="${dec(start*10)}" y="${dec((y+.5)*100/12-2.45)}" width="${dec(wid*10)}" height="4.9" opacity="${dec(1-r*.1)}"/>`
  ).join('')).join('');
  return svg('0 0 1000 100',marks,'note-preview');
}
notes=(s,p,v,nn)=>{
  if(!refined||v)return original.notes(s,p,v,nn);
  return nn.map(({start,wid,rows,k})=>rows.map(y=>
    `<button class="n ${s.note===k?'marked':''}" style="left:${start}%;width:${wid}%;top:${y*100/12}%" ${doIt('note:'+k,'音符 '+(k+1)+' · '+pitchName(y))}></button>`
  ).join('')).join('');
};
const pitchName=y=>['B','A♯','A','G♯','G','F♯','F','E','D♯','D','C♯','C'][y]+'4';
clipBox=(s,t,i,p,k)=>{
  const box=original.clipBox(s,t,i,p,k);
  if(!refined||s.tab!=='edit'||target(s)!==p||p.kind!=='v'||s.note<0)return box;
  const lyrics=Array.from(p.words,(letter,j)=>j===s.note?'<em>'+html(letter)+'</em>':html(letter)).join('');
  return box.replace(span(html(p.words),'words cut'),()=>span(lyrics,'words cut'));
};
roll=(s,p,v)=>{
  const piano=original.roll(s,p,v);
  if(!refined||!v)return piano;
  const n=sequence(p,s.tracks[s.target[0]])[s.note];
  return n?piano.replace('class="keyroll ','class="keyroll with-selection ')
    .replace('style="--bars:',`style="--onset:${n.start}%;--duration:${n.wid}%;--bars:`)
    :piano;
};
vocalAttrs=(s,i,t,p)=>{
  const inspector=original.vocalAttrs(s,i,t,p);
  if(!refined||s.note<0)return inspector;
  const n=sequence(p,t)[s.note];
  if(!n)return inspector;
  const ticks=Math.round(n.wid*p.len*1920/100);
  return inspector.replace('所选 1 音',`${pitchName(n.y)}　·　${ticks} ticks`);
};
previewNotes=(s,p,t,i)=>{
  if(!refined)return original.previewNotes(s,p,t,i);
  const voice=p.kind==='v';
  const nn=sequence(p,t,voice,s.target[0]===i&&target(s)===p?s.draft:null);
  return voice?vocalPreview(nn,p,t,s.tab==='edit'&&target(s)===p?s.note:-1):midiPreview(nn);
};

// 参数样例在音符中心采样，同一数值用于曲线与右侧张力合计。
const curves={
  张力:[-18,31,12,23,-4,-19,35,-12],
  动态:[-29,15,20,42,18,12,-8,-35],
  气声:[40,18,-5,-20,-8,4,28,45],
  性别:[2,2,-4,-8,-2,4,8,4],
  音高:[-8,10,6,2,-13,12,7,-9]
};
const pointValue=(curve,k)=>curves[curve][k%curves[curve].length];
tensionReadout=(s,v)=>{
  if(!refined)return original.tensionReadout(s,v);
  if(s.note<0)return '逐音计算';
  const d=pointValue('张力',s.note);
  return plus(v)+(d<0?' − ':' + ')+Math.abs(d)+' = '+plus(fit(v+d,-100,100));
};
automationPlot=(s,nn)=>{
  if(!refined||!nn.length)return original.automationPlot(s,nn);
  const dots=nn.map(n=>[dec((n.start+n.wid/2)*10),dec(50-pointValue(s.curve,n.k)/2)]);
  const pts=[[0,54],...dots,[1000,55]];
  let path='M0 54';
  for(let i=1;i<pts.length;i++){
    const [x,y]=pts[i],[px,py]=pts[i-1],dx=dec((x-px)*.42);
    path+=` C${dec(px+dx)} ${py} ${dec(x-dx)} ${y} ${x} ${y}`;
  }
  const shade=`<path d="${path} L1000 50 H0 Z" fill="currentColor" opacity=".14"/>`;
  const stroke=`<path d="${path}" stroke="currentColor" stroke-width="1.5" fill="none" vector-effect="non-scaling-stroke"/>`;
  return svg('0 0 1000 100',shade+stroke,'curve')+dots.map(([x,y],k)=>
    `<i aria-hidden="true" class="parameter-knot ${k===s.note?'current':''}" style="left:${x/10}%;top:${y}%"></i>`
  ).join('');
};

// 仅存储少量可复用的无声示意波形。总览与双声道详图取同一时间包络。
const peakCache=new Map();
function envelope(p,beat,seed){
  const decay=(span,offset,rate)=>Math.exp(-((beat+offset)%span)*rate);
  const twos=Math.floor(beat/2),portion=beat%4;
  const kick=decay(2,0,5.8)*(.77+.18*spark(seed,twos));
  const snare=decay(2,1,7.8)*(.69+.21*spark(seed+1,twos));
  const hats=decay(.5,0,14)*(.37+.39*spark(seed,Math.floor(beat*2)));
  if(/kick/i.test(p.src))return kick+.02;
  if(/snare/i.test(p.src))return snare+.035;
  if(/hats/i.test(p.src))return hats+.016;
  if(/drums/i.test(p.src)){
    const extra=portion>=2.5&&twos%4===3?decay(.25,0,14)*.44:
      portion>=3.5&&twos%4===1?decay(.5,0,8)*.33:0;
    return .065+kick*.9+snare*.98+hats*.39+extra;
  }
  const noise=.52+.135*Math.sin(beat*.95+seed)+.12*Math.cos(beat*.44)+.078*Math.sin(beat*3.83);
  if(/room/i.test(p.src))return (.11+noise*.53)*(.78+.22*Math.cos(beat*.21));
  return .06+decay(1.5,0,1.72)*noise;
}
wave=(seed,dense,stereo,p)=>{
  if(!refined||!p)return original.wave(seed,dense,stereo);
  const key=JSON.stringify([p.src,p.start,p.len,stereo]);
  if(peakCache.has(key))return peakCache.get(key);
  const count=Math.max(128,p.len*(stereo?304:128));
  const salt=p.start*5+Array.from(p.src).reduce((sum,x)=>sum+x.codePointAt(0),0);
  const data=series(stereo?2:1,ch=>{
    const center=stereo?25+50*ch:50;
    const hi=[],lo=[];
    for(let j=0;j<count;j++){
      const f=j/count,beat=f*4*p.len,r=spark(salt+ch*7,j);
      const peak=envelope(p,beat,salt)*(.59+.54*r);
      const a=Math.min(.997,peak+.046*spark(salt*2,j))*(stereo?23:48);
      const x=dec(f*1000);
      hi.push(x+','+dec(center-a*(.66+.34*spark(salt+2,j))));
      lo.push(x+','+dec(center+a*(.67+.33*spark(salt+3+ch,j))));
    }
    return `<polygon points="${hi.concat(lo.reverse()).join(' ')}" fill="currentColor"/>`;
  });
  const graphic=svg('0 0 1000 100',data,'wave');
  if(peakCache.size>=36)peakCache.delete(peakCache.keys().next().value);
  peakCache.set(key,graphic);
  return graphic;
};

// 读数与轨道静音、独奏、声像、增益和片段位置同步。无输入时不显示虚假信号。
const gain=f=>f<=-24?0:10**((f<-16?2*f+16:f)/20);
const peakDb=a=>a>0?20*Math.log10(a):-Infinity;
const level=a=>fit(100+peakDb(a)*100/48,0,100);
function levels(s){
  const buses=[[0,0]];
  for(const t of s.tracks){
    const p=t.cl.find(c=>s.cursor>=c.start&&s.cursor<c.start+c.len);
    const silent=!s.playing||!p||muted(s,t)||t.missing||!p.src||p.kind==='v'&&!p.words;
    if(silent){buses.push([0,0]);continue}
    const beat=(s.cursor-p.start)*4;
    const phase=beat*13+p.seed*2.7;
    const env=p.kind==='a'?envelope(p,beat,p.start*5):
      p.kind==='i' ? .36+.3*Math.exp(-3.4*(beat%1)):.43+.21*Math.sin(phase*.51)+.09*Math.cos(phase*.86);
    const amp=env*gain(t.vol),pan=t.pan*.01;
    const pair=[0,1].map(ch=>{
      const side=ch?pan:-pan;
      const relative=Math.sqrt(1+side);
      const x=amp*relative*(.9+.1*Math.sin(phase+ch*1.3));
      buses[0][ch]+=x*x;
      return x;
    });
    buses.push(pair);
  }
  buses[0]=buses[0].map(x=>s.master.m?0:Math.sqrt(x)*gain(s.master.vol));
  return buses;
}
function paintMeters(s,ui){
  if(!ui)return;
  const buses=levels(s),peak=peakDb(Math.max(...buses[0]));
  for(const meter of ui.querySelectorAll('[data-peak]')){
    const pair=buses[+meter.dataset.peak+1];
    for(let c=0;c<meter.children.length;c++){
      const bar=meter.children[c],value=dec(level(pair[c]));
      bar.style.setProperty('--p',value+'%');
      bar.classList.toggle('over',pair[c]>=1);
    }
  }
  for(const read of ui.querySelectorAll('.bus-peak')){
    read.textContent=Number.isFinite(peak)&&peak>=-48?plus(peak.toFixed(1)):'−∞';
    read.classList.toggle('over',peak>=0);
  }
}
meter=(s,t,i,n=2)=>refined?
  `<div class="meter" data-peak="${i}" aria-label="示意电平" role="img">${series(n,()=>'<i style="--p:0%"></i>')}</div>`:
  original.meter(s,t,i,n);
seek=v=>{
  original.seek(v);
  if(refined)paintMeters(state,$('.ui'));
};
function output(s){
  return `<div class="output" title="主输出 · 无声电平示意">
    <div class="bus-scale mono"><span>−48</span><span>−36</span><span>−24</span><span>−12</span><span>0</span></div>
    ${meter(s,s.master,-1)}<span class="bus-peak mono">−∞</span><span class="unit">dBFS</span></div>`;
}
chrome=s=>{
  const bar=original.chrome(s);
  if(!refined)return bar;
  return bar.replace(/<button [^>]*data-do="undo"[^>]*>/,m=>output(s)+line+m);
};
strip=(s,t,i)=>{
  const channel=original.strip(s,t,i);
  if(!refined)return channel;
  return channel.replace('−1.2 dBTP','<span class="bus-peak mono">−∞</span> dBFS');
};
head=(s,t,i,h)=>{
  const row=original.head(s,t,i,h);
  if(!refined)return row;
  const preset=t.kind==='i'&&t.src?html(t.src)+' · ':'';
  const marked=preset?row.replace('class="cut">'+preset,'class="cut">'+html(t.src)+'<span class="preset"> · ').replace(/(<span class="preset">[^<]*)<\/span>/,'$1</span></span>'):row;
  return marked.replace('>FX '+t.fx.length+'</button>','>FX<span class="mono">'+t.fx.length+'</span></button>');
};
pencilName=(s,i,t,p)=>{
  if(!refined||p||i<0)return original.pencilName(s,i,t,p);
  return `<div class="object-head track-object" style="--track:${t.color}">
    <div class="quiet micro flex">${mark(t,14)}${pad(i+1)}　${kinds[t.kind][0]}轨</div>
    <h2 class="cut">${html(t.name)}</h2></div>`;
};

function paintProof(){
  document.body.classList.add('print','proof-pages');
  for(const name of ['arrange','voice','mix','many','instrument','audio']){
    const s=scene(name,query.has('light'));
    // 固定一个播放瞬间，印刷稿不启动动画。
    if(name==='mix'){s.cursor=10.052;s.playing=true}
    root.insertAdjacentHTML('beforeend',panel(s));
    const ui=root.lastElementChild;
    sync(s,ui);
    paintMeters(s,ui);
  }
}
function mount(){
  if(query.has('proof'))return paintProof();
  compareOnPage();
  hookEvents();
  state.light=query.has('light');
  cutTo(Object.hasOwn(views,query.get('scene'))?query.get('scene'):'arrange');
}
if(document.readyState==='complete')mount();
else window.addEventListener('load',mount,{once:true});
})();

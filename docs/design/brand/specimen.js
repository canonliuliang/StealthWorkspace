(() => {
  'use strict';
  const root = document.getElementById('stealth-proof');
  const {logo,colors,type,ink,palette,contrast} = globalThis.StealthIdentity;
  const $ = selector => root.querySelector(selector);
  const all = selector => [...root.querySelectorAll(selector)];
  const state = {view:'brand',tone:matchMedia('(prefers-color-scheme: dark)').matches?'dark':'light',
    guides:false,mono:false,face:'pair',swatch:'cut'};
  const roles = {
    headline:'晨光落在湖面上', title:'水面无风，山色渐明。', subtitle:'湖畔札记 · Field Notes',
    lead:'早上 06:40，第一束光越过山脊。', reading:'我把相机收起来，在湖边多坐了一会儿。',
    body:'沿着 Lake Trail 向北走 2.8 km，便能看到木屋。',
    note:'山湖清晨 · 2026 年 12 月 19 日', numbers:'01  08  24    09:41    1,280.50'
  };
  const names = {plate:'石墨',cut:'青玉',word:'墨绿',mist:'薄荷雾',inverse:'月白',pine:'松影'};
  const css = (name,value) => root.style.setProperty('--'+name,value);
  Object.keys(palette).forEach(key=>css(key,ink(key)));
  const pressed = (el,flag) => el.setAttribute('aria-pressed',String(flag));
  const sample = (bg,fg) => `background-color:${ink(bg)};color:${ink(fg)}`;
  function on(key) {
    if(contrast(key,'plate')>=4.5)return 'plate';
    return contrast(key,'white')>=4.5?'white':'G950';
  }
  function showLogo() {
    const dark=state.tone==='dark';
    const style=state.mono ? ['black','white'] : ['light','dark'];
    const guides = `<svg class="sp-construction" viewBox="-20 -20 240 100" aria-hidden="true">
      <g fill="none" stroke="currentColor" stroke-width=".45">
        <path opacity=".45" stroke-dasharray="1.6 1.6" d="M-20-20H220V80H-20ZM-20 0H220M-20 60H220M0-20V80M60-20V80M80-20V80M200-20V80M60 15.4H220M60 45H220"/>
        <path d="M0-5V0M60-5V0M80-5V0M200-5V0M0-3H200M-5 0H0M-5 60H0M-3 0V60"/>
      </g></svg>` + [50,90,160].map((x,i)=>`<span class="sp-dimension" style="left:${100*x/240}%">${[60,20,120][i]}</span>`).join('');
    $('#sp-main').innerHTML=logo(style[Number(dark)])+(state.guides?guides:'');
    $('#sp-inverse').innerHTML=logo(style[Number(!dark)]);
    pressed($('#sp-guides'),state.guides);
    pressed($('#sp-mono'),state.mono);
    $('#sp-measures').innerHTML = '<small>标准组合　200 × 60</small><small>四周净空　20</small><small>最小组合宽度　120 px</small>';
  }
  let nativeName='系统中文', hasNoto;
  function setFace(){
    if(hasNoto===false)state.face='native';
    $('#sp-face').value=state.face;
    const families = state.face==='noto'?['Noto Sans SC',...type.families.hans] : type.families.hans;
    css('cjk',families.map(f=>`"${f}"`).join(',')+',sans-serif');
    css('cjkDisplay',state.face==='pair'?'"Noto Sans SC",var(--cjk)':'var(--cjk)');
    const han=state.face==='pair'?'Noto Sans SC + '+nativeName:state.face==='noto'?'Noto Sans SC':nativeName;
    $('#sp-family').textContent=han+'　/　Segoe UI Variable　/　Cascadia Mono';
  }
  async function localFace(name) {
    try {await new FontFace('StealthCheck',`local("${name}")`).load();return true;} catch {return false;}
  }
  async function detect() {
    for(const name of type.families.hans.slice(0,3)) {
      if (await localFace(name)) {nativeName=name; break;}
    }
    $('#sp-face option[value=native]').textContent=nativeName;
    const available=hasNoto=await localFace('Noto Sans SC');
    const option=$('#sp-face option[value=noto]');
    option.disabled=!available;
    $('#sp-face option[value=pair]').disabled=!available;
    if(!available) {option.textContent='Noto Sans SC（本机不可用）';state.face='native';}
    setFace();
  }
  function compose() {
    const value=$('#sp-input').value.trim();
    $('#sp-headline').textContent=value||'留一方安静的空间。';
    const samples=$('#sp-rows');
    samples.replaceChildren();
    for(const [role,[label,size,line,weight,tracking]] of Object.entries(type.roles)) {
      const row=document.createElement('div');
      row.className='sp-sample';
      const family=role==='numbers'?'mono':size>=20?'display':'latin';
      row.innerHTML=`<small>${label}</small><p style="font:${weight} ${size}px/${line}px var(--${family}),var(--${size>=20?'cjkDisplay':'cjk'});--tracking:${tracking}em"></p><span>${size} / ${line}　${weight}</span>`;
      const text=row.querySelector('p');
      const phrase=role==='numbers'?roles[role]:(value||roles[role]);
      if (role==='numbers') text.style.whiteSpace='pre-wrap';
      for(const run of phrase.split(/([A-Za-z0-9][A-Za-z0-9, .:]*)/g)){
        if(/^[A-Za-z0-9]/.test(run)){
          const latin=document.createElement('bdi');
          latin.lang='en';
          latin.textContent=run;
          text.append(latin);
        }else text.append(run);
      }
      samples.append(row);
    }
  }
  function showColor() {
    const light=state.tone==='light';
    $('#sp-keys').innerHTML=(light?['plate','cut','word','mist']:['cut','plate','inverse','pine']).map(key =>
      `<button data-color="${key}" style="${sample(key,on(key))}"><strong>${names[key]}</strong><span>${ink(key)}</span></button>`).join('');
    $('#sp-ramps').innerHTML=[['J','青玉',colors.jade],['G','石墨',colors.graphite]].map(([code,label,ramp])=>
      `<div class="sp-rule"><h2>${label}</h2><small>${code==='J'?'Jade':'Graphite'}</small></div>
      <div class="sp-ramp">${ramp.map(([grade])=>{
        const key=code+grade;
        return `<button data-color="${key}" aria-label="${label} ${grade}，${ink(key)}"><i style="${sample(key,on(key))}"></i><span>${grade}</span></button>`;
      }).join('')}</div>`).join('');
    $('#sp-pairs').innerHTML=colors.pairs[state.tone].map(([label,fg,bg])=>
      `<div class="sp-paired" style="${sample(bg,fg)}">${label}<span>${contrast(fg,bg).toFixed(2)}∶1</span></div>`).join('');
    selectColor();
  }
  function selectColor(){
    const key=state.swatch;
    all('[data-color]').forEach(el=>{
      const active=ink(el.dataset.color)===ink(key);
      pressed(el,active);
      const tile=el.querySelector('i');
      if(tile) tile.textContent=active?'✓':'';
    });
    const label=names[key]||((key[0]==='G'?'石墨 ':'青玉 ')+key.slice(1));
    const choice=on(key);
    const display=(choice==='G950'?['G950','plate','white']:['plate','white']).map(k=>
      `<small class="${choice===k?'sp-advice':''}">${choice===k?'✓ ':''}${({G950:'石墨 950 字',plate:'石墨字',white:'白字'})[k]}　${contrast(key,k).toFixed(2)}∶1</small>`).join('');
    $('#sp-pick').innerHTML=`<i style="background:${ink(key)}"></i>${label}<strong>${ink(key)}</strong>${display}`;
  }
  function paint(){
    root.dataset.tone=state.tone;
    root.style.colorScheme=state.tone;
    all('[data-tone]').forEach(el=>pressed(el,el.dataset.tone===state.tone));
    all('[data-view]').forEach(el=>pressed(el,el.dataset.view===state.view));
    all('[data-sheet]').forEach(el=>{el.hidden=el.dataset.sheet!==state.view;});
    showLogo();
    setFace();
    if(state.view==='color')showColor();
  }
  function restore(snapshot){
    const saved=snapshot?.modelContent;
    if(saved) {
      if(['brand','type','color'].includes(saved.view))state.view=saved.view;
      if(['light','dark'].includes(saved.tone))state.tone=saved.tone;
      if(['noto','native','pair'].includes(saved.face))state.face=saved.face;
      if(Object.hasOwn(palette,saved.swatch))state.swatch=saved.swatch;
      for(const key of ['mono','guides'])if(typeof saved[key]==='boolean')state[key]=saved[key];
    }
    paint();
  }
  function remember(){
    if(window.openai?.setWidgetState) window.openai.setWidgetState({modelContent:{...state},privateContent:null}).catch(()=>{});
  }
  root.addEventListener('click',event=>{
    const el=event.target.closest('button');
    if(!el)return;
    const d=el.dataset;
    if(d.color){state.swatch=d.color;selectColor();remember();return;}
    if(d.view||d.jump)state.view=d.view||d.jump;
    if(d.tone) {
      state.tone=d.tone;
      if(['word','mist','inverse','pine'].includes(state.swatch))state.swatch='cut';
    }
    if(el.id==='sp-guides')state.guides=!state.guides;
    if(el.id==='sp-mono')state.mono=!state.mono;
    paint();
    if(d.jump)$('nav [aria-pressed=true]').focus({preventScroll:true});
    remember();
  });
  $('#sp-input').addEventListener('input',compose);
  $('#sp-face').addEventListener('change',e=>{state.face=e.target.value;setFace();remember();});
  restore(window.openai?.widgetState);
  compose();
  detect();
  window.addEventListener('openai:set_globals',event=>{
    const saved=event.detail?.globals?.widgetState;
    if(saved)restore(saved);
  });
})();

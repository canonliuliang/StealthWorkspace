// node docs/design/brand/export.mjs [new directory]
import assert from 'node:assert/strict';
import { readFileSync, mkdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import './identity.js';

const {colors,geometry,type,palette,logo,ink,contrast}=globalThis.StealthIdentity;
const read=name=>readFileSync(new URL(name,import.meta.url),'utf8');
const source=read('../../../Assets/AppIcon.svg');
const paths=[...source.matchAll(/<path d="([^"]+)"/g)];
assert.equal(paths.length,2);
for(const [,d] of paths) assert(logo().includes(d));
for(const name of ['plate','cut']) assert(source.includes(ink(name)));
assert.equal(geometry.plate+geometry.gap+geometry.wordWidth,geometry.width);
assert.equal(geometry.height,geometry.plate);
assert.equal(ink('J200'),ink('cut'));
assert.equal(ink('G900'),ink('plate'));
for(const [code,ramp] of [['G',colors.graphite],['J',colors.jade]]) {
  assert.equal(ramp.length,12);
  let previous=0;
  for(const [grade,hex] of ramp) {
    assert.match(hex,/^[0-9A-F]{6}$/);
    const name=code+grade;
    const ratio=contrast(name,'white');
    assert(ratio>previous, name+' must be darker than the preceding colour');
    previous=ratio;
    assert(Math.max(ratio,contrast(name,'plate'),contrast(name,'G950'))>=4.5,name);
  }
}
for(const [tone,pairs] of Object.entries(colors.pairs)) {
  for(const [label,fg,bg] of pairs) assert(contrast(fg,bg)>=4.5,tone+' '+label);
}
const svg={};
for(const variant of ['light','dark','black','white']) {
  for(const part of ['full','mark','word']) {
    const name='stealth-'+part+'-'+variant;
    const asset=logo(variant,part);
    assert(!/<text|font-family|<image|href=|<script/i.test(asset),name);
    assert.equal((asset.match(/<path/g)||[]).length,part==='mark'?1:part==='word'?7:8);
    svg[name]=asset;
  }
}
console.log('Passed: source icon, 12 vector variants, 24 ramp levels, 12 text/background combinations.');
if(!process.argv[2])process.exit(0);
const dir=resolve(process.argv[2]);
mkdirSync(dir);
mkdirSync(join(dir,'svg'));
const write=(path,content)=>writeFileSync(join(dir,path),content,{flag:'wx',encoding:'utf8'});
for(const [name,asset] of Object.entries(svg))write('svg/'+name+'.svg',asset+'\n');
const hex=Object.fromEntries(Object.keys(palette).map(k=>[k,ink(k)]));
const format={role:['name','fontSize','lineHeight','fontWeight','latinLetterSpacingEm'],
  pair:['name','foreground','background'],units:'CSS px at 100%, sRGB'};
write('stealth.json',JSON.stringify({geometry,hex,type,pairs:colors.pairs,format},null,2)+'\n');
const lines=[':root {'];
for(const [name,color] of Object.entries(hex))lines.push('  --stealth-'+name.toLowerCase()+': '+color+';');
for(const [name,family] of Object.entries(type.families)) {
  lines.push('  --stealth-font-'+name+': '+family.map(f=>JSON.stringify(f)).join(', ')+';');
}
for(const [role,[,size,height,weight,spacing]] of Object.entries(type.roles)){
  const face=role==='numbers'?'mono':(size>=20?'display':'latin');
  const han=size>=20?'"Noto Sans SC", ':'';
  const fallback=face==='mono'?'monospace':'sans-serif';
  lines.push('  --stealth-'+role+': '+weight+' '+size+'px/'+height+'px var(--stealth-font-'+face+'), '+han+'var(--stealth-font-hans), '+fallback+';');
  lines.push('  --stealth-'+role+'-latin-spacing: '+spacing+'em;');
}
write('stealth.css',lines.join('\n')+'\n}\n');
const gpl=['GIMP Palette','Name: Stealth','Columns: 12','#'];
for(const [key,color] of Object.entries(hex)) {
  const rgb=color.slice(1).match(/../g).map(s=>String(parseInt(s,16)).padStart(3)).join(' ');
  gpl.push(rgb+'\t'+key);
}
write('stealth.gpl',gpl.join('\n')+'\n');
for(const filename of ['index.html','identity.js','specimen.css','specimen.js','README.md'])write(filename,read(filename));
console.log(dir);

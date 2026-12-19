import assert from 'node:assert/strict';
import test from 'node:test';
import { readFile, mkdtemp, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { archived, checkLocal, checkFile, manifest, validate, verifyRemote } from './media.mjs';
import { archive, makePublicRelease } from '../../tools/public-pages.mjs';
import { renderShowcase } from './render.mjs';
import { checkLive } from './live.mjs';
import { createHash } from 'node:crypto';

const ledger = JSON.parse(await readFile(new URL('../../version.json',import.meta.url)));
const {tag: version, baselineCommit: commit} = ledger.latestPublicRelease;
const m = await manifest(version,commit);
const repo = 'https://github.com/canonliuliang/StealthWorkspace';
const release = {
  tag_name:version, draft:false, body:'<!-- reviewed-source: '+commit+' -->',
  assets:Object.entries({...m.packages,[m.film.name]:m.film.sha256}).map(([name,sha])=>({
    name, size:1024, digest:'sha256:'+sha, state:'uploaded',
    browser_download_url:repo+'/releases/download/'+version+'/'+name
  }))
};

test('both READMEs and every local asset match the latest published version',async()=>{
  await checkLocal(m);
  const credits = await readFile(new URL('../../docs/images/README.md',import.meta.url),'utf8');
  for (const value of [version,commit,m.film.name]) assert.ok(credits.includes(value),value);
  const install = await readFile(new URL('../../docs/INSTALL.md',import.meta.url),'utf8');
  assert.ok(install.includes('https://canonliuliang.github.io/StealthWorkspace/#download'));
  assert.doesNotMatch(install,/releases\/latest/);
  const template = await readFile(new URL('showcase.html',import.meta.url),'utf8');
  for (const id of ['film','gallery','download']) assert.ok(template.includes('id="'+id+'"'));
  for (const caption of ['zh','en']) {
    const bytes = await readFile(new URL('../../docs/images/'+m.captions[caption],import.meta.url),'utf8');
    assert.match(bytes,/^WEBVTT/);
    assert.ok(bytes.includes(' --> '));
  }
});
test('each download has its visible label, architecture and exact file in the rendered site',async t=>{
  const dir = await mkdtemp(join(tmpdir(),'stealth-download-links-'));
  t.after(()=>rm(dir,{recursive:true}));
  const changelog = await readFile(new URL('../../CHANGELOG.md',import.meta.url),'utf8');
  const r = makePublicRelease({schemaVersion:ledger.schemaVersion, productVersion:version,
    releaseStatus:'published',latestPublicRelease:ledger.latestPublicRelease},changelog);
  const assets = r.assets.map(a=>({...a,sha256:m.packages[a.name]}));
  await writeFile(join(dir,'history.html'),archive(await readFile(new URL('../index.html',import.meta.url),'utf8')));
  await renderShowcase({...r,assets},m,dir);
  const html = await readFile(join(dir,'index.html'),'utf8');
  for (const name of Object.values(m.inline)) assert.ok(html.includes('release/' + version + '/' + name));
  for (const kind of ['js','css']) {
    const asset = 'release/' + version + '/showcase.' + kind;
    const sha = createHash('sha256').update(await readFile(join(dir,asset))).digest('hex');
    assert.ok(html.includes(asset + '?v=' + sha.slice(0,12)));
  }
  assert.ok(html.includes('data-stream="release/' + version + '/' + m.inline.stream + '"'));
  assert.ok(html.includes('preload="none" poster="release/' + version + '/' + m.inline.poster + '"'));
  assert.ok(html.includes('id="quality" type="button" aria-pressed="false" hidden'));
  const slides = [...html.matchAll(/<figure id="shot-[^"]+"[\s\S]*?<\/figure>/g)];
  assert.equal(slides.length,7);
  for (const [slide] of slides) {
    const [,light,dark] = slide.match(/<template><img data-light="([^"]+)" data-dark="([^"]+)"/) ?? [];
    assert.ok(light && dark && light !== dark);
    const accessible = slide.match(/<noscript>([\s\S]+?)<\/noscript>/)?.[1];
    assert.ok(accessible?.includes('srcset="' + dark + '"') && accessible.includes('src="' + light + '"'));
    assert.doesNotMatch(slide.replace(/<(template|noscript)>[\s\S]*?<\/\1>/g,''), /<(?:img|source)\b/);
  }
  const links = [...html.matchAll(/<a class="(install|portable)" href="([^"]+)" aria-label="([^"]+)">([\s\S]*?)<\/a>/g)];
  assert.equal(links.length,4);
  assert.equal(new Set(links.map(link=>link[3])).size,4);
  assert.equal(new Set(links.map(link=>link[2])).size,4);
  for (const [,type,url,label,content] of links) {
    const arch = label.includes('ARM64') ? 'arm64' : 'x64';
    assert.ok(label.includes(arch === 'arm64' ? 'ARM64' : 'x64'));
    assert.ok(label.startsWith(content.replace(/<[^>]+>/g,'')));
    const name = type === 'install' ? 'Stealth-Setup-' + version + '-win-' + arch + '.exe'
      : 'Stealth-' + version + '-win-' + arch + '.zip';
    assert.equal(url,repo+'/releases/download/'+version+'/'+name);
  }
});
test('an unrecorded new release, a different source or a stale poster cannot pass',async()=>{
  assert.equal(archived('RC4.4.1'),true);
  assert.equal(archived(version),false);
  assert.equal(archived('RC10.0.0'),false);
  assert.throws(()=>archived('../RC4.4.2'));
  await assert.rejects(manifest('RC999999.0.0',commit));
  assert.throws(()=>validate(m, version, '0'.repeat(40)));
  const bad=structuredClone(m);
  delete bad.files[bad.poster];
  bad.poster='film-rc100-poster.jpg';
  bad.files[bad.poster]=m.files[m.poster];
  assert.throws(()=>validate(bad,version,commit));
  for (const file of ['readme-bookmarks-dark.webp','demo-batch-collection.gif',m.captions.en,...Object.values(m.inline)]) {
    const partial=structuredClone(m);
    delete partial.files[file];
    assert.throws(()=>validate(partial,version,commit));
  }
});
test('Release must contain exactly the expected film, four packages and two manifests at pinned URLs',()=>{
  verifyRemote(m,release);
  for (const edit of [x=>x.draft=true,x=>x.body='',x=>x.tag_name='RC1.0.0',
    x=>x.assets.pop(),x=>x.assets.push(x.assets[0]),x=>x.assets[2].state='starter',
    x=>x.assets[3].size=0,x=>x.assets[1].browser_download_url='https://example.org/bad',
    x=>x.assets.at(-1).digest='sha256:'+'0'.repeat(64)]) {
    const copy=structuredClone(release);
    edit(copy);
    assert.throws(()=>verifyRemote(m,copy));
  }
});
test('a truncated or substituted local film is rejected before publishing',async t=>{
  const dir=await mkdtemp(join(tmpdir(),'stealth-media-test-'));
  const file=join(dir,m.film.name);
  t.after(async()=>{await rm(file);await rm(dir,{recursive:true});});
  await writeFile(file,'truncated');
  await assert.rejects(checkFile(file,m.film.sha256),/SHA-256 mismatch/);
});

test('public checks detect an old Latest, stale pages, damaged media and a separate legacy feed',async()=>{
  const fixture = structuredClone(m);
  const hash = name => createHash('sha256').update(name).digest('hex');
  fixture.film.sha256 = hash(m.film.name);
  for (const name in fixture.files) fixture.files[name] = hash(name);
  const latest = structuredClone(release);
  latest.body = await readFile(new URL('../../docs/releases/' + version + '.md',import.meta.url),'utf8');
  latest.prerelease = false;
  latest.assets.at(-1).digest = 'sha256:' + fixture.film.sha256;
  const base = repo + '/releases/download/' + version + '/';
  const documents = new Map();
  for (const name of ['README.md','README.en.md']) {
    documents.set(name,await readFile(new URL('../../' + name,import.meta.url),'utf8'));
  }
  const get = (stale, fault) => async (address, init) => {
    assert.equal(init.method ?? 'GET','GET');
    const {hostname,pathname} = new URL(address);
    const name = pathname.split('/').at(-1);
    if (hostname === 'api.github.com') {
      assert.ok(pathname.endsWith('/releases/latest'));
      return Response.json(stale ? {...latest,tag_name:'RC3.10.0'} : latest);
    }
    if (name === 'latest.json') {
      const origin = address.slice(0,-name.length);
      const packages = {};
      for (const rid of ['win-x64','win-arm64']) {
        const zip = 'Stealth-' + version + '-' + rid + '.zip';
        const exe = 'Stealth-Setup-' + version + '-' + rid + '.exe';
        packages[rid] = {url:origin+'download/'+rid,installerUrl:origin+'installer/'+rid,
          directUrl:base+zip,installerUpstreamUrl:base+exe,sha256:m.packages[zip],installerSha256:m.packages[exe]};
      }
      if (stale && hostname.endsWith('workers.dev')) return Response.json({version:'RC3.10.0'});
      return Response.json({version,packages,releaseUrl:repo + '/releases/tag/' + version});
    }
    if (documents.has(name)) return new Response(stale && name==='README.en.md' ? '' : documents.get(name));
    if (!name) {
      const personal = hostname.endsWith('pages.dev');
      const prefix = (personal ? '/stealth/' : 'release/') + version + '/';
      const urls = Object.keys(m.packages).map(n=>base+n);
      const linked = [...Object.keys(m.files),m.film.name].map(n=>prefix+n);
      if (personal) {
        const stream = 'https://canonliuliang.github.io/StealthWorkspace/release/' + version + '/' + m.inline.stream;
        linked.push('<video><source src="' + (fault === 'source' ? 'old.mp4' : stream) +
          '"><source src="' + prefix + m.film.name + '"></video>');
      }
      return new Response(stale && personal ? 'Old page' : [...urls,...linked].join(' '));
    }
    if (init.headers.Range && fault !== 'range') {
      assert.ok(name.endsWith('.mp4') && hostname === 'canonliuliang.github.io');
      const range = (name.length-8) + '-' + (name.length-1);
      assert.equal(init.headers.Range,'bytes=' + range);
      return new Response(fault === 'tail' ? 'abcdefgh' : name.slice(-8), {status:206,
        headers:{'Content-Range':'bytes ' + range + '/' + name.length,'Content-Type':'video/mp4'}});
    }
    return new Response(stale && name===m.preview ? 'truncated' : name);
  };
  const good = await checkLive(fixture,get(false));
  for (const result of Object.values(good)) assert.equal(result.status,'verified',result.error);
  assert.match((await checkLive(fixture,get(false,'range'))).official.error,/seeking unavailable/);
  assert.match((await checkLive(fixture,get(false,'tail'))).official.error,/Incorrect video range/);
  assert.match((await checkLive(fixture,get(false,'source'))).personal.error,/portfolio video/);
  const stale = await checkLive(fixture,get(true));
  assert.equal(stale.updates.status,'verified');
  assert.match(stale.latest.error,/RC3\.10\.0/);
  assert.match(stale.legacyUpdates.error,/RC3\.10\.0/);
  assert.match(stale.official.error,/Unexpected public file/);
  assert.equal(stale.personal.status,'pending');
  assert.equal(stale.readmes.status,'pending');
});

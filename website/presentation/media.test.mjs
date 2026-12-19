import assert from 'node:assert/strict';
import test from 'node:test';
import { readFile, mkdtemp, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { archived, checkLocal, checkFile, manifest, validate, verifyRemote } from './media.mjs';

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
  for (const file of ['readme-bookmarks-dark.webp','demo-batch-collection.gif',m.captions.en]) {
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

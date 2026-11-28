import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, realpath, rm, writeFile } from 'node:fs/promises';
import { join, dirname, basename } from 'node:path';
import { tmpdir } from 'node:os';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { guardLiveRelease, makePublicRelease, preparePublicPages, verifyChannel } from './public-pages.mjs';
import { expectedDownloads } from './release-readiness.mjs';

const toolsRoot = dirname(fileURLToPath(import.meta.url));
const repo = 'https://github.com/canonliuliang/StealthWorkspace';
const personal = 'https://liu-digital-space.pages.dev';
const notes = '# 版本记录\n## RC1.0.10\n- 另一个版本。\n## RC1.0.1 · 十一月\n- 改善键盘访问。\n## RC1.0.0 · 十一月\n- 更清晰的 <诊断> & {说明}。\n- 支持离线许可文档。\n';
function fixtureVersion(version = 'RC1.0.0') {
  return { schemaVersion: 1, productVersion: version, releaseStatus: 'published', latestPublicRelease: {
    productVersion: version, tag: version, baselineCommit: 'a'.repeat(40), publishedAtUtc: '2026-11-28T08:20:00Z', channels: {
      github: { status: 'verified', url: repo + '/releases/tag/' + version },
      official: { status: 'pending', url: 'https://canonliuliang.github.io/StealthWorkspace/' },
      personal: { status: 'pending', url: personal + '/work/stealthworkspace/' }, news: { status: 'pending', url: personal + '/updates/' },
      feed: { status: 'pending', url: personal + '/feed.xml' }
    } } };
}
function sums(version) {
  return 'a'.repeat(64) + '  Stealth-' + version + '-win-x64.zip\n' + 'B'.repeat(64) + ' *Stealth-' + version + '-win-arm64.zip\n';
}
async function temp(t) {
  const parent = await realpath(tmpdir()), dir = await mkdtemp(join(parent, 'stealth-public-pages-test-'));
  t.after(async () => {
    const path = await realpath(dir);
    assert.equal(dirname(path), parent);
    assert.match(basename(path), /^stealth-public-pages-test-[\w-]+$/);
    await rm(path, { recursive: true, force: true });
  });
  async function put(relative, content) { const file = join(dir, relative); await mkdir(dirname(file), { recursive: true }); await writeFile(file, content); return file; }
  const snapshot = await put('release.json', JSON.stringify(fixtureVersion())), changelog = await put('CHANGELOG.md', notes);
  const checksums = await put('package/SHA256SUMS.txt', sums('RC1.0.0'));
  return { dir, put, options: { snapshot, changelog, checksums } };
}
const marker = (name, text = '') => `<!-- stealth-public:${name}:start -->\n${text}\n<!-- stealth-public:${name}:end -->`;

test('public truth, neighboring revisions, fixed architecture links and hashes', () => {
  const snap = fixtureVersion();
  const r = makePublicRelease(snap, notes, sums('RC1.0.0'));
  assert.equal(r.display, 'RC1.0.0 (Preview)');
  assert.deepEqual(r.changes, ['更清晰的 <诊断> & {说明}。', '支持离线许可文档。']);
  assert.equal(r.assets[1].sha256, 'b'.repeat(64));
  for (const a of r.assets) assert.equal(a.url, repo + '/releases/download/RC1.0.0/' + a.name);
  assert.equal(r.checksumsUrl, repo + '/releases/download/RC1.0.0/SHA256SUMS.txt');
  assert.equal(makePublicRelease(snap, notes).assets[0].sha256, undefined);
  assert.throws(() => makePublicRelease({ ...snap, releaseStatus: 'local' }, notes));
  assert.throws(() => makePublicRelease(fixtureVersion('RC1.00.0'), notes));
  assert.throws(() => makePublicRelease(snap, '## RC1.0.01\n- wrong'));
  assert.throws(() => makePublicRelease(snap, notes, sums('RC1.0.1')));
  assert.throws(() => makePublicRelease(snap, notes, sums('RC1.0.0').split('\n')[0]));
  assert.throws(() => makePublicRelease(snap, notes, sums('RC1.0.0') + sums('RC1.0.0')));
  for (const change of [s => s.latestPublicRelease.tag = 'wrong', s => s.latestPublicRelease.baselineCommit = 'abc',
      s => s.latestPublicRelease.publishedAtUtc = '2026-02-30T08:00:00Z', s => s.latestPublicRelease.channels.github.status = 'pending',
      s => s.latestPublicRelease.channels.personal.url = 'https://example.org/']) {
    const modified = structuredClone(snap); change(modified);
    assert.throws(() => makePublicRelease(modified, notes));
  }
});

test('render real reviewed website only into an isolated dist, archive legacy images and validate actual output', async t => {
  const f = await temp(t), source = join(toolsRoot, '..', 'website'), dist = join(f.dir, 'official');
  const html = await readFile(join(source, 'index.html'), 'utf8');
  const opts = { ...f.options, 'site-source': source, 'site-dist': dist };
  const dry = await preparePublicPages({ ...opts, check: true });
  assert.ok(dry.stale.some(path => path.endsWith('index.html')));
  assert.ok((await preparePublicPages(opts)).changed >= 6);
  const generated = await readFile(join(dist, 'index.html'), 'utf8');
  const archive = await readFile(join(dist, 'history.html'), 'utf8');
  assert.equal(await readFile(join(source, 'index.html'), 'utf8'), html);
  assert.ok(archive.includes('历史网站存档') && archive.includes('r161-favorites-sidebar.png') && html.includes('r161-favorites-sidebar.png'));
  assert.ok(!generated.includes('r161-favorites-sidebar.png') && generated.includes('history.html') && generated.includes('id="privacy"'));
  assert.equal(expectedDownloads(generated).length, 2);
  assert.deepEqual((await preparePublicPages({ ...opts, check: true })).stale, []);
  assert.equal((await preparePublicPages(opts)).changed, 0);
  const r = makePublicRelease(fixtureVersion(), notes, sums('RC1.0.0'));
  assert.doesNotThrow(() => verifyChannel('official', generated, r));
  assert.throws(() => verifyChannel('official', generated.replaceAll(r.assets[1].url, r.assets[0].url), r));
  assert.throws(() => verifyChannel('official', generated.replaceAll(r.assets[0].sha256, '0'), r));
  assert.ok(!generated.includes('<诊断>') && !generated.includes('{说明}'));
  await assert.rejects(preparePublicPages({ ...opts, 'site-dist': source }));
  await assert.rejects(preparePublicPages({ ...opts, 'site-dist': join(source, 'assets') }));
  await f.put('unrelated/index.html', 'keep my website');
  await assert.rejects(preparePublicPages({ ...opts, 'site-dist': join(f.dir, 'unrelated') }));
});

test('Astro and RSS opt-in regions preserve unrelated content and all older release entries', async t => {
  const f = await temp(t), ours = join(f.dir, 'personal'), out = join(f.dir, 'materials');
  const oldDownload = '---\nconst existing = true;\n---\n<header>existing article</header>\n' + marker('download') + '\n<footer>related</footer>';
  const download = await f.put('personal/src/pages/work/stealthworkspace/index.astro', oldDownload);
  const news = await f.put('personal/src/pages/updates/index.astro', '<main>' + marker('news') + '<article id="old">old</article></main>');
  const feed = await f.put('personal/public/feed.xml', '<rss><channel>' + marker('feed') + '<item><title>older item</title></item></channel></rss>');
  const readmeText = '# Demo\r\nOther project text\r\n<!-- public-release:start -->\r\nprevious\r\n<!-- public-release:end -->\r\nFuture plans\r\n';
  const readme = await f.put('README.md', readmeText);
  const opts = { ...f.options, 'personal-root': ours, materials: out, readme };
  const first = await preparePublicPages(opts);
  assert.equal(first.personal.status, 'prepared');
  assert.equal((await preparePublicPages(opts)).changed, 0);
  const r = makePublicRelease(fixtureVersion(), notes, sums('RC1.0.0'));
  for (const [kind, file] of [['personal', download], ['news', news], ['feed', feed], ['readme', readme]]) verifyChannel(kind, await readFile(file, 'utf8'), r);
  assert.match(await readFile(readme, 'utf8'), /^# Demo\r\nOther project text\r\n[\s\S]*\r\nFuture plans\r\n$/);
  assert.ok((await readFile(download, 'utf8')).startsWith('---\nconst existing = true;'));
  await writeFile(f.options.snapshot, JSON.stringify(fixtureVersion('RC1.0.1')));
  await writeFile(f.options.checksums, sums('RC1.0.1'));
  await preparePublicPages(opts);
  const r2 = makePublicRelease(fixtureVersion('RC1.0.1'), notes, sums('RC1.0.1'));
  for (const [kind, file] of [['news', news], ['feed', feed]]) {
    const content = await readFile(file, 'utf8'); verifyChannel(kind, content, r); verifyChannel(kind, content, r2);
    assert.ok(content.indexOf(r2.newsUrl) < content.indexOf(r.newsUrl));
  }
  verifyChannel('personal', await readFile(download, 'utf8'), r2);
  assert.ok(!(await readFile(download, 'utf8')).includes(r.assets[0].url));
  assert.ok((await readFile(feed, 'utf8')).includes('older item'));
  await writeFile(f.options.snapshot, JSON.stringify(fixtureVersion()));
  await writeFile(f.options.checksums, sums('RC1.0.0'));
  await assert.rejects(preparePublicPages(opts), /newer/);
});

test('unknown personal templates give actionable material and exit 3 with their source untouched', async t => {
  const f = await temp(t), script = join(toolsRoot, 'public-pages.mjs'), out = join(f.dir, 'material');
  const src = marker('download', '<div>work-in-progress</div>'), target = await f.put('personal/src/pages/work.astro', src);
  await f.put('personal/src/pages/feed.xml.ts', '// Existing dynamic feed with unrelated stories.');
  const result = spawnSync(process.execPath, [script, '--snapshot', f.options.snapshot, '--changelog', f.options.changelog,
    '--checksums', f.options.checksums, '--personal-root', join(f.dir, 'personal'), '--materials', out], { encoding: 'utf8' });
  assert.equal(result.status, 3, result.stderr);
  assert.deepEqual(JSON.parse(result.stdout).personal.missing.sort(), ['feed', 'news']);
  assert.equal(await readFile(target, 'utf8'), src);
  const r = JSON.parse(await readFile(join(out, 'release.json'), 'utf8'));
  for (const [kind, file] of [['personal', 'personal-download.html'], ['news', 'personal-news-entry.html'], ['feed', 'personal-feed-item.xml']]) {
    const text = await readFile(join(out, file), 'utf8');
    verifyChannel(kind, text, r);
    const check = spawnSync(process.execPath, [script, '--snapshot', f.options.snapshot, '--changelog', f.options.changelog,
      '--checksums', f.options.checksums, '--verify-channel', kind, '--page', join(out, file)], { encoding: 'utf8' });
    assert.equal(check.status, 0, check.stderr);
  }
  let page = await readFile(join(out, 'personal-news-entry.html'), 'utf8');
  assert.throws(() => verifyChannel('news', page.replace(r.publishedAtUtc, 'stale'), r));
  page = await readFile(join(out, 'personal-feed-item.xml'), 'utf8');
  assert.throws(() => verifyChannel('feed', page + page, r));
  const bare = await f.put('unmarked.md', 'unrelated public documentation\n');
  await assert.rejects(preparePublicPages({ ...f.options, readme: bare }), /marker/);
  assert.equal(await readFile(bare, 'utf8'), 'unrelated public documentation\n');
});

test('deployment cannot downgrade a newer official title or README banner', async () => {
  assert.throws(() => guardLiveRelease('RC1.1.0', '<title>Stealth 1.1.0 (Preview)</title>', '<!-- public-release:start -->最新公开版本 RC1.0.0 (Preview)<!-- public-release:end -->'), /newer RC/);
  const heading = version => '<html><head><title>Stealth ' + version + ' · Windows 私密浏览器</title></head><body>历史资料 RC20.0.0</body></html>';
  const banner = version => '<!-- public-release:start -->\n**最新公开版本 · [' + version + '](https://example.test)**\n历史 RC20.0.0\n<!-- public-release:end -->';
  const latest = 'RC1.0.10 (Preview)';
  for (const [site, readme] of [[heading(latest), banner('RC1.0.1 (Preview)')], [heading('r16.1'), banner(latest)]])
    assert.throws(() => guardLiveRelease('RC1.0.9', site, readme), /newer/);
  assert.doesNotThrow(() => guardLiveRelease('RC1.0.100', heading(latest), banner(latest)));
  assert.throws(() => guardLiveRelease('RC1.0.0', '<title>error</title>', banner('RC1.0.0')));
  assert.throws(() => guardLiveRelease('RC1.0.0', heading('r16.1'), 'unmarked'));
  const site = await readFile(join(toolsRoot,'..','website','index.html'), 'utf8');
  const readme = await readFile(join(toolsRoot,'..','README.md'), 'utf8');
  assert.doesNotThrow(() => guardLiveRelease('RC999999999999999999999999.0.0', site, readme));
});

test('normal website check, build and localhost preview show the last public version; explicit RC uses its snapshot', async t => {
  const f = await temp(t), site = join(toolsRoot, 'site.mjs');
  const ledger = JSON.parse(await readFile(join(toolsRoot, '..', 'version.json'), 'utf8'));
  const check = spawnSync(process.execPath, [site, 'check'], { encoding: 'utf8' });
  assert.equal(check.status, 0, check.stderr);
  const dir = join(f.dir, 'public-site');
  const build = spawnSync(process.execPath, [site, 'build', '--dist', dir], { encoding: 'utf8' });
  assert.equal(build.status, 0, build.stderr);
  assert.ok((await readFile(join(dir, 'index.html'), 'utf8')).includes('/releases/tag/' + ledger.latestPublicRelease.tag));
  for (const [extra, tag] of [[[], ledger.latestPublicRelease.tag], [['--snapshot', f.options.snapshot, '--checksums', f.options.checksums], 'RC1.0.0']]) {
    const child = spawn(process.execPath, [site, 'serve', '--port', '0', ...extra], { stdio: ['ignore', 'pipe', 'pipe'] });
    const stopped = new Promise(resolve => child.once('close', resolve));
    let timer;
    const promise = new Promise((ready, reject) => {
      timer = setTimeout(() => reject(new Error('Local preview did not start')), 10000);
      let output = '';
      child.stdout.on('data', chunk => {
        output += chunk;
        const addr = /Preview: (http:\/\/127\.0\.0\.1:\d+)/.exec(output);
        if (addr) ready(addr[1]);
      });
      child.once('error', reject);
      child.once('exit', code => { if (code) reject(new Error('Local preview exited ' + code)); });
    });
    try {
      const base = await promise, html = await (await fetch(base + '/')).text();
      assert.ok(html.includes('/releases/tag/' + tag));
      assert.equal((await fetch(base + '/assets/app-icon.svg')).status, 200);
      assert.equal((await fetch(base + '/not-a-file')).status, 404);
      if (extra.length) assert.ok((await (await fetch(base + '/history.html')).text()).includes('历史网站存档'));
    } finally { clearTimeout(timer); if (child.exitCode === null) child.kill(); await stopped; }
  }
});

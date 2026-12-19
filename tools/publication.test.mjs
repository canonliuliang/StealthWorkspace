import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { observe, publishedChangelog, releaseSnapshot, requireApproval } from './publication.mjs';
import { makePublicRelease, sourceLinks } from './public-pages.mjs';

test('GPL downloads point to source and licensing at the binary commit', () => {
  const commit = 'a'.repeat(40);
  const links = sourceLinks({version:'RC3.0.0', commit});
  assert.ok(links.includes('/archive/' + commit + '.zip'));
  assert.ok(links.includes('/blob/' + commit + '/docs/LICENSING.md'));
  assert.equal(sourceLinks({version:'RC2.1.1', commit}), '');
});

const version = 'RC1.0.100', commit = '3'.repeat(40);
const repo = 'https://github.com/canonliuliang/StealthWorkspace';
const release = repo + '/releases/tag/' + version, base = repo + '/releases/download/' + version + '/';
const names = ['arm64', 'x64'].map(arch => 'Stealth-' + version + '-win-' + arch + '.zip');
const bytes = new Map(names.map(name => [name, Buffer.from('fixture ' + name)]));
const sums = names.map(name => createHash('sha256').update(bytes.get(name)).digest('hex') + '  ' + name).join('\n');
const record = { tag_name: version, html_url: release, draft: false, prerelease: true, body: '<!-- reviewed-source: ' + commit + ' -->',
  published_at: '2026-11-21T13:53:12Z', assets: [...names, 'SHA256SUMS.txt'].map(name => ({
    name, browser_download_url: base + name, state: 'uploaded', size: 128 })) };
const html = version + ' (Preview) <a href="' + release + '">Release</a>' +
  [...names, 'SHA256SUMS.txt'].map(n => '<a href="' + base + n + '">Download</a>').join('');
const changelog = '## ' + version + '\n<!-- release-status:' + version + ' -->\n未公开发布。\n- Sample change\n';
const published = makePublicRelease(releaseSnapshot(version, commit, record), changelog, sums);
const site = html + record.published_at + published.changes[0] + published.assets.map(a => a.sha256).join(' ');

function offline(changed = {}) {
  return async (url, init = {}) => {
    assert.equal(init.method ?? 'GET', 'GET');
    if (url.includes('/git/ref/tags/')) return Response.json({ref: 'refs/tags/' + version, object: { type: changed.lightweight ? 'commit' : 'tag', sha: 'a'.repeat(40) }});
    if (url.includes('/git/tags/')) return Response.json({tag: version, object: { type:'commit', sha: changed.commit ?? commit }});
    if (url.startsWith('https://api.github.com')) return Response.json({ ...record, ...changed.release });
    if (url === base + 'SHA256SUMS.txt') return new Response(sums);
    if (url.startsWith(base)) return new Response(changed.wrongArchive ? 'different build' : bytes.get(url.slice(base.length)));
    if (url.endsWith('/main/CHANGELOG.md')) return new Response(changed.oldLog ? changelog : publishedChangelog(changelog, version, record.published_at));
    if (url.endsWith('/main/README.md')) return new Response('<!-- public-release:start -->' + html + '<!-- public-release:end -->');
    if (url.endsWith('/updates/') && changed.oldNews) return new Response('RC1.0.10 (Preview)');
    if (url.endsWith('/updates/')) return new Response('<article id="' + published.anchor + '">' + site + '</article>');
    if (url.endsWith('/feed.xml')) return new Response('<rss><channel><item><title>' + published.display + '</title><link>' + published.newsUrl +
      '</link><guid>' + published.newsUrl + '</guid><pubDate>' + published.rssDate + '</pubDate></item></channel></rss>');
    return new Response(site);
  };
}

test('explicit approval is for one canonical version and one reviewed SHA', () => {
  requireApproval(version, commit, 'PUBLISH ' + version + '@' + commit);
  for (const token of ['', 'approved', 'PUBLISH RC1.0.10@' + commit]) assert.throws(() => requireApproval(version, commit, token));
  assert.throws(() => requireApproval('RC1.0.0100', commit, 'PUBLISH RC1.0.0100@' + commit));
});
test('the packaging snapshot preserves the real release date and leaves unverified channels pending', () => {
  const p = releaseSnapshot(version, commit, record);
  assert.equal(p.latestPublicRelease.publishedAtUtc, record.published_at);
  assert.equal(p.latestPublicRelease.channels.github.status, 'verified');
  assert.equal(p.latestPublicRelease.channels.feed.status, 'pending');
});
test('partial publication lists the failing channel and retries without changing code or dates', async () => {
  const partial = await observe(version, commit, offline({ oldNews: true }), changelog);
  assert.equal(partial.complete, false);
  assert.equal(partial.channels.news.status, 'pending');
  assert.equal(partial.channels.official.status, 'verified');
  const done = await observe(version, commit, offline(), changelog);
  assert.equal(done.complete, true);
  assert.equal(done.publishedAtUtc, partial.publishedAtUtc);
  assert.equal(done.commit, partial.commit);
});
test('a moved remote tag or different downloadable bytes prevents completion', async () => {
  for (const change of [{ commit: '4'.repeat(40) }, { lightweight: true }, { wrongArchive: true }, { oldLog: true }]) {
    const status = await observe(version, commit, offline(change), changelog);
    assert.equal(status.complete, false);
    assert.equal(status.channels.github.status, 'pending');
  }
});

test('the 1.1.0 public name follows only its reviewed RC2 desktop sources', () => {
  const reviewed = 'b3143fd17ff81c54bb64458d242166015cbf95b0';
  const sourceNotes = '## RC2.0.0\n- Browser work.\n## RC1.1.0\n- Transfer support.';
  const snapshot = releaseSnapshot('RC2.0.0', reviewed, record);
  const edition = makePublicRelease(snapshot, sourceNotes);
  assert.equal(edition.display, '1.1.0 (Preview)');
  assert.equal(snapshot.latestPublicRelease.productVersion, edition.display);
  assert.equal(snapshot.latestPublicRelease.tag, 'RC2.0.0');
  assert.deepEqual(edition.changes, ['Browser work.', 'Transfer support.']);
  assert.equal(edition.commit, reviewed);
  for (const other of ['RC2.0.0', 'RC1.1.0']) {
    const release = makePublicRelease(releaseSnapshot(other, commit, record), sourceNotes);
    assert.equal(release.display, other + ' (Preview)');
    assert.equal(release.changes.length, 1);
  }
});

test('promoted preview retains its title, source proof and non-draft state', async () => {
  const latest = { prerelease:false, name:'Stealth ' + published.display };
  const check = async release => (await observe(version,commit,offline({ release }),changelog)).complete;
  assert.equal(await check(latest), true);
  for (const invalid of [{ name:'other' }, { body:'' }, { draft:true }, { prerelease:null }]) {
    assert.equal(await check({...latest,...invalid}), false);
  }
});

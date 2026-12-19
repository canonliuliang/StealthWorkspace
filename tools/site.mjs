import { readFile, appendFile, mkdir, stat, cp, realpath } from 'node:fs/promises';
import { mkdtemp } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { archived, manifest, checkLocal } from '../website/presentation/media.mjs';
import { renderShowcase } from '../website/presentation/render.mjs';
import { createServer } from 'node:http';
import { resolve, dirname, join, extname, relative, sep, isAbsolute } from 'node:path';
import { parseArgs } from 'node:util';
import { fileURLToPath } from 'node:url';
import { expectedDownloads, releaseIsReady } from './release-readiness.mjs';
import { archive, makePublicRelease, officialPage, preparePublicPages, publicProductName, verifyChannel } from './public-pages.mjs';

const repoRoot = resolve(process.env.STEALTH_REVIEWED_ROOT ?? resolve(dirname(fileURLToPath(import.meta.url)), '..'));
const root = join(repoRoot, 'website'), changelog = join(repoRoot, 'CHANGELOG.md');
const files = ['index.html', '404.html', 'styles.css', 'app.js', '.nojekyll', 'assets'];
const { values, positionals } = parseArgs({ allowPositionals: true, options: { film: {type:'string'}, snapshot: { type: 'string' }, checksums: { type: 'string' }, dist: { type: 'string' }, port: { type: 'string' } } });
const command = positionals[0] ?? 'check', output = resolve(values.dist ?? join(root, 'dist'));
if (positionals.length > 1 || !['check','build','serve','release-ready'].includes(command)) throw new Error('Use check, build, serve or release-ready.');
const policy = JSON.parse(await readFile(values.snapshot ?? join(repoRoot, 'version.json'), 'utf8'));
const issued = policy.latestPublicRelease;
if (!issued?.productVersion || !issued.tag || issued.channels?.github?.status !== 'verified') throw new Error('The version ledger has no verified public release.');
const issuedVersion = publicProductName(issued.tag, issued.baselineCommit) === issued.productVersion ? issued.tag : issued.productVersion;
if (values.snapshot && (policy.releaseStatus !== 'published' || policy.productVersion !== issuedVersion))
  throw new Error('An explicit website snapshot must describe the actual published version.');
const current = /^RC\d+\.\d+\.\d+$/.test(issuedVersion);
const snapshot = { schemaVersion: policy.schemaVersion, productVersion: issuedVersion, releaseStatus: 'published', latestPublicRelease: issued };
const reviewed = await readFile(join(root, 'index.html'), 'utf8');
const release = current ? makePublicRelease(snapshot, await readFile(changelog, 'utf8'), values.checksums ? await readFile(values.checksums, 'utf8') : undefined) : null;
const html = release ? officialPage(release, reviewed) : reviewed;
const allowed = release ? [...files, 'history.html'] : files;

async function check() {
  const releases = 'https://github.com/canonliuliang/StealthWorkspace/releases';
  for (const { tag, name } of expectedDownloads(html))
    if (tag !== issued.tag || !['x64', 'arm64'].some(arch => name === 'Stealth-' + issuedVersion + '-win-' + arch + '.zip'))
      throw new Error('Website links differ from the latest verified PUBLIC release in version.json.');
  for (const url of [releases + '/tag/' + issued.tag, releases + '/download/' + issued.tag + '/SHA256SUMS.txt'])
    if (!html.includes('href="' + url + '"')) throw new Error('Missing public release link: ' + url);
  if (release) verifyChannel('official', html, release);
  const ids = new Set([...html.matchAll(/\bid="([^"]+)"/g)].map(m => m[1]));
  for (const [, target] of html.matchAll(/(?:href|src)="([^"]+)"/g)) {
    if (target.startsWith('https://')) continue;
    if (target.startsWith('#')) {
      if (!ids.has(target.slice(1))) throw new Error('Missing website anchor: ' + target);
    } else {
      if (target === 'history.html' && release) continue;
      const file = resolve(root, target);
      if (file !== root && !file.startsWith(root + sep)) throw new Error('Website reference escapes the source: ' + target);
      await stat(file);
    }
  }
  for (const label of ['lang="zh-CN"', 'name="viewport"', 'GitHub', 'DPAPI', ...(release ? [] : ['未签名', '预览版'])])
    if (!html.includes(label)) throw new Error('Missing website information: ' + label);
  if (/<(?:script|iframe)[^>]+src="https?:/i.test(html)) throw new Error('Unexpected third-party script or embed.');
  console.log('Website references, accessibility and published release: PASS (' + issued.tag + ')');
}

// For approved deployments the tag supplies history and the verified snapshot.
// The Pages workflow stages the matching Release film before final rendering.
const currentShowcase = release && !archived(release.version);
const localPresentation = currentShowcase && (!values.snapshot || values.film);
async function previewShowcase(directory) {
  const m = await manifest(release.version,release.commit);
  const assets = release.assets.map(a => ({...a,sha256:a.sha256 ?? m.packages[a.name]}));
  await renderShowcase({...release,assets},m,directory,values.film);
}
await check();
if (localPresentation && command === 'check') {
  await checkLocal(await manifest(release.version,release.commit));
}
if (command === 'build') {
  if (release) {
    await preparePublicPages({ snapshot, changelog, checksums: values.checksums, 'site-source': root, 'site-dist': output });
    if (localPresentation) await previewShowcase(output);
  } else {
    const within = relative(root, output), back = relative(output, root);
    const outside = rel => isAbsolute(rel) || rel === '..' || rel.startsWith('..' + sep);
    if ((!outside(within) && within !== 'dist') || !outside(back)) throw new Error('Use website/dist or a separate output directory.');
    await mkdir(output, { recursive: true });
    if ((await realpath(root)) === (await realpath(output))) throw new Error('Output must differ from website source.');
    for (const name of files) await cp(join(root, name), join(output, name), { recursive: true });
  }
  console.log('Website built: ' + output);
} else if (command === 'release-ready') {
  const expected = expectedDownloads(html);
  const headers = { Accept: 'application/vnd.github+json', 'X-GitHub-Api-Version': '2022-11-28' };
  if (process.env.GH_TOKEN) headers.Authorization = 'Bearer ' + process.env.GH_TOKEN;
  const response = await fetch('https://api.github.com/repos/canonliuliang/StealthWorkspace/releases/tags/' + encodeURIComponent(issued.tag),
    { headers, signal: AbortSignal.timeout(20000) });
  if (!response.ok && response.status !== 404) throw new Error('Release metadata HTTP ' + response.status);
  const ready = releaseIsReady(response.ok ? await response.json() : null, expected);
  if (process.env.GITHUB_OUTPUT) await appendFile(process.env.GITHUB_OUTPUT, 'ready=' + ready + '\n');
  console.log(ready ? 'Both packages and their checksum file are listed on the public release.' : 'Published assets are incomplete.');
} else if (command === 'serve') {
  const port = Number(values.port ?? 4173);
  if (!Number.isInteger(port) || port < 0 || port > 65535) throw new Error('Invalid local preview port.');
  let servingRoot = root;
  if (localPresentation) {
    servingRoot = await mkdtemp(join(tmpdir(),'stealth-site-'));
    await preparePublicPages({ snapshot, changelog, checksums: values.checksums, 'site-source': root, 'site-dist': servingRoot });
    await previewShowcase(servingRoot);
    allowed.push('release');
  }
  const mime = { '.webp':'image/webp','.jpg':'image/jpeg','.mp4':'video/mp4','.vtt':'text/vtt; charset=utf-8', '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.png': 'image/png', '.svg': 'image/svg+xml', '.ico': 'image/x-icon' };
  const server = createServer(async (req, res) => {
    try {
      const name = decodeURIComponent(new URL(req.url, 'http://localhost').pathname);
      const file = resolve(servingRoot, '.' + (name === '/' ? '/index.html' : name));
      const path = relative(servingRoot, file);
      if (!file.startsWith(servingRoot + sep) || !allowed.includes(path.split(sep)[0])) { res.writeHead(404).end('Not found'); return; }
      const body = localPresentation ? await readFile(file) : path === 'index.html' ? html : path === 'history.html' && release ? archive(reviewed) : await readFile(file);
      res.writeHead(200, { 'Content-Type': mime[extname(file)] || 'application/octet-stream', 'Cache-Control':'no-store', 'X-Content-Type-Options':'nosniff' });
      res.end(body);
    } catch { res.writeHead(404).end('Not found'); }
  });
  server.listen(port, '127.0.0.1', () => console.log('Preview: http://127.0.0.1:' + server.address().port));
}

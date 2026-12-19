import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFile, writeFile, mkdir, lstat } from 'node:fs/promises';
import { join, dirname, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '../..');
const repo = 'canonliuliang/StealthWorkspace';
const digest = bytes => createHash('sha256').update(bytes).digest('hex');
const ensure = (ok, message) => { if (!ok) throw new Error(message); };
const tag = /^RC(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
const capture = ['hero', 'preview', 'detail', 'collection', 'bookmarks', 'privacy', 'lock', 'cloud'];
export const picture = (section, dark = false) => 'readme-' + section +
  (dark ? '-dark' : section === 'collection' ? '' : '-light') + '.webp';

export function archived(version) {
  const match = tag.exec(version);
  ensure(match, 'Unexpected version');
  const [, major, minor, patch] = match.map(Number);
  return major < 4 || (major === 4 && (minor < 4 || (minor === 4 && patch < 2)));
}

export async function manifest(version, commit) {
  ensure(tag.test(version) && /^[0-9a-f]{40}$/.test(commit), 'Invalid version or commit');
  const data = JSON.parse(await readFile(join(here, 'media', version + '.json'), 'utf8'));
  return validate(data, version, commit);
}

export function validate(m, version, commit) {
  ensure(m.version === version && tag.test(version) && m.commit === commit && /^[0-9a-f]{40}$/.test(commit),
    'Capture version and reviewed source must match the desktop tag');
  ensure(/^[0-9a-f]{32}$/.test(m.buildId) && /^\d{4}-\d\d-\d\d$/.test(m.captured), 'Missing capture evidence');
  ensure(m.film.name === 'Stealth-' + version + '-Demo-1080p60.mp4' && /^[a-f0-9]{64}$/.test(m.film.sha256) &&
    m.film.width === 1920 && m.film.height === 1080 && m.film.fps === 60 && m.film.duration === 40, 'Invalid film identity');
  const slug = version.replaceAll('.', '').toLowerCase();
  ensure(m.inline?.light === 'hero-' + slug + '-light.webp' && m.inline.dark === 'hero-' + slug + '-dark.webp' &&
    m.inline.poster === 'film-' + slug + '-poster.webp' && m.inline.stream === 'demo-' + slug + '-stream.mp4',
    'Missing or stale page-optimized media');
  const required = [m.preview, m.poster, m.social, m.captions.zh, m.captions.en, ...Object.values(m.inline),
    ...capture.flatMap(key => [picture(key), picture(key, true)]),
    'stealth-light.svg', 'stealth-dark.svg', 'stealth-mark.svg',
    'demo-save-to-vault.gif', 'demo-batch-collection.gif', 'demo-boss-key-decoy.gif'];
  ensure(new Set(required).size === required.length && required.length === Object.keys(m.files).length &&
    required.every(file => /^[a-z0-9-]+\.(jpg|svg|webp|gif|mp4|vtt)$/.test(file) && /^[a-f0-9]{64}$/.test(m.files[file])),
    'Missing, conflicting or unsafe capture filename');
  ensure(m.preview === 'demo-' + slug + '-preview.mp4' && m.poster === 'film-' + slug + '-poster.jpg' &&
    m.social === 'stealth-' + slug + '-social.jpg' && ['zh','en'].every(lang => m.captions[lang] === 'demo-' + slug + '-' + lang + '.vtt'), 'Stale media version');
  const names = ['SHA256SUMS.txt', 'SHA256SUMS-ALL.txt', ...['x64','arm64'].flatMap(arch =>
    ['Stealth-' + version + '-win-' + arch + '.zip', 'Stealth-Setup-' + version + '-win-' + arch + '.exe'])];
  ensure(names.length === Object.keys(m.packages).length && names.every(n => /^[0-9a-f]{64}$/.test(m.packages[n])),
    'The four desktop packages and both checksum files must match this version');
  return m;
}

export async function checkFile(path, expected) {
  ensure((await lstat(path)).isFile(), 'Expected a regular media file');
  const bytes = await readFile(path);
  ensure(digest(bytes) === expected, 'SHA-256 mismatch for ' + path);
  return bytes;
}

export async function checkLocal(m, output) {
  if (output) await mkdir(output, {recursive:true});
  for (const [name, sha] of Object.entries(m.files)) {
    const bytes = await checkFile(join(root, 'docs/images', name), sha);
    if (output && !name.endsWith('.gif')) await writeFile(join(output, name), bytes);
  }
  const base = 'https://canonliuliang.github.io/StealthWorkspace/';
  const downloads = 'https://github.com/' + repo + '/releases/download/' + m.version + '/';
  const notes = await readFile(join(root, 'docs/releases', m.version + '.md'), 'utf8');
  for (const value of [base + '#film', base + '#download', base + 'release/' + m.version + '/' + m.poster,
    downloads + m.film.name, '<!-- reviewed-source: ' + m.commit + ' -->',
    ...Object.keys(m.packages).map(name => downloads + name)]) {
    ensure(notes.includes(value), 'Release description is missing ' + value);
  }
  for (const name of ['README.md','README.en.md']) {
    const doc = await readFile(join(root, name), 'utf8');
    for (const link of [base, base + '#film', base + '#download', base + '#gallery'])
      ensure(doc.includes('(' + link + ')') || doc.includes('href="' + link + '"'), name + ' missing ' + link);
    ensure(!/rc100-|releases\/latest|\bRC1\.0\.0\b/i.test(doc) && doc.includes(m.version), name + ' has outdated promotion');
    for (const asset of Object.keys(m.packages).filter(file => file !== 'SHA256SUMS.txt'))
      ensure(doc.includes('(' + downloads + asset + ')'), name + ' missing the current download ' + asset);
    ensure(!/^<a [^>]+><picture>$/m.test(doc), 'Wrap multiline pictures in a block so GitHub preserves the link');
    for (const [,url] of doc.matchAll(/\((https:\/\/github\.com\/canonliuliang\/StealthWorkspace\/releases\/download\/[^)]+)\)/g))
      ensure(url.startsWith(downloads) && Object.hasOwn(m.packages, url.slice(downloads.length)), 'Stale desktop download ' + url);
    for (const file of Object.keys(m.files).filter(file => file.endsWith('.gif')))
      ensure(doc.includes('src="docs/images/' + file + '"'), 'Missing demo in ' + name);
    for (const [,file] of doc.matchAll(/(?:src|srcset)="docs\/images\/([^"]+)"/g))
      ensure(Object.hasOwn(m.files, file), 'Unverified README artwork ' + file);
  }
}

export function verifyRemote(m, release) {
  ensure(release.tag_name === m.version && release.draft === false &&
    release.body.includes('<!-- reviewed-source: ' + m.commit + ' -->'), 'Unexpected release identity');
  for (const [name, sha] of Object.entries({...m.packages, [m.film.name]: m.film.sha256})) {
    const matches = release.assets.filter(asset => asset.name === name);
    const url = 'https://github.com/' + repo + '/releases/download/' + m.version + '/' + name;
    ensure(matches.length === 1 && matches[0].state === 'uploaded' && matches[0].size > 0 &&
      matches[0].browser_download_url === url && matches[0].digest === 'sha256:' + sha, 'Unverified release asset ' + name);
  }
}

async function stage(version, commit, dist) {
  const gh = args => execFileSync('gh', args, {encoding:'utf8'});
  const download = (name, folder) => gh(['release','download',version,'--repo',repo,'--pattern',name,'--dir',folder]);
  if (archived(version)) {
    if (version === 'RC1.0.0') {
      const name = 'Stealth-RC1.0.0-Fluent-1080p60.mp4';
      download(name, dist);
      await checkFile(join(dist,name), 'ae00cd545bf117f55d3183035607deaa69d725f600be2126f4ab801760979bc4');
    }
    return;
  }
  const m = await manifest(version, commit);
  verifyRemote(m, JSON.parse(gh(['api', 'repos/' + repo + '/releases/tags/' + version])));
  const folder = join(dist, 'release', version);
  await mkdir(folder, {recursive:true});
  download(m.film.name, folder);
  await checkFile(join(folder, m.film.name), m.film.sha256);
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const [cmd,version,commit,dist] = process.argv.slice(2);
  if (cmd === 'check' && commit) {
    if (!archived(version)) await checkLocal(await manifest(version, commit));
  } else if (cmd === 'stage' && dist) {
    await stage(version, commit, dist);
  } else throw Error('Expected check <tag> <commit> or stage <tag> <commit> <dist>');
}

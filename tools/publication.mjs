import { execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rename, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { releaseIsReady } from './release-readiness.mjs';
import { archived, manifest } from '../website/presentation/media.mjs';
import { checkLive } from '../website/presentation/live.mjs';
import { makePublicRelease, preparePublicPages, publicDisplayVersion, publicProductName, releaseChanges, verifyChannel } from './public-pages.mjs';

const root = resolve(process.env.STEALTH_REVIEWED_ROOT ?? resolve(dirname(fileURLToPath(import.meta.url)), '..'));
const repo = 'canonliuliang/StealthWorkspace';
const github = 'https://github.com/' + repo;
const api = 'https://api.github.com/repos/' + repo;
const sites = {
  official: 'https://canonliuliang.github.io/StealthWorkspace/',
  personal: 'https://liu-digital-space.pages.dev/work/stealthworkspace/',
  news: 'https://liu-digital-space.pages.dev/updates/',
  feed: 'https://liu-digital-space.pages.dev/feed.xml'
};
const validVersion = /^RC(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)$/;
const validCommit = /^[a-f0-9]{40}$/;
const git = (...args) => execFileSync('git', ['-C', root, ...args], { encoding: 'utf8' }).trim();
const requireTrue = (value, message) => { if (!value) throw new Error(message); };
const releaseUrl = version => github + '/releases/tag/' + version;
const downloadBase = version => github + '/releases/download/' + version + '/';
const packageNames = version => ['arm64', 'x64'].map(arch => 'Stealth-' + version + '-win-' + arch + '.zip');

export function requireApproval(version, commit, authorization) {
  requireTrue(validVersion.test(version) && validCommit.test(commit), 'Expected an RC version and a full commit.');
  requireTrue(authorization === 'PUBLISH ' + version + '@' + commit, 'Publication requires explicit authorization bound to the reviewed version and commit.');
}

export function publishedChangelog(text, version, date) {
  requireTrue(validVersion.test(version) && Number.isFinite(Date.parse(date)), 'Invalid release record.');
  const marker = '<!-- release-status:' + version + ' -->';
  const parts = text.split(marker);
  const status = '已公开发布 · ' + date + ' · GitHub ' + version;
  requireTrue(parts.length === 2 && /^\r?\n/.test(parts[1]), 'Missing unique changelog release status.');
  const end = parts[1].match(/^(\r?\n)([^\r\n]*)([\s\S]*)$/);
  requireTrue(end && (end[2] === '未公开发布。' || end[2] === status), 'Changelog contains a different publication record.');
  return parts[0] + marker + end[1] + status + end[3];
}

function checkCheckout(version, commit, mode, policy) {
  requireTrue(validVersion.test(version) && validCommit.test(commit), 'Invalid version or commit.');
  requireTrue(policy.productVersion === version, 'This checkout describes another product version.');
  requireTrue(git('rev-parse', 'refs/tags/' + version + '^{commit}') === commit && git('cat-file', '-t', 'refs/tags/' + version) === 'tag',
    'Use the completed, annotated local version tag.');
  if (mode === 'plan' || mode === 'verify') return;
  const changes = git('status', '--porcelain', '--untracked-files=normal');
  const publishedCheckout = ['record','snapshot'].includes(mode) && policy.releaseStatus === 'published';
  requireTrue(!changes || (publishedCheckout &&
    changes.split(/\r?\n/).every(line => /^(?: )?M (version\.json|CHANGELOG\.md)$/.test(line))), 'Use a clean checkout.');
  if (publishedCheckout) {
    requireTrue(policy.latestPublicRelease?.baselineCommit === commit, 'A different publication is recorded.');
    git('merge-base', '--is-ancestor', commit, 'HEAD');
    requireTrue(git('diff', '--name-only', '--no-renames', commit, 'HEAD').split(/\r?\n/).every(name =>
      !name || ['version.json','CHANGELOG.md','README.md'].includes(name) || name.startsWith('website/') || name.startsWith('docs/releases/')),
      'Only publication metadata and release pages may follow the reviewed public source.');
  } else {
    requireTrue(git('rev-parse', 'HEAD') === commit && policy.releaseStatus === 'local', 'Check out the reviewed local baseline.');
  }
}

async function atomicJson(path, value) {
  await mkdir(dirname(path), { recursive: true });
  const temp = path + '.' + randomUUID() + '.tmp';
  await writeFile(temp, JSON.stringify(value, null, 2) + '\n', { flag: 'wx' });
  await rename(temp, path);
}

function outputPath(path) {
  requireTrue(typeof path === 'string' && path.length > 0, 'Pass a path for the release report or build snapshot.');
  const destination = resolve(path);
  const name = relative(root, destination);
  const outside = isAbsolute(name) || name.startsWith('..' + sep);
  requireTrue(!destination.split(sep).some(part => part.toLowerCase() === '.git') &&
    (outside || name.startsWith('artifacts' + sep)), 'Write generated release files under artifacts or a separate temporary directory.');
  return destination;
}

async function request(url, init = {}, options = {}) {
  const headers = { 'User-Agent': 'Stealth-publication' };
  if (url.startsWith(api + '/')) {
    headers.Accept = 'application/vnd.github+json';
    if (process.env.GH_TOKEN) headers.Authorization = 'Bearer ' + process.env.GH_TOKEN;
  }
  const response = await fetch(url, { ...init, headers: { ...headers, ...init.headers }, signal: AbortSignal.timeout(options.timeout ?? 45000) });
  if (options.allow404 && response.status === 404) return null;
  requireTrue(response.ok, 'HTTP ' + response.status + ' from ' + new URL(url).hostname);
  return response;
}

async function readPublicRecord(version, commit, send, create, notes) {
  const ref = await (await send(api + '/git/ref/tags/' + version)).json();
  requireTrue(ref.ref === 'refs/tags/' + version && ref.object?.type === 'tag' && validCommit.test(ref.object.sha),
    'The exact annotated GitHub release tag is missing.');
  const tag = await (await send(api + '/git/tags/' + ref.object.sha)).json();
  requireTrue(tag.tag === version && tag.object?.type === 'commit' && tag.object.sha === commit,
    'The actual GitHub tag resolves to a different commit.');
  let response = await send(api + '/releases/tags/' + version, {}, { allow404: true });
  const marker = '<!-- reviewed-source: ' + commit + ' -->';
  if (!response && create) {
    response = await send(api + '/releases', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({
      tag_name: version, target_commitish: commit, name: 'Stealth ' + publicDisplayVersion(version, commit),
      body: notes + '\n\n' + marker, draft: false, prerelease: true, make_latest: 'false'
    }) });
  }
  requireTrue(response, 'The approved public release record does not exist.');
  const record = await response.json();
  requireTrue(record.tag_name === version && record.html_url === releaseUrl(version) && record.draft === false &&
    (record.prerelease === true || (record.prerelease === false &&
      record.name === 'Stealth ' + publicDisplayVersion(version, commit))) &&
    typeof record.body === 'string' && record.body.includes(marker) && Number.isFinite(Date.parse(record.published_at)),
    'The release record, reviewed baseline or real publication time is inconsistent.');
  if (publicProductName(version, commit) !== version) {
    requireTrue(record.name === 'Stealth ' + publicDisplayVersion(version, commit), 'GitHub release title differs from the approved public name.');
  }
  return record;
}

export function releaseSnapshot(version, commit, record) {
  return {
    schemaVersion: 1, productVersion: version, releaseStatus: 'published',
    latestPublicRelease: { productVersion: publicProductName(version, commit), tag: version, publishedAtUtc: record.published_at, baselineCommit: commit,
      channels: Object.fromEntries(Object.entries({ github: releaseUrl(version), ...sites }).map(([key, url]) =>
        [key, { status: key === 'github' ? 'verified' : 'pending', url }])) }
  };
}

async function digestResponse(response) {
  const hash = createHash('sha256');
  for await (const chunk of response.body) hash.update(chunk);
  return hash.digest('hex');
}

async function verifyGitHub(version, record, send) {
  const names = packageNames(version);
  const base = downloadBase(version);
  requireTrue(releaseIsReady(record, names.map(name => ({ tag: version, name, url: base + name }))), 'Both ZIPs and the checksum file must be live.');
  const sums = (await (await send(base + 'SHA256SUMS.txt')).text()).trim().split(/\r?\n/);
  requireTrue(sums.length === names.length, 'The published checksum manifest is incomplete.');
  const digests = {};
  for (const name of names) {
    const line = sums.find(value => value.slice(64) === '  ' + name);
    requireTrue(line && /^[a-f0-9]{64}$/.test(line.slice(0, 64)), 'Missing published checksum for ' + name);
    const hash = await digestResponse(await send(base + name, {}, { timeout: 180000 }));
    requireTrue(hash === line.slice(0, 64), 'Public archive bytes differ for ' + name);
    digests[name] = hash;
  }
  return digests;
}

function checksumText(digests) {
  return Object.entries(digests).map(([name, hash]) => hash + '  ' + name).join('\n') + '\n';
}

export async function verifiedGitHubChecksums(version, commit, send = request) {
  const record = await readPublicRecord(version, commit, send, false);
  return checksumText(await verifyGitHub(version, record, send));
}

async function synchronizeReadme(version, commit) {
  const record = await readPublicRecord(version, commit, request, false);
  const sums = await verifyGitHub(version, record, request);
  const endpoint = api + '/contents/README.md';
  const entry = await (await request(endpoint + '?ref=main')).json();
  requireTrue(entry.type === 'file' && entry.encoding === 'base64' && /^[0-9a-f]{40}$/.test(entry.sha), 'Cannot identify the README on main.');
  const temp = await mkdtemp(join(tmpdir(), 'stealth-published-readme-'));
  try {
    const local = join(temp, 'README.md');
    const before = Buffer.from(entry.content, 'base64');
    await writeFile(local, before);
    const snapshot = join(temp, 'snapshot.json');
    const checksums = join(temp, 'SHA256SUMS.txt');
    await atomicJson(snapshot, releaseSnapshot(version, commit, record));
    await writeFile(checksums, checksumText(sums));
    await preparePublicPages({snapshot, changelog: join(root, 'CHANGELOG.md'), checksums, readme: local});
    const after = await readFile(local);
    if (!after.equals(before)) await updateRemoteDocument(endpoint, entry.sha, after, 'Record public downloads for ' + version);
    const logUrl = api + '/contents/CHANGELOG.md';
    const log = await (await request(logUrl + '?ref=main')).json();
    requireTrue(log.type === 'file' && log.encoding === 'base64' && /^[0-9a-f]{40}$/.test(log.sha), 'Cannot identify the changelog on main.');
    const original = Buffer.from(log.content, 'base64').toString('utf8');
    const dated = publishedChangelog(original, version, record.published_at);
    if (dated !== original) await updateRemoteDocument(logUrl, log.sha, Buffer.from(dated), 'Date the public changelog for ' + version);
  } finally { await rm(temp, { recursive: true }); }
}

async function updateRemoteDocument(endpoint, sha, bytes, message) {
  await request(endpoint, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({
    branch: 'main', sha, content: bytes.toString('base64'), message
  }) });
}

export async function observe(version, commit, send = request, changelog) {
  changelog ??= await readFile(join(root, 'CHANGELOG.md'), 'utf8');
  const state = { version, commit, checkedAtUtc: new Date().toISOString(), complete: false, channels: {} };
  let published;
  try {
    const record = await readPublicRecord(version, commit, send, false);
    state.publishedAtUtc = record.published_at;
    const snapshot = releaseSnapshot(version, commit, record);
    published = makePublicRelease(snapshot, changelog);
    state.archiveSha256 = await verifyGitHub(version, record, send);
    published = makePublicRelease(snapshot, changelog, checksumText(state.archiveSha256));
    verifyChannel('readme', await (await send('https://raw.githubusercontent.com/' + repo + '/main/README.md')).text(), published);
    const liveLog = await (await send('https://raw.githubusercontent.com/' + repo + '/main/CHANGELOG.md')).text();
    requireTrue(liveLog === publishedChangelog(liveLog, version, record.published_at), 'The public changelog still lists the version as local.');
    state.channels.github = { status: 'verified', url: releaseUrl(version) };
  } catch (error) { state.channels.github = { status: 'pending', url: releaseUrl(version), error: error.message }; }
  for (const [key, url] of Object.entries(sites)) {
    try {
      const content = await (await send(url)).text();
      requireTrue(published, 'Waiting for a verified release record.');
      verifyChannel(key, content, published);
      state.channels[key] = { status: 'verified', url };
    } catch (error) { state.channels[key] = { status: 'pending', url, error: error.message }; }
  }
  if (!archived(version)) {
    try {
      state.presentation = await checkLive(await manifest(version,commit),send);
      // The old Worker is an independent migration path. Show its status even when the
      // current client and every current public endpoint have passed verification.
      const owners = {latest:'github',readmes:'github',updates:'github',official:'official',personal:'personal'};
      for (const [key,channel] of Object.entries(owners)) {
        const result = state.presentation[key];
        if (result.status === 'verified') continue;
        const target = state.channels[channel];
        target.status = 'pending';
        target.error = [target.error, key + ' — ' + result.error].filter(Boolean).join(' / ');
      }
    } catch (error) {
      state.channels.github = {status:'pending',url:releaseUrl(version),error:error.message};
    }
  }
  state.complete = Object.values(state.channels).every(channel => channel.status === 'verified');
  return state;
}

async function main() {
  const { values, positionals: [mode] } = parseArgs({ allowPositionals: true, options: Object.fromEntries(
    ['version','commit','authorization','output'].map(key => [key, { type: 'string' }])) });
  requireTrue(['plan','open','snapshot','readme','verify','record'].includes(mode), 'Use plan, open, snapshot, readme, verify or record.');
  const { version, commit, authorization, output } = values;
  const source = join(root, 'version.json');
  const policy = JSON.parse(await readFile(source, 'utf8'));
  checkCheckout(version, commit, mode, policy);
  if (mode === 'plan') {
    console.log(JSON.stringify({ version, displayVersion: publicDisplayVersion(version, commit), reviewedCommit: commit, changesRemote: false, channels: { github: releaseUrl(version), ...sites },
      steps: ['Manual dispatch with authorization', 'Record real GitHub publication time', 'Build both platforms from the reviewed tag',
        'Verify immutable public archives', 'Synchronize README, official and personal channels', 'Verify live endpoints', 'Install the exact public package and record completion'] }, null, 2));
    return;
  }
  if (['open','readme','record'].includes(mode)) requireApproval(version, commit, authorization);
  if (mode === 'readme') return synchronizeReadme(version, commit);
  if (mode === 'open' || mode === 'snapshot') {
    const destination = outputPath(output);
    const log = await readFile(join(root, 'CHANGELOG.md'), 'utf8');
    const section = log.split(/^## /m).find(s => s.startsWith(version + ' ') || s.startsWith(version + '\n'));
    requireTrue(section, 'Missing changelog entry.');
    const notes = publicProductName(version, commit) === version
      ? section.substring(section.indexOf('\n') + 1).trim().split(/\r?\n/).filter(line => line.trimStart().startsWith('- ')).join('\n')
      : releaseChanges(log, version, commit).map(line => '- ' + line).join('\n');
    requireTrue(notes.length > 0, 'Missing release changes.');
    const record = await readPublicRecord(version, commit, request, mode === 'open', notes);
    await atomicJson(destination, releaseSnapshot(version, commit, record));
    return;
  }
  const observation = await observe(version, commit);
  const report = outputPath(output ?? join(root, 'artifacts', 'publications', version, 'channels.json'));
  await atomicJson(report, observation);
  console.log(JSON.stringify(observation, null, 2));
  requireTrue(observation.complete, 'Publication is partial. Retry the listed channels; the local product state was retained.');
  if (mode === 'record') {
    requireTrue(process.platform === 'win32', 'Complete the installation on the Windows development computer.');
    execFileSync('pwsh', ['-NoProfile','-File',join(dirname(fileURLToPath(import.meta.url)),'Confirm-PublicInstall.ps1'),'-Version',version,'-Commit',commit,'-Observation',report,'-InstallRoot',process.env.STEALTH_INSTALL_ROOT ?? root], { stdio: 'inherit' });
    const final = releaseSnapshot(version, commit, { published_at: observation.publishedAtUtc });
    final.latestPublicRelease.channels = observation.channels;
    const logPath = join(root, 'CHANGELOG.md');
    const old = await readFile(logPath, 'utf8');
    const newer = publishedChangelog(old, version, observation.publishedAtUtc);
    await atomicJson(source, final);
    if (newer !== old) {
      const temp = logPath + '.' + randomUUID() + '.tmp';
      await writeFile(temp, newer, {flag:'wx'});
      await rename(temp, logPath);
    }
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main().catch(error => { console.error(error.message); process.exitCode = 1; });
}

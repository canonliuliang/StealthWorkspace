import { cp, lstat, mkdir, readFile, readdir, realpath, rename, rm, stat, writeFile } from 'node:fs/promises';
import { readFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { basename, dirname, extname, isAbsolute, join, relative, resolve, sep } from 'node:path';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';

const project = 'https://github.com/canonliuliang/StealthWorkspace';
const official = 'https://canonliuliang.github.io/StealthWorkspace/';
const personal = 'https://liu-digital-space.pages.dev';
const versionPattern = /^RC(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)$/;
const architecture = ['x64', 'arm64'];
const escape = value => String(value).replace(/[&<>"'{}]/g, c => ({'&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;', '{': '&#123;', '}': '&#125;'})[c]);
const lines = values => values.join('\n');
const endLine = value => value.trimEnd() + '\n';
const fixed = (ok, message) => { if (!ok) throw new Error(message); };
const between = (name, html) => `<!-- stealth-public:${name}:start -->\n${html}\n<!-- stealth-public:${name}:end -->`;

const publicEditions = JSON.parse(readFileSync(new URL('./Version.PublicNames.json', import.meta.url), 'utf8'));

function publicEdition(tag, commit) {
  const edition = publicEditions[tag];
  return edition?.commit === commit ? edition : undefined;
}

export function publicProductName(tag, commit) {
  return publicEdition(tag, commit)?.name ?? tag;
}

export function publicDisplayVersion(tag, commit) {
  return publicEdition(tag, commit)?.name ?? tag + ' (Preview)';
}

export function releaseChanges(markdown, tag, commit) {
  const included = publicEdition(tag, commit)?.includes ?? [];
  return [tag, ...included].flatMap(version => changes(markdown, version));
}

function changes(markdown, version) {
  const notes = [];
  let current = false;
  for (const line of markdown.split(/\r?\n/).map(l => l.trim())) {
    if (/^##\s/.test(line)) {
      if (current) break;
      current = /^##\s+\[?(RC[0-9]+(?:\.[0-9]+){2})(?![\w.])/.exec(line)?.[1] === version;
    } else if (current && /^[-*]\s+/.test(line)) {
      notes.push(line.replace(/^[-*]\s+/, '').replace(/\[([^\]]+)\]\([^)]+\)/g, '$1').replace(/\*\*|`/g, '').trim());
    }
  }
  fixed(notes.length > 0 && notes.every(Boolean), 'No completed changes for ' + version);
  return notes;
}

export function makePublicRelease(snapshot, changelog, sums) {
  const { productVersion: version, latestPublicRelease: published } = snapshot;
  fixed(snapshot.schemaVersion === 1 && snapshot.releaseStatus === 'published' && versionPattern.test(version) &&
    published?.tag === version && published.productVersion === publicProductName(version, published.baselineCommit), 'Expected the published snapshot for one RC version');
  fixed(/^[0-9a-f]{40}$/.test(published.baselineCommit), 'Missing verified source commit');
  fixed(typeof published.publishedAtUtc === 'string' && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z$/.test(published.publishedAtUtc) &&
    !Number.isNaN(Date.parse(published.publishedAtUtc)) && !Number.isNaN(Date.parse(published.publishedAtUtc.slice(0, 10))), 'Missing UTC publication time');
  const time = new Date(published.publishedAtUtc);
  fixed(time.toISOString().slice(0, 19) === published.publishedAtUtc.slice(0, 19), 'Invalid publication date');
  const releaseUrl = project + '/releases/tag/' + version;
  const urls = { github: releaseUrl, official, personal: personal + '/work/stealthworkspace/', news: personal + '/updates/', feed: personal + '/feed.xml' };
  fixed(published.channels?.github?.status === 'verified' && Object.entries(urls).every(([key, url]) => published.channels?.[key]?.url === url),
    'The GitHub release must be verified and all channel origins must match the project');
  const downloadRoot = project + '/releases/download/' + version + '/';
  const assets = architecture.map(arch => {
    const name = 'Stealth-' + version + '-win-' + arch + '.zip';
    return { arch, name, url: downloadRoot + name };
  });
  if (sums !== undefined) {
    const records = new Map();
    for (const line of sums.replace(/^\uFEFF/, '').trim().split(/\r?\n/)) {
      const m = /^([a-fA-F0-9]{64})\s+\*?([^\\/:*?"<>|\s]+)$/.exec(line.trim());
      fixed(m && assets.some(a => a.name === m[2]) && !records.has(m[2]), 'Unexpected or duplicate checksum line');
      records.set(m[2], m[1].toLowerCase());
    }
    fixed(records.size === assets.length, 'Checksums must include each published architecture');
    for (const asset of assets) asset.sha256 = records.get(asset.name);
  }
  const slug = 'stealth-' + version.toLowerCase().replaceAll('.', '-');
  return {
    version, display: publicDisplayVersion(version, published.baselineCommit), commit: published.baselineCommit, publishedAtUtc: published.publishedAtUtc,
    dateLabel: time.toISOString().slice(0, 10), rssDate: time.toUTCString(), urls, assets, checksumsUrl: downloadRoot + 'SHA256SUMS.txt',
    anchor: slug, newsUrl: urls.news + '#' + slug, changes: releaseChanges(changelog, version, published.baselineCommit)
  };
}

function notesHtml(release) {
  return '<ul>' + release.changes.map(note => '<li>' + escape(note) + '</li>').join('\n') + '</ul>';
}

export function sourceLinks(r) {
  return Number(r.version.slice(2).split('.')[0]) >= 3
    ? `<a href="${project}/archive/${r.commit}.zip">对应版本源码</a> · <a href="${project}/blob/${r.commit}/docs/LICENSING.md">GPL-3.0 与 Windows 组件条款</a>`
    : '';
}

function assetLinks(r) {
  return r.assets.map(a => `<a href="${a.url}">Windows ${a.arch === 'arm64' ? 'ARM64' : 'x64'} · ZIP</a>`).join(' · ') +
    ` · <a href="${r.checksumsUrl}">SHA-256 校验文件</a>` + (sourceLinks(r) ? ' · ' + sourceLinks(r) : '');
}

function hashList(r) {
  if (!r.assets.every(a => a.sha256)) return '';
  return '<dl>' + r.assets.map(a => `<dt>${a.arch} SHA-256</dt><dd><code style="overflow-wrap:anywhere">${a.sha256}</code></dd>`).join('') + '</dl>';
}

function materials(r) {
  const description = r.changes.join(' ');
  const download = lines([`<section aria-label="Stealth 当前公开版本"><h2>Stealth ${r.display}</h2>`,
    `<p>公开于 <time datetime="${r.publishedAtUtc}">${r.dateLabel} UTC</time>。<a href="${r.urls.github}">GitHub 发行说明</a></p>`,
    '<p>' + assetLinks(r) + '</p>', hashList(r), '<h3>本版更新</h3>', notesHtml(r), '</section>']);
  const news = lines([`<article id="${r.anchor}"><h2><a href="${r.newsUrl}">Stealth ${r.display} 已公开发布</a></h2>`,
    `<time datetime="${r.publishedAtUtc}">${r.dateLabel} UTC</time>`, notesHtml(r),
    `<p><a href="${r.urls.personal}">下载 Stealth</a> · <a href="${r.urls.github}">GitHub 发行说明</a></p></article>`]);
  const feed = lines(['<item>', `<title>Stealth ${r.display} 已公开发布</title>`, `<link>${r.newsUrl}</link>`,
    `<guid isPermaLink="true">${r.newsUrl}</guid>`, `<pubDate>${r.rssDate}</pubDate>`, `<description>${escape(description)}</description>`, '</item>']);
  const readme = lines([`**最新公开版本 · [${r.display}](${r.urls.github})**　${r.dateLabel} UTC`, '',
    r.assets.map(a => `[Windows ${a.arch === 'arm64' ? 'ARM64' : 'x64'} ZIP](${a.url})`).join(' · ') + ` · [SHA-256](${r.checksumsUrl})`,
    '', ...r.changes.map(note => '- ' + escape(note).replace(/[\[\]]/g, '\\$&'))]);
  return { download, news, feed, readme };
}

export function officialPage(r, source) {
  // The evergreen guidance is reused from the reviewed site. Its version-specific
  // showcases and download buttons are available on a clearly dated archive page.
  const sections = [...source.matchAll(/<section\b[^>]*>[\s\S]*?<\/section>/gi)].map(m => m[0]);
  function editorial(start) {
    const block = sections.find(s => start.test(s.slice(0, s.indexOf('>') + 1)));
    if (!block || /\/releases\/(?:tag|download)\/|(?:src|href)="assets\/.*?\.(?:png|jpg|webp)"/i.test(block)) return '';
    return block;
  }
  const context = [editorial(/id="workflow"/), editorial(/id="privacy"/), editorial(/id="guide"/), editorial(/class="faq\b/)].filter(Boolean);
  const note = escape(r.changes[0]);
  return endLine(lines([
    '<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="generator" content="Stealth public pages"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="theme-color" content="#111918">',
    `<meta name="description" content="${note}"><meta property="og:type" content="website"><meta property="og:title" content="Stealth ${r.display}"><meta property="og:description" content="${note}"><meta property="og:url" content="${official}"><meta property="og:image" content="${official}assets/app-icon.png">`,
    `<title>Stealth ${r.display} · Windows 私密浏览器</title><link rel="canonical" href="${official}"><link rel="icon" href="assets/app-icon.svg"><link rel="stylesheet" href="styles.css"><script src="app.js" defer></script></head><body>`,
    '<a class="skip" href="#main">跳到主要内容</a><header class="header on-dark"><div class="header-inner wrap"><a class="brand" href="./"><img src="assets/app-icon.svg" width="36" height="36" alt=""><span>Stealth</span></a>',
    `<nav class="desktop-nav" aria-label="主导航"><a href="#changes">本版更新</a><a href="#download">下载与校验</a><a href="${project}">GitHub ↗</a></nav><a class="nav-download" href="#download">下载 ↓</a></div></header>`,
    '<main id="main"><section class="hero on-dark"><div class="wrap hero-grid"><div class="hero-copy">',
    `<p class="release-label"><span>${r.display}</span> <time datetime="${r.publishedAtUtc}">${r.dateLabel} UTC</time></p><h1>Stealth<br><em>私密浏览器。</em></h1><p class="hero-intro">${note}</p>`,
    `<div class="hero-actions"><a class="button primary" href="#download">下载 Windows 版</a><a class="text-link" href="${r.urls.github}">GitHub 发行说明 ↗</a></div></div>`,
    '<div aria-hidden="true" style="text-align:center"><img src="assets/app-icon.svg" width="210" height="210" alt="" style="max-width:100%;height:auto"></div></div></section>',
    `<section id="changes" class="section wrap"><div class="section-heading"><h2>${r.display} 更新内容</h2></div>${notesHtml(r)}</section>`,
    `<section id="download" class="download-section wrap" aria-label="下载与校验"><div class="section-heading"><h2>下载与校验</h2></div><p>${assetLinks(r)}</p>${hashList(r)}<p><a href="${r.urls.github}">已公开的发行记录</a></p></section>`,
    ...context, '</main>',
    `<footer class="footer on-dark"><div class="wrap footer-inner"><a class="brand" href="./"><img src="assets/app-icon.svg" width="32" height="32" alt="">Stealth</a><nav aria-label="页脚"><a href="history.html">历史版本页面与实机截图</a><a href="${project}/issues">问题反馈</a></nav></div></footer></body></html>`
  ]));
}

function replaceMarked(source, start, end, update) {
  const i = source.indexOf(start), j = source.indexOf(end);
  fixed(i >= 0 && j > i && source.indexOf(start, i + 1) < 0 && source.indexOf(end, j + 1) < 0, 'Missing, duplicated or reversed marker ' + start);
  const previous = source.slice(i + start.length, j).trim();
  const eol = source.includes('\r\n') ? '\r\n' : '\n';
  const content = update(previous).trim().replace(/\r?\n/g, eol);
  return source.slice(0, i + start.length) + eol + content + eol + source.slice(j);
}

function keepNews(previous, r, content) {
  const start = `<!-- stealth-release:${r.version}:start -->`;
  const end = `<!-- stealth-release:${r.version}:end -->`;
  if (previous.includes(start) || previous.includes(end)) return replaceMarked(previous, start, end, () => content);
  return lines([start, content, end, previous].filter(Boolean));
}

function newerVersion(previous, r) {
  const candidate = [...previous.matchAll(/\bRC(\d+)\.(\d+)\.(\d+)(?= \(Preview\)|:start -->)/g)].map(m => m.slice(1).map(BigInt));
  const displayNames = [...previous.matchAll(/(?<![\w.])(\d+\.\d+\.\d+ \(Preview\))/g)].map(match => match[1]);
  for (const [tag, edition] of Object.entries(publicEditions)) {
    if (displayNames.includes(edition.name)) candidate.push(tag.slice(2).split('.').map(BigInt));
  }
  const expected = r.version.slice(2).split('.').map(BigInt);
  return candidate.some(parts => {
    for (let i = 0; i < 3; i++) if (parts[i] !== expected[i]) return parts[i] > expected[i];
    return false;
  });
}

export function guardLiveRelease(version, site, readme) {
  fixed(versionPattern.test(version), 'Invalid target version');
  const title = /<title\b[^>]*>([^<]+)<\/title>/i.exec(site)?.[1];
  fixed(title && /Stealth/i.test(title), 'Cannot identify the live official website');
  let lead;
  replaceMarked(readme, '<!-- public-release:start -->', '<!-- public-release:end -->', text => {
    lead = text.split(/\r?\n/).find(line => line.trim().length > 0);
    return text;
  });
  fixed(lead && /最新公开版本/.test(lead), 'Cannot identify the live README release banner');
  for (const heading of [title, lead]) {
    // Only the public title/banner is authoritative. Later prose can mention other versions.
    fixed(!newerVersion(heading, { version }), 'A newer RC is already public; deployment stopped');
    const names = heading.match(/\bRC\d+\.\d+\.\d+\b/g) ?? [];
    fixed(!heading.includes('RC') || names.length > 0, 'Unrecognized release name in a public header');
    for (const name of names) {
      fixed(versionPattern.test(name) && !newerVersion(name + ' (Preview)', { version }), 'A newer RC is already public; deployment stopped');
    }
  }
}

async function personalPlans(root, r, generated) {
  const byChannel = new Map();
  async function visit(dir, depth) {
    fixed(depth <= 24, 'Personal site source tree is too deep');
    for (const entry of await readdir(dir, { withFileTypes: true })) {
      if (entry.name.startsWith('.') || entry.isSymbolicLink()) continue;
      const file = join(dir, entry.name);
      if (entry.isDirectory()) { if (!['node_modules', 'dist', 'vendor', 'build', 'assets', 'images'].includes(entry.name)) await visit(file, depth + 1); continue; }
      if (!entry.isFile() || !['.astro', '.html', '.xml', '.md', '.mdx'].includes(extname(file)) || (await stat(file)).size > 2_000_000) continue;
      const source = await readFile(file, 'utf8');
      for (const key of ['download', 'news', 'feed']) {
        const start = `<!-- stealth-public:${key}:start -->`, end = `<!-- stealth-public:${key}:end -->`;
        if (!source.includes(start) && !source.includes(end)) continue;
        fixed(!byChannel.has(key), 'Duplicate personal site target for ' + key);
        fixed(key !== 'feed' || extname(file) === '.xml', 'Feed XML markers must be in a real XML template');
        fixed(!source.startsWith('---') || source.indexOf(start) > source.indexOf('\n---', 3) && source.indexOf('\n---', 3) > 0,
          'Release HTML markers cannot be in frontmatter');
        const previous = source.slice(source.indexOf(start), source.indexOf(end));
        fixed(!newerVersion(previous, r), 'Refusing to replace a newer public version: ' + key);
        // Validate both boundaries before planning any change.
        replaceMarked(source, start, end, v => v);
        byChannel.set(key, { file, source, start, end });
      }
    }
  }
  for (const part of ['src', 'public']) {
    const dir = join(root, part);
    if (await exists(dir)) {
      fixed((await lstat(dir)).isDirectory() && !(await lstat(dir)).isSymbolicLink(), 'Unexpected personal site source directory');
      await visit(dir, 0);
    }
  }
  const missing = ['download', 'news', 'feed'].filter(k => !byChannel.has(k));
  if (missing.length) return { status: 'needs-integration', missing, writes: [] };
  const files = new Map();
  for (const [key, m] of byChannel) {
    const source = files.get(m.file)?.text ?? m.source;
    const output = replaceMarked(source, m.start, m.end, prior => key === 'download' ? generated[key] : keepNews(prior, r, generated[key]));
    files.set(m.file, { path: m.file, text: output });
  }
  return { status: 'prepared', missing: [], writes: [...files.values()] };
}

async function exists(path) {
  try { await lstat(path); return true; } catch (e) { if (e.code === 'ENOENT') return false; throw e; }
}

async function atomicText(path, text) {
  if (await exists(path)) {
    const f = await lstat(path);
    fixed(f.isFile() && !f.isSymbolicLink(), 'Refusing to replace a non-regular output: ' + path);
    if (await readFile(path, 'utf8') === text) return;
  }
  await mkdir(dirname(path), { recursive: true });
  const temp = join(dirname(path), '.' + basename(path) + '.' + randomUUID() + '.tmp');
  try { await writeFile(temp, text, { flag: 'wx' }); await rename(temp, path); }
  finally { await rm(temp, { force: true }); }
}

export function archive(html) {
  fixed(/<body\b[^>]*>/i.test(html), 'Official website source is not an HTML page');
  return html.replace(/<body\b[^>]*>/i, match => match + '<aside style="padding:12px;text-align:center">历史网站存档 · 页面中的版本、下载及截图对应当时的公开发行。 <a href="./">返回当前版本</a></aside>');
}

export function verifyChannel(kind, content, r) {
  function check(ok, label) { fixed(ok, kind + ' verification failed: ' + label); }
  if (kind === 'feed') {
    const entries = content.match(/<item\b[^>]*>[\s\S]*?<\/item>/gi) ?? [];
    const matches = entries.filter(i => i.includes('<link>' + r.newsUrl + '</link>'));
    check(matches.length === 1, 'one RSS entry with this release permalink');
    const item = matches[0];
    check(item.includes(r.display) && item.includes('<pubDate>' + r.rssDate + '</pubDate>') && item.includes('>' + r.newsUrl + '</guid>'), 'RSS title, date and GUID');
    return;
  }
  if (kind === 'news') {
    const matches = [...content.matchAll(/<(article|section|li|div)\b[^>]*\bid=["']([^"']+)["'][^>]*>/gi)].filter(m => m[2] === r.anchor);
    check(matches.length === 1, 'one dated announcement');
    const m = matches[0], end = content.indexOf('</' + m[1] + '>', m.index + m[0].length);
    check(end >= 0, 'announcement markup');
    const article = content.slice(m.index, end);
    check(article.includes(r.display) && article.includes(r.urls.github) && article.includes(r.publishedAtUtc) && article.includes(escape(r.changes[0])), 'release note identity and contents');
    return;
  }
  if (kind === 'readme') {
    content = replaceMarked(content, '<!-- public-release:start -->', '<!-- public-release:end -->', v => v)
      .split('<!-- public-release:start -->')[1].split('<!-- public-release:end -->')[0];
  } else check(kind === 'official' || kind === 'personal', 'known release channel');
  check(content.includes(r.display) && content.includes(r.urls.github) && content.includes(r.checksumsUrl), 'display name, release and SHA-256 file');
  for (const a of r.assets) check(content.includes(a.url), a.name);
  const links = [...content.matchAll(/https:\/\/github\.com\/canonliuliang\/StealthWorkspace\/releases\/download\/[^/"'\s)]+\/Stealth-[^/"'\s)]+\.zip/g)].map(m => m[0]);
  check(links.every(link => r.assets.some(a => a.url === link)), 'no conflicting release ZIP links');
  if (kind !== 'readme') {
    check(content.includes(r.publishedAtUtc) && content.includes(escape(r.changes[0])), 'actual publication time and current changes');
    for (const a of r.assets) if (a.sha256) check(content.includes(a.sha256), 'published ' + a.arch + ' digest');
  }
}

async function siteAssets(source, dist) {
  const files = [];
  async function collect(path, name) {
    const entry = await lstat(path);
    fixed(!entry.isSymbolicLink(), 'Unexpected link in reviewed website source: ' + name);
    if (entry.isDirectory()) {
      for (const child of await readdir(path)) await collect(join(path, child), join(name, child));
    } else if (entry.isFile() && (!name.startsWith('assets' + sep) || /\.(?:svg|png|jpg|jpeg|webp|gif|woff2?|ico)$/i.test(name))) {
      files.push({ path: join(dist, name), from: path });
    }
  }
  for (const name of ['assets', 'styles.css', 'app.js', '404.html', '.nojekyll']) await collect(join(source, name), name);
  for (const name of ['app-icon.svg','app-icon.png']) fixed(files.some(f => f.from === join(source, 'assets', name)), 'Missing website branding ' + name);
  return files;
}

async function physical(path) {
  if (await exists(path)) return realpath(path);
  return join(await physical(dirname(path)), basename(path));
}

function containsPath(root, target) {
  const rel = relative(root, target);
  return rel === '' || (!isAbsolute(rel) && rel !== '..' && !rel.startsWith('..' + sep));
}

export async function preparePublicPages(options) {
  const { snapshot, changelog, checksums, materials: output, readme, check = false } = options;
  fixed(snapshot && changelog, 'Provide --snapshot and --changelog');
  fixed(Boolean(options['site-source']) === Boolean(options['site-dist']), 'Use --site-source and --site-dist together');
  fixed(Boolean(options['verify-channel']) === Boolean(options.page), 'Use --verify-channel and --page together');
  const r = makePublicRelease(typeof snapshot === 'string' ? JSON.parse(await readFile(snapshot, 'utf8')) : snapshot, await readFile(changelog, 'utf8'),
    checksums ? await readFile(checksums, 'utf8') : undefined);
  const generated = materials(r);
  if (options['verify-channel']) verifyChannel(options['verify-channel'], await readFile(options.page, 'utf8'), r);
  const writes = [], copies = [];
  const report = { version: r.display, mode: check ? 'check' : 'prepare', changed: 0, stale: [], personal: null };
  const paths = [snapshot, changelog, checksums, output, readme, options['site-source'], options['site-dist'], options['personal-root']].filter(p => typeof p === 'string').map(s => resolve(s));
  fixed(paths.every(p => !p.split(sep).some(segment => segment.toLowerCase() === '.git')), 'Git metadata is never a source or output');
  if (options['site-dist']) {
    const src = await realpath(options['site-source']), dist = await physical(resolve(options['site-dist']));
    fixed(!containsPath(dist, src) && (!containsPath(src, dist) || dist === join(src, 'dist')), 'Use site/dist or a separate directory for the website output');
    const source = await readFile(join(src, 'index.html'), 'utf8');
    if (await exists(join(dist, 'index.html'))) {
      const existing = await readFile(join(dist, 'index.html'), 'utf8');
      fixed(existing === source || existing.includes('name="generator" content="Stealth public pages"'), 'Website output contains an unrelated index');
      if (existing !== source) fixed(!newerVersion(existing.split('</title>')[0], r), 'Refusing to downgrade a newer website');
    }
    const index = officialPage(r, source);
    verifyChannel('official', index, r);
    writes.push({ path: join(dist, 'index.html'), text: index }, { path: join(dist, 'history.html'), text: archive(source) });
    copies.push(...await siteAssets(src, dist));
  }
  if (readme) {
    const source = await readFile(readme, 'utf8');
    const contents = replaceMarked(source, '<!-- public-release:start -->', '<!-- public-release:end -->', old => {
      fixed(!newerVersion(old, r), 'Refusing to downgrade a newer public README');
      return generated.readme;
    });
    verifyChannel('readme', contents, r);
    writes.push({ path: resolve(readme), text: contents });
  }
  if (options['personal-root']) {
    const plan = await personalPlans(await realpath(options['personal-root']), r, generated);
    report.personal = { status: plan.status, missing: plan.missing };
    if (plan.missing.length) fixed(output, 'Provide --materials to recover from an unmarked personal site checkout');
    writes.push(...plan.writes);
  }
  if (output) {
    const folder = await physical(resolve(output));
    const verification = {
      version: r.display, publishedAtUtc: r.publishedAtUtc, commit: r.commit,
      expected: { official: r.urls.official, personal: r.urls.personal, news: r.newsUrl, feed: r.urls.feed },
      assets: r.assets, checksumsUrl: r.checksumsUrl,
      instructions: 'Compare the deployed response bodies with --verify-channel official|personal|news|feed --page <retrieved-file>. A generated or locally built file does not verify a deployed channel.',
      personalIntegration: {
        download: between('download', generated.download), news: between('news', ''), feed: between('feed', ''),
        instructions: 'Add the matching markup boundaries at the real download section, news entries list and RSS channel, or integrate release.json into an existing generator. Preserve earlier announcements and RSS items. An unmarked source tree is left untouched.'
      }
    };
    for (const [name, body] of Object.entries({ 'release.json': JSON.stringify(r, null, 2), 'verification.json': JSON.stringify(verification, null, 2),
      'personal-download.html': generated.download, 'personal-news-entry.html': generated.news, 'personal-feed-item.xml': generated.feed, 'readme-public.md': generated.readme })) {
      writes.push({ path: join(folder, name), text: endLine(body) });
    }
  }
  fixed(writes.length > 0 || check || options['verify-channel'], 'Select --materials, --site-dist, --readme, --personal-root or --check');
  const targets = new Set();
  const protectedInputs = new Set(await Promise.all([snapshot, changelog, checksums].filter(p => typeof p === 'string').map(p => realpath(p))));
  for (const f of [...writes, ...copies]) {
    const actual = await physical(resolve(f.path));
    fixed(!actual.split(sep).some(segment => segment.toLowerCase() === '.git') && !targets.has(actual) && !protectedInputs.has(actual),
      'Protected or overlapping release output: ' + f.path);
    targets.add(actual);
  }
  for (const f of [...writes, ...copies]) {
    const prior = await exists(f.path);
    if (prior) fixed((await lstat(f.path)).isFile() && !(await lstat(f.path)).isSymbolicLink(), 'Invalid output file ' + f.path);
    if (f.text !== undefined) {
      if (prior && await readFile(f.path, 'utf8') === f.text) continue;
      if (!check) await atomicText(f.path, f.text);
    } else {
      const data = await readFile(f.from);
      if (prior && data.equals(await readFile(f.path))) continue;
      if (!check) {
        await mkdir(dirname(f.path), { recursive: true });
        const temp = join(dirname(f.path), '.' + basename(f.path) + '.' + randomUUID() + '.tmp');
        try { await cp(f.from, temp, { errorOnExist: true, force: false }); await rename(temp, f.path); }
        finally { await rm(temp, { force: true }); }
      }
    }
    if (check) report.stale.push(f.path);
    else report.changed++;
  }
  return report;
}

async function main() {
  const parameters = Object.fromEntries(['snapshot', 'changelog', 'checksums', 'site-source', 'site-dist', 'readme', 'personal-root', 'materials', 'verify-channel', 'page', 'guard-version', 'live-site', 'live-readme'].map(k => [k, { type: 'string' }]));
  const { values } = parseArgs({ options: { ...parameters, check: { type: 'boolean' }, help: { type: 'boolean' } } });
  if (values.help) {
    console.log('node tools/public-pages.mjs --snapshot release.json --changelog CHANGELOG.md [--checksums SHA256SUMS.txt] [--site-source website --site-dist output] [--readme README.md] [--personal-root checkout --materials output] [--verify-channel official|personal|news|feed|readme --page retrieved-file] [--check]');
    return;
  }
  if (values['guard-version']) {
    fixed(values['live-site'] && values['live-readme'], 'Provide the current live website and main README response bodies');
    guardLiveRelease(values['guard-version'], await readFile(values['live-site'], 'utf8'), await readFile(values['live-readme'], 'utf8'));
    console.log('The live website and repository banner allow this release.');
    return;
  }
  const result = await preparePublicPages(values);
  console.log(JSON.stringify(result));
  if (result.personal?.status === 'needs-integration') process.exitCode = 3;
  else if (result.stale.length) process.exitCode = 2;
}
if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  try { await main(); } catch (error) { console.error(error.message); process.exitCode = 1; }
}

import { createHash } from 'node:crypto';
import { picture, verifyRemote } from './media.mjs';

const repo = 'canonliuliang/StealthWorkspace';
const releases = 'https://github.com/' + repo + '/releases/';
const raw = 'https://raw.githubusercontent.com/' + repo + '/main/';
const official = 'https://canonliuliang.github.io/StealthWorkspace/';
const personal = 'https://liu-digital-space.pages.dev/work/stealthworkspace/';
const current = 'https://updates.stealthworkspace.win/v1/updates/';
const legacy = 'https://stealth-cloud-sync.stealth-sync-liu.workers.dev/v1/updates/';

function check(ok, reason) {
  if (!ok) throw new Error(reason);
}

async function file(get, url, expected, seek = false) {
  const response = await get(url);
  const sha = createHash('sha256');
  let size = 0, tail = Buffer.alloc(0);
  for await (const bytes of response.body) {
    sha.update(bytes);
    if (seek) {
      size += bytes.length;
      tail = Buffer.concat([tail, bytes.subarray(-8)]).subarray(-8);
    }
  }
  check(sha.digest('hex') === expected, 'Unexpected public file at ' + url);
  if (!seek) return;
  // A host can serve the complete, correct MP4 but silently ignore Range and break seeking.
  const range = (size - tail.length) + '-' + (size - 1);
  const part = await get(url, { Range:'bytes=' + range });
  if (part.status !== 206 || part.headers.get('Content-Range') !== 'bytes ' + range + '/' + size ||
      part.headers.get('Content-Type')?.split(';')[0] !== 'video/mp4') {
    await part.body?.cancel();
    throw new Error('Video seeking unavailable at ' + url);
  }
  check(tail.equals(new Uint8Array(await part.arrayBuffer())), 'Incorrect video range at ' + url);
}

function checkDownloads(text, m) {
  const base = releases + 'download/' + m.version + '/';
  for (const name of Object.keys(m.packages)) {
    if (name !== 'SHA256SUMS.txt') check(text.includes(base + name), 'Missing ' + name);
  }
  check(!text.includes(releases + 'latest'), 'Unpinned download link');
  for (const value of text.split(releases + 'download/').slice(1)) {
    check(value.startsWith(m.version + '/'), 'Mixed release download versions');
  }
}

async function checkDefault(m, get) {
  const latest = await (await get('https://api.github.com/repos/' + repo + '/releases/latest')).json();
  check(latest.tag_name === m.version && latest.prerelease === false, 'GitHub Latest points to ' + latest.tag_name);
  verifyRemote(m,latest);
  checkDownloads(latest.body,m);
  for (const url of [official + '#film', official + 'release/' + m.version + '/' + m.poster,
    releases + 'download/' + m.version + '/' + m.film.name]) {
    check(latest.body.includes(url), 'Missing Release link ' + url);
  }
  await file(get,releases + 'download/' + m.version + '/' + m.film.name,m.film.sha256);
}

async function checkReadmes(m, get) {
  const pictures = new Set();
  for (const doc of ['README.md','README.en.md']) {
    const text = await (await get(raw + doc)).text();
    checkDownloads(text,m);
    for (const anchor of ['', '#film', '#download', '#gallery']) {
      const url = official + anchor;
      check(text.includes('(' + url + ')') || text.includes('href="' + url + '"'),doc + ' missing ' + url);
    }
    for (const name of Object.keys(m.files).filter(f=>f.endsWith('.gif'))) {
      check(text.includes('src="docs/images/' + name + '"'),doc + ' missing ' + name);
    }
    for (const [,name] of text.matchAll(/(?:src|srcset)="docs\/images\/([^"]+)"/g)) {
      check(Object.hasOwn(m.files,name),doc + ' references an unverified image');
      pictures.add(name);
    }
  }
  for (const name of pictures) await file(get,raw + 'docs/images/' + name,m.files[name]);
}

async function checkSite(m, get, portfolio) {
  const site = portfolio ? personal : official;
  const prefix = (portfolio ? '/stealth/' : 'release/') + m.version + '/';
  const html = await (await get(site)).text();
  checkDownloads(html,m);
  if (portfolio) {
    const stream = official + 'release/' + m.version + '/' + m.inline.stream;
    const video = html.match(/<video\b[^>]*>[\s\S]*?<\/video>/)?.[0] || '';
    const sources = [...video.matchAll(/<source\b[^>]*\bsrc="([^"]+)"/g)].map(v=>v[1]);
    check(sources[0] === stream && sources[1] === prefix + m.film.name, 'Unexpected portfolio video sources');
  }
  const names = portfolio ? [m.poster, m.captions.zh, m.captions.en,
    ...['hero','detail','bookmarks','collection'].flatMap(id=>[picture(id),picture(id,true)])]
    : Object.keys(m.files).filter(n=>!n.endsWith('.gif'));
  for (const name of [m.film.name,...names]) {
    const path = prefix + name;
    check(html.includes(path),'Site does not reference ' + path);
    await file(get,new URL(path,site).href,name === m.film.name ? m.film.sha256 : m.files[name],
      !portfolio && name.endsWith('.mp4'));
  }
}

export function checkFeed(m, feed, base = current) {
  check(feed.version === m.version,'Update feed points to ' + feed.version);
  check(feed.releaseUrl === releases + 'tag/' + m.version,'Incorrect update release URL');
  for (const arch of ['win-x64','win-arm64']) {
    const p = feed.packages?.[arch];
    const zip = 'Stealth-' + m.version + '-' + arch + '.zip';
    const setup = 'Stealth-Setup-' + m.version + '-' + arch + '.exe';
    const root = releases + 'download/' + m.version + '/';
    check(p?.url === base + 'download/' + arch && p.installerUrl === base + 'installer/' + arch &&
      p.directUrl === root + zip && p.installerUpstreamUrl === root + setup &&
      p.sha256 === m.packages[zip] && p.installerSha256 === m.packages[setup],
      'Unexpected update package for ' + arch);
  }
}

// All requests use fixed service origins. Never follow a URL supplied by an update manifest.
export async function checkLive(m, send) {
  const get = (url,headers) => send(url, { headers: { 'Cache-Control': 'no-cache', ...headers } });
  const feed = async origin => checkFeed(m,await (await get(origin + 'latest.json')).json(),origin);
  const checks = {
    latest: () => checkDefault(m,get),
    readmes: () => checkReadmes(m,get),
    official: () => checkSite(m,get,false),
    personal: () => checkSite(m,get,true),
    updates: () => feed(current),
    legacyUpdates: () => feed(legacy)
  };
  const results = await Promise.all(Object.entries(checks).map(async ([key, run])=>{
    try {
      await run();
      return [key,{status:'verified'}];
    } catch (err) {
      return [key,{status:'pending',error:err.message}];
    }
  }));
  return Object.fromEntries(results);
}

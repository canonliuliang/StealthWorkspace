import { mkdir, copyFile, readFile, writeFile } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import { join, dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { makePublicRelease, verifyChannel, sourceLinks } from '../../tools/public-pages.mjs';
import { archived, manifest, checkFile, checkLocal, picture } from './media.mjs';

const source = dirname(fileURLToPath(import.meta.url));

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const [dist, snapshot, sums] = process.argv.slice(2);
  if (!dist || !snapshot || !sums) throw Error('Expected the built site, release snapshot and checksums');
  const reviewed = process.env.STEALTH_REVIEWED_ROOT || '.';
  const r = makePublicRelease(JSON.parse(await readFile(snapshot, 'utf8')),
    await readFile(join(reviewed, 'CHANGELOG.md'), 'utf8'), await readFile(sums, 'utf8'));
  if (archived(r.version)) await import('./archive.mjs');
  else {
    const m = await manifest(r.version,r.commit);
    await renderShowcase(r,m,dist,join(dist,'release',r.version,m.film.name));
  }
}

// A local preview can stream the published video. The Pages CLI above always
// requires a downloaded, checksum-verified file and same-origin captions.
export async function renderShowcase(r, m, dist, filmPath) {
  const esc = text => String(text).replace(/[&<>"']/g, ch => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'})[ch]);
  const project = 'https://github.com/canonliuliang/StealthWorkspace';
  const download = project + '/releases/download/' + r.version + '/';
  const base = 'release/' + m.version + '/';
  const dir = join(dist, base);
  await mkdir(dir, {recursive:true});
  const movie = join(dir, m.film.name);
  if (filmPath) {
    await checkFile(filmPath, m.film.sha256);
    if (resolve(movie) !== resolve(filmPath)) await copyFile(filmPath,movie);
  }
  await checkLocal(m, dir);
  // The same reviewed desktop tag can receive later website fixes. Refresh cached scripts
  // and styles on those deploys without changing the product or its release URLs.
  const assets = {};
  for (const kind of ['js','css']) {
    const file = 'showcase.' + kind;
    const contents = (await readFile(join(source,file),'utf8')).replaceAll('\r\n','\n');
    const revision = createHash('sha256').update(contents).digest('hex').slice(0,12);
    await writeFile(join(dir,file),contents);
    assets[kind] = file + '?v=' + revision;
  }

  const scenes = [
    ['bookmarks','私密浏览','常用的网页，一组打开。','把常去的站点存为网站组，一次打开三个标签。收藏夹在网页旁展开，整理链接时仍看得到原来的页面。','三个标签和收藏夹侧栏中的「海岸灵感集」网站组'],
    ['hero','加密收藏','一张右键存，多张一起挑。','网页上右键一张图就能加密收藏。打开「网页收藏」，按格式、名称或尺寸筛选，再勾选想留下的图片。','浏览器的网页收藏面板已选中三幅海景插画'],
    ['preview','大图预览','放大看清，再决定。','预览里能看到图片尺寸和名称。Stealth 会尝试获取允许访问的原图，也能保存页面提供的显示版本。','网页上放大的日落插画和图片尺寸'],
    ['collection','媒体管理','给这次收藏起个名字。','打开刚才保存的三张图，命名为「海岸来信」。以后可以按收藏集打开，也能从已记录的来源网站找回。','媒体库内的「海岸来信」收藏集与三张图片'],
    ['privacy','隐私保护','按下老板键，先锁定。','默认用 Ctrl + Alt + B 隐藏并锁定工作区。也可以选用伪装画面。锁定、结束会话或正常退出后，本机浏览记录、下载记录和网页缓存会被清理。','隐私设置里的老板键与锁定选项'],
    ['lock','独立空间','用不同密码进入不同空间。','使用主密码回到自己的资料。设置独立的诱饵密码后，还可以进入另一个空间，临时收藏和网站数据在锁定时清除。','Stealth 保险箱锁屏和密码输入框'],
    ['cloud','可选同步','留在本机，或带去新电脑。','可以只在本机使用。登录后，先确认哪些收藏夹、网站组和加密媒体要同步。换机解密原有资料仍需要原保险箱主密码。','账号设置中的可选登录、备份和换机入口']
  ];
  const gallery = scenes.map(([name, label, title, text, alt]) => `
    <figure id="shot-${name}" data-scene="${name}">
      <figcaption><h3>${title}</h3><p>${text}</p></figcaption>
      <a class="shot" href="${base + picture(name)}" aria-label="放大查看${label}截图">
        <template><img data-light="${base + picture(name)}" data-dark="${base + picture(name,true)}" src="${base + picture(name)}" alt="${alt}"></template>
        <noscript><picture><source media="(prefers-color-scheme: dark)" srcset="${base + picture(name,true)}">
          <img loading="lazy" fetchpriority="low" src="${base + picture(name)}" alt="${alt}">
        </picture></noscript><span class="zoom" aria-hidden="true"><svg viewBox="0 0 24 24"><path d="M9 4H4v5m11-5h5v5M4 15v5h5m6 0h5v-5"/></svg></span>
      </a>
    </figure>`).join('');
  const nav = scenes.map(([name, label], i) =>
    `<a href="#shot-${name}" data-index="${i}">${label}</a>`).join('');
  const packages = r.assets.map(({arch,name,sha256,url}) => {
    if (m.packages[name] !== sha256) throw Error('ZIP checksum mismatch for ' + name);
    const setup = 'Stealth-Setup-' + m.version + '-win-' + arch + '.exe';
    const arm = arch === 'arm64';
    const platform = arm ? 'ARM64' : 'x64';
    return `<div class="package">
      <div><h3>Windows ${platform}</h3><p>${arm ? '骁龙等 ARM 处理器' : 'Intel 或 AMD 处理器'}</p></div>
      <a class="install" href="${download + setup}" aria-label="安装版 EXE，下载 Windows ${platform}">安装版 <span>EXE</span></a>
      <a class="portable" href="${url}" aria-label="便携版 ZIP，下载 Windows ${platform}">便携版 <span>ZIP</span></a>
    </div>`;
  }).join('');
  const hashes = Object.entries(m.packages).filter(([name]) => /\.(zip|exe)$/.test(name))
    .map(([name,sha])=>`<dt>${name}</dt><dd><code>${sha}</code></dd>`).join('');
  const values = {
    base, project, packages, hashes, gallery, nav, js:assets.js, css:assets.css, sourceLinks:sourceLinks(r), official:r.urls.official,
    version:esc(r.display), date:r.dateLabel, dateTime:r.publishedAtUtc, release:r.urls.github,
    checksums:r.checksumsUrl, allSums:download+'SHA256SUMS-ALL.txt', playerSource:(filmPath ? '' : r.urls.official) + base + m.film.name, mp4:download + m.film.name,
    poster:m.poster, social:m.social, preview:m.preview, zh:m.captions.zh, en:m.captions.en,
    heroLight:m.inline.light, heroDark:m.inline.dark, cover:m.inline.poster, stream:m.inline.stream,
    changes:r.changes.map(note=>'<li>'+esc(note)+'</li>').join(''),
  };
  const html = (await readFile(join(source, 'showcase.html'),'utf8')).replace(/\{\{(\w+)\}\}/g, (_,key) => {
    if (!Object.hasOwn(values, key)) throw Error('Unknown template field ' + key);
    return values[key];
  });
  verifyChannel('official', html, r);
  const ids = [...html.matchAll(/\bid="([^"]+)"/g)].map(m => m[1]);
  if (ids.length !== new Set(ids).size) throw Error('Duplicate section');
  for (const [,href] of html.matchAll(/(?:href|src|poster|srcset|data-src|data-light|data-dark|data-stream)="([^"]+)"/g)) {
    if (href.startsWith('#') && !ids.includes(href.slice(1))) throw Error('Broken anchor ' + href);
    if (/^(https:|#)/.test(href)) continue;
    if (!href.startsWith(base) && href !== 'history.html') throw Error('Unversioned resource ' + href);
    await readFile(join(dist,href.replace(/\?v=[a-f0-9]{12}$/, '')));
  }
  await writeFile(join(dist,'index.html'),html);
}

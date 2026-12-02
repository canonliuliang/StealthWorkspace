import { copyFile, mkdir, readFile, writeFile } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const [dist, snapshot, sums] = process.argv.slice(2);
if (!dist || !snapshot || !sums) throw Error('Expected the generated site directory, release snapshot and public checksums.');
const source = dirname(fileURLToPath(import.meta.url));
const { makePublicRelease, verifyChannel, sourceLinks } = await import(pathToFileURL(resolve('tools/public-pages.mjs')).href);
const r = makePublicRelease(JSON.parse(await readFile(snapshot, 'utf8')), await readFile(join(process.env.STEALTH_REVIEWED_ROOT ?? '.', 'CHANGELOG.md'), 'utf8'), await readFile(sums, 'utf8'));
const previous = await readFile(join(dist, 'index.html'), 'utf8');
const project = 'https://github.com/canonliuliang/StealthWorkspace';
const esc = text => String(text).replace(/[&<>"']/g, ch => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'})[ch]);
const hasFilm = r.version === 'RC1.0.0';
const workspaceRelease = Number(r.version.slice(2).split('.')[0]) >= 3;
const film = `<section id="film" class="film"><div class="shell film-grid"><div><p class="eyebrow">产品短片 · 40 秒</p><h2>把喜欢的留下</h2><p>三张网页图片，从选择、加密保存到锁定工作空间。</p><p class="film-credit">拍摄版本 RC1.0.0</p></div><video controls playsinline preload="none" poster="release/film-poster.jpg" width="1920" height="1080" aria-label="把喜欢的留下，40 秒产品短片" src="Stealth-RC1.0.0-Fluent-1080p60.mp4"></video></div></section>`;
const values = {
  sourceLinks:sourceLinks(r),
  headline:workspaceRelease ? '网站组与加密文件夹' : '从网页选图，<br>存进加密库。',
  introduction:workspaceRelease ? '一键打开一组常用网站，用文件夹整理加密图片和文件。站点权限和收藏管理都可以使用 Windows 原生控件操作。' : '边浏览边挑选图片，将原图或页面提供的版本加密保存到本机收藏集。',
  official:r.urls.official, project, github:r.urls.github, version:esc(r.display), date:r.dateLabel, dateTime:r.publishedAtUtc, checksums:r.checksumsUrl,
  install:project+'/blob/main/docs/INSTALL.md', privacy:project+'/blob/main/docs/PRIVACY.md',
  film:hasFilm ? film : '', filmLink:hasFilm ? '<a class="watch" href="#film">看 40 秒短片</a>' : '', filmNav:hasFilm ? '<a href="#film">短片</a>' : '',
  downloads:r.assets.map(a => `<a class="package" href="${esc(a.url)}"><span><strong>Windows ${a.arch === 'arm64' ? 'ARM64' : 'x64'}</strong><small>${a.arch === 'arm64' ? '骁龙等 ARM 处理器' : 'Intel 与 AMD 处理器'}</small></span><span class="package-action">下载 ZIP</span></a>`).join('\n'),
  hashes:r.assets.map(a=>`<div><dt>${esc(a.arch)}</dt><dd><code>${esc(a.sha256)}</code></dd></div>`).join('\n'),
  changes:r.changes.map(note=>'<li>'+esc(note)+'</li>').join('\n'),
  faq:previous.match(/<section class="faq\s[^>]*>[\s\S]*?<div class="faq-list">([\s\S]*?)<\/div>/)?.[1] ?? ''
};
const html=(await readFile(join(source,'page.html'),'utf8')).replace(/\{\{(\w+)\}\}/g, (_,key)=>{
  if (!Object.hasOwn(values,key)) throw Error('Unknown page field '+key);
  return values[key];
});
verifyChannel('official', html, r);
await mkdir(join(dist,'release'), {recursive:true});
for (const file of ['site.css','rc100-preview-light.webp','rc100-preview-dark.webp','rc100-preview-light-detail.webp','rc100-preview-dark-detail.webp','rc100-collection-light.webp','rc100-collection-dark.webp', ...(hasFilm?['film-poster.jpg']:[])]) {
  await copyFile(join(source,file),join(dist,'release',file));
}
await writeFile(join(dist,'index.html'),html);

// Archived HTML comes from the immutable desktop tag. Keep its links and
// historic product content while removing the old decorative link glyphs.
for (const file of ['history.html', '404.html']) {
  const path = join(dist, file);
  const previous = await readFile(path, 'utf8');
  const updated = previous.replace(/ ?<span(?: class="download-arrow")? aria-hidden="true">[↗↓→]<\/span>|[ \t]+[↗↓→](?=<\/a>)/gu, '');
  if (updated !== previous) await writeFile(path, updated);
}

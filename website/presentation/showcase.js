'use strict';

const $ = selector => document.querySelector(selector);
const all = selector => [...document.querySelectorAll(selector)];
const movie = $('#movie');
const play = $('#film-play');
const statusLine = $('#video-status');
const chapters = all('[data-at]');
const preview = $('#preview');
const toggle = $('#preview-toggle');
const quality = $('#quality');
const original = movie.getAttribute('src');
const reduced = matchMedia('(prefers-reduced-motion: reduce)');
const network = navigator.connection;
let visible = false;
let manual;
let waiting;
let pendingSeek;
let playbackRequested = false;

function slowConnection() {
  return network?.saveData || /^(slow-)?2g$/.test(network?.effectiveType) ||
    (network?.downlink > 0 && network.downlink < .8);
}

function renderToggle() {
  toggle.querySelector('span').textContent = preview.paused ? '播放预览' : '暂停预览';
  toggle.querySelector('path').setAttribute('d', preview.paused ? 'm7 4 12 8-12 8z' : 'M8 5v14M16 5v14');
}

function previewAllowed() {
  return manual ?? !(reduced.matches || slowConnection());
}

function syncPreview() {
  if (!visible || document.hidden || !movie.paused || !previewAllowed()) {
    preview.pause();
    if (!previewAllowed() && manual !== false) preview.classList.remove('ready');
    return;
  }
  if (!preview.hasAttribute('src')) preview.src = preview.dataset.src;
  preview.muted = true;
  preview.play().catch(error => {
    if (error.name !== 'AbortError') {
      manual = false;
      preview.classList.remove('ready');
      renderToggle();
    }
  });
}

toggle.hidden = false;
toggle.addEventListener('click', () => {
  manual = preview.paused;
  if (manual) movie.pause();
  syncPreview();
});
preview.addEventListener('playing', () => {
  preview.classList.add('ready');
  renderToggle();
});
preview.addEventListener('pause', renderToggle);
preview.addEventListener('error', () => {
  preview.classList.remove('ready');
  toggle.hidden = true;
});
preview.addEventListener('play', renderToggle);
function positionTeaser(time) {
  preview.classList.toggle('panel', time >= 5.7);
}
if ('requestVideoFrameCallback' in preview) {
  const crop = (_,frame) => {
    positionTeaser(frame.mediaTime);
    preview.requestVideoFrameCallback(crop);
  };
  preview.requestVideoFrameCallback(crop);
} else preview.addEventListener('timeupdate', () => positionTeaser(preview.currentTime));
reduced.addEventListener('change', () => {
  if (manual !== false) manual = undefined;
  syncPreview();
});
network?.addEventListener?.('change', syncPreview);
document.addEventListener('visibilitychange',syncPreview);
if ('IntersectionObserver' in window) {
  new IntersectionObserver(([entry]) => {
    visible = entry.isIntersecting && entry.intersectionRatio >= .15;
    syncPreview();
  }, {threshold:[0,.15]}).observe(preview);
} else {
  visible = true;
  syncPreview();
}

function videoNotice(message) {
  clearTimeout(waiting);
  statusLine.textContent = message;
}
function start(at) {
  playbackRequested = true;
  const requestedSource = movie.getAttribute('src');
  if (at !== undefined) {
    if (movie.readyState >= 1) movie.currentTime = at;
    else pendingSeek = at;
  }
  movie.play().catch(error => {
    if (error.name !== 'AbortError' && movie.getAttribute('src') === requestedSource) {
      play.hidden = false;
      videoNotice('未能播放，请用播放器重试，或选择「下载原片」。');
    }
  });
}
movie.addEventListener('loadedmetadata', () => {
  if (pendingSeek !== undefined) movie.currentTime = pendingSeek;
  pendingSeek = undefined;
});
// Only pick a source before playback or on an explicit change. A fluctuating link
// must not reset the viewer's position or keep switching streams mid-chapter.
function setStream(compact, resume = !movie.paused && !movie.ended) {
  const position = movie.ended ? 0 : pendingSeek ?? movie.currentTime;
  const modes = Array.from(movie.textTracks, track => track.mode);
  quality.setAttribute('aria-pressed',String(compact));
  movie.src = compact ? movie.dataset.stream : original;
  pendingSeek = position > 0 ? position : undefined;
  for (const [i, mode] of modes.entries()) movie.textTracks[i].mode = mode;
  if (resume) start();
  else if (position > 0) {
    movie.preload = 'metadata';
    play.hidden = false;
  }
}
if (movie.dataset.stream) {
  quality.hidden = false;
  if (location.protocol !== 'file:' && (slowConnection() || network?.effectiveType === '3g' ||
    (network?.downlink > 0 && network.downlink < 2.5))) setStream(true);
  quality.addEventListener('click', () => setStream(quality.getAttribute('aria-pressed') !== 'true'));
}
movie.addEventListener('play', () => {
  playbackRequested = true;
  play.hidden = true;
  preview.pause();
});
movie.addEventListener('waiting', () => {
  clearTimeout(waiting);
  waiting = setTimeout(() => videoNotice('正在缓冲，可以先阅读下方的演示内容。'),2200);
});
movie.addEventListener('playing', () => videoNotice(''));
movie.addEventListener('error', () => {
  if (quality.getAttribute('aria-pressed') === 'true') {
    quality.hidden = true;
    setStream(false, playbackRequested);
    return;
  }
  videoNotice('影片暂时无法加载。可以下载原片，或阅读下方的演示内容。');
});
movie.addEventListener('pause', () => {
  if (movie.paused && !movie.error) playbackRequested = false;
  clearTimeout(waiting);
  syncPreview();
});
movie.addEventListener('ended', () => {
  play.hidden = false;
  syncPreview();
});
movie.addEventListener('timeupdate', () => {
  const which = chapters.filter(button => Number(button.dataset.at) <= movie.currentTime).at(-1);
  for (const button of chapters) {
    if (button === which && movie.currentTime < 35) button.setAttribute('aria-current','time');
    else button.removeAttribute('aria-current');
  }
});
play.hidden = false;
play.addEventListener('click', () => { start(); movie.focus({preventScroll:true}); });
for (const link of all('[data-play]')) link.addEventListener('click', event => {
  if (!event.metaKey && !event.ctrlKey && !event.shiftKey && !event.altKey) start();
});
for (const chapter of chapters) chapter.addEventListener('click', () => {
  start(Number(chapter.dataset.at));
  const rect = movie.getBoundingClientRect();
  if (rect.top < 0 || rect.bottom > innerHeight) movie.scrollIntoView({block:'center'});
});

const slides = all('[data-scene]');
const index = all('[data-index]');
const modes = all('[data-mode]');
const system = matchMedia('(prefers-color-scheme: dark)');
const viewer = $('#zoom');
const full = $('.full-shot');
const photo = full.querySelector('img');
const actual = $('#actual');
let theme;
let selected = 0;
function magnify(zoom) {
  full.classList.toggle('actual',zoom);
  actual.textContent = zoom ? '适应窗口' : '原始大小';
  full.scrollTo(0,0);
}
function fillViewer() {
  const img = slides[selected].querySelector('img');
  $('#shot-title').textContent = index[selected].textContent + ' · ' + (selected + 1) + ' / ' + slides.length;
  photo.alt = img.alt;
  photo.src = img.src;
  magnify(false);
}
function loadShot(slide, mode) {
  const template = slide.querySelector('template');
  const img = template ? template.content.querySelector('img') : slide.querySelector('img');
  const path = img.dataset[mode];
  if (img.getAttribute('src') !== path) img.src = path;
  if (template) template.replaceWith(img);
  slide.querySelector('a').href = path;
}
function show(n, load = true) {
  selected = (n + slides.length) % slides.length;
  const mode = theme || (system.matches ? 'dark' : 'light');
  for (const btn of modes) btn.setAttribute('aria-pressed',String(btn.dataset.mode === mode));
  slides.forEach((slide,i) => {
    slide.hidden = i !== selected;
    if (slide.hidden) {
      index[i].removeAttribute('aria-current');
      return;
    }
    index[i].setAttribute('aria-current','true');
    if (load) loadShot(slide, mode);
  });
  if (viewer.open) fillViewer();
}
function hashScene() {
  const pos = slides.findIndex(s => '#' + s.id === location.hash);
  if (pos >= 0) {
    show(pos);
    $('#gallery').scrollIntoView();
  }
}
$('.mode').hidden = false;
system.addEventListener('change', () => show(selected, !!slides[selected].querySelector('img')));
for (const btn of modes) btn.addEventListener('click', () => {
  theme = btn.dataset.mode;
  show(selected);
});
index.forEach((a,i) => a.addEventListener('click', e => {
  if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
  e.preventDefault();
  show(i);
  if (location.protocol !== 'file:') history.replaceState(null,'',a.hash);
}));
if (viewer.showModal) {
  for (const link of all('.shot')) link.addEventListener('click', e => {
    if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
    e.preventDefault();
    show(selected);
    fillViewer();
    viewer.showModal();
  });
  $('#close').addEventListener('click', () => viewer.close());
  viewer.addEventListener('keydown', event => {
    if (full.classList.contains('actual')) return;
    if (event.key === 'ArrowRight') show(selected+1);
    if (event.key === 'ArrowLeft') show(selected-1);
  });
  viewer.addEventListener('click', e => {
    const rect = viewer.getBoundingClientRect();
    if (e.target === viewer && (e.clientX < rect.left || e.clientX > rect.right ||
        e.clientY < rect.top || e.clientY > rect.bottom)) viewer.close();
  });
  viewer.addEventListener('close', () => {
    if (location.protocol !== 'file:') history.replaceState(null,'',index[selected].hash);
    slides[selected].querySelector('.shot').focus({preventScroll:true});
  });
  for (const button of all('[data-step]')) button.addEventListener('click', () => show(selected+Number(button.dataset.step)));
  for (const button of [photo,actual]) button.addEventListener('click', () => magnify(!full.classList.contains('actual')));
}
// Native lazy loading may still fetch a 2K screenshot over a screen ahead.
// Leave the connection free for the hero. Deep links and keyboard input load immediately.
show(0, !('IntersectionObserver' in window));
if ('IntersectionObserver' in window) {
  new IntersectionObserver(([entry], observer) => {
    if (!entry.isIntersecting) return;
    observer.disconnect();
    if (slides[selected].querySelector('template')) show(selected);
  }, {rootMargin:'360px 0px'}).observe($('.slides'));
}
hashScene();
window.addEventListener('hashchange',hashScene);

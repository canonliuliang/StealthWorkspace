// Stealth identity artwork. Measurements use the visible 60-unit plate as the reference.
(() => {
  const colors = {
    graphite: [
      ['025','F8FBFA'], ['050','F0F5F4'], ['100','E3EBE9'], ['200','C9D7D4'],
      ['300','A7BAB6'], ['400','829B96'], ['500','607A75'], ['600','48635D'],
      ['700','354E48'], ['800','263D37'], ['900','152622'], ['950','0C1715']
    ],
    jade: [
      ['025','F2FCF9'], ['050','E1F8F1'], ['100','C4F0E4'], ['200','91E5CD'],
      ['300','60D1B4'], ['400','32B699'], ['500','14967E'], ['600','087963'],
      ['700','07634F'], ['800','074D40'], ['900','09392F'], ['950','06261F']
    ],
    signature: {plate:'152622',cut:'91E5CD',word:'142C29',inverse:'E4FBF5'},
    paper: {mist:'D8F4F2',ice:'E0F6F5',night:'102320',pine:'183732',white:'FFFFFF'},
    // Text comes first. Values refer to the ramps, or to named signature/paper inks.
    pairs: {
      light: [['标准字标','word','mist'], ['图形与底板','cut','plate'],
        ['正文','G900','G025'], ['辅助文字','G600','G025'], ['强调文字','J700','J050'], ['深青玉底字','white','J600']],
      dark: [['反色字标','inverse','pine'], ['图形与底板','plate','cut'],
        ['正文','G050','G950'], ['辅助文字','G300','G950'], ['强调文字','J200','J950'], ['青玉底字','plate','cut']]
    }
  };
  const type = {
    families: {
      hans: ['Microsoft YaHei UI','Microsoft YaHei','PingFang SC','Noto Sans SC'],
      latin: ['Segoe UI Variable Text','Segoe UI','Arial'],
      display: ['Segoe UI Variable Display','Segoe UI','Arial'],
      mono: ['Cascadia Mono','Consolas','Menlo']
    },
    // [name, size, line height, weight, Latin tracking in em]
    roles: {
      headline:['展示标题',36,48,600,-0.024], title:['标题',28,38,600,-0.018],
      subtitle:['小标题',20,30,600,-0.01], lead:['导语',18,30,400,0],
      reading:['长文',16,28,400,0], body:['正文',14,22,400,0],
      note:['注释',13,20,400,0], numbers:['数值',14,22,400,0]
    }
  };
  const geometry = {width:200,height:60,plate:60,gap:20,wordWidth:120,
    clearSpace:20,minWidth:120,minMark:16,wordTop:15.4,base:45};
  const palette = {...colors.signature,...colors.paper};
  for (const [key, ramp] of [['G',colors.graphite],['J',colors.jade]]) {
    for (const [grade, hex] of ramp) palette[key+grade] = hex;
  }
  const ink = name => '#' + palette[name];
  const aperture = [
    'M320 224H704Q752 224 752 272V368H416V480H272V272Q272 224 320 224Z',
    'M704 800H320Q272 800 272 752V656H608V544H752V752Q752 800 704 800Z'
  ];
  // Original drawn lettering. The two t's share one outline. e and a use even-odd counters.
  const letters = {
    S:'M99.5 20.1L96.8 24.65C94.4 23.35 92.05 22.7 89.75 22.7C87.23 22.7 85.93 23.58 85.93 25.06C85.93 26.63 87.18 27.22 91.64 28.45C97.62 30.09 100.4 32.32 100.4 36.72C100.4 42.1 96.23 45.5 89.96 45.5C86.07 45.5 82.69 44.48 80 42.65L82.62 37.96C85.09 39.58 87.57 40.31 90.15 40.31C92.91 40.31 94.38 39.43 94.38 37.74C94.38 36.15 93.25 35.47 88.77 34.25C82.99 32.69 80.12 30.67 80.12 26.04C80.12 21.06 84.13 17.55 90 17.55C93.72 17.55 96.84 18.48 99.5 20.1Z',
    t:'M0 25.85H2.73V21.58L8.33 19.94V25.85H13.18V30.26H8.33V38.17Q8.33 40.76 10.68 40.76Q12 40.76 13.02 40.19L13.88 44.39Q12.02 45.5 9.13 45.5C4.92 45.5 2.73 43.22 2.73 38.96V30.26H0Z',
    e:'M134.19 36.93H120.52C120.92 39.79 122.72 41.18 125.72 41.18C127.92 41.18 129.61 40.57 131.38 39.27L133.7 42.92C131.46 44.68 128.66 45.5 125.24 45.5C118.86 45.5 114.94 41.73 114.94 35.55C114.94 29.63 119.02 25.38 124.85 25.38C130.74 25.38 134.24 29.28 134.24 35.23Q134.24 36.03 134.19 36.93ZM120.56 33.44H128.83C128.55 30.91 127.16 29.5 124.84 29.5C122.47 29.5 121.06 30.88 120.56 33.44Z',
    a:'M136.07 28.23C138.22 26.43 141.16 25.38 144.59 25.38C150.19 25.38 153.12 28.28 153.12 33.54V45H147.79L147.65 42.71C146.31 44.55 144.28 45.5 141.45 45.5C137.32 45.5 134.86 43.09 134.86 39.52C134.86 35.7 137.81 33.75 143.18 33.38L147.61 33.07V32.85C147.61 30.74 146.32 29.78 143.87 29.78C141.72 29.78 139.78 30.51 138.28 31.72ZM147.61 36.52L144 36.84C141.51 37.07 140.38 37.81 140.38 39.19C140.38 40.61 141.39 41.37 143.13 41.37C145.66 41.37 147.61 39.78 147.61 37.41Z',
    l:'M156.25 15.4H161.92V45H156.25Z',
    h:'M180.08 15.4H185.75V28.22C187.17 26.33 189.28 25.38 192.03 25.38C196.82 25.38 199.6 28.29 199.6 33.64V45H193.92V34.33C193.92 31.75 192.78 30.38 190.45 30.38C187.71 30.38 185.75 32.28 185.75 35.54V45H180.08Z'
  };
  function logo(variant = 'light', part = 'full') {
    const reverse = variant === 'dark', mono = ['black','white'].includes(variant);
    const single = variant === 'white' ? '#FFFFFF' : '#000000';
    const c = mono ? single : ink(reverse ? 'cut' : 'plate');
    const w = mono ? single : ink(reverse ? 'inverse' : 'word');
    const matrix = 'scale(0.06696428571428571) translate(-64 -64)';
    // Keep the same circular corner arcs as the master in both mono and colour variants.
    const shape = 'M272 64H752A208 208 0 0 1 960 272V752A208 208 0 0 1 752 960H272A208 208 0 0 1 64 752V272A208 208 0 0 1 272 64Z';
    const cuts = aperture.join(' ');
    const plate = mono ? `<path fill="${single}" fill-rule="evenodd" d="${shape} ${cuts}"/>` :
      `<rect x="64" y="64" width="896" height="896" rx="208" fill="${c}"/><path fill="${ink(reverse ? 'plate' : 'cut')}" d="${cuts}"/>`;
    const glyphs = [['S'],['t',100.7],['e'],['a'],['l'],['t',164.1],['h']].map(([key,dx])=>
      `<path${dx ? ` transform="translate(${dx} 0)"` : ''} d="${letters[key]}"/>`).join('');
    const viewBox = {full:'0 0 200 60', mark:'0 0 60 60', word:'79 14 122 33'}[part];
    return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="${viewBox}" role="img" aria-label="Stealth">${part==='word'?'':`<g transform="${matrix}">${plate}</g>`}${part==='mark'?'':`<g fill="${w}" fill-rule="evenodd">${glyphs}</g>`}</svg>`;
  }
  function contrast(first, second) {
    function Y(name) {
      return palette[name].match(/../g).map(pair=>parseInt(pair,16)/255)
        .map(c=>c<=.04045?c/12.92:((c+.055)/1.055)**2.4)
        .reduce((sum,n,i)=>sum+n*[.2126,.7152,.0722][i],0);
    }
    const a=Y(first),b=Y(second);
    return (Math.max(a,b)+.05)/(Math.min(a,b)+.05);
  }
  globalThis.StealthIdentity = {colors, geometry, type, palette, ink, logo, contrast};
})();

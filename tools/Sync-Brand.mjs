// Run with --write to regenerate, or without arguments to check for drift.
// No build-time JS dependency: Windows packages consume the checked-in XAML.
import { readFileSync, writeFileSync } from 'node:fs';
import assert from 'node:assert/strict';
import '../docs/design/brand/identity.js';

const { colors, type, geometry: g, logo, ink, contrast } = globalThis.StealthIdentity;
const root = new URL('../', import.meta.url);
const emit = (file, value) => {
  const target = new URL(file, root);
  const normalized = value.trim()+'\n';
  if (process.argv.includes('--write')) writeFileSync(target, normalized);
  else assert.equal(readFileSync(target,'utf8').replaceAll('\r\n','\n')===normalized,true,
    file+' is out of date. Run node tools/Sync-Brand.mjs --write');
};
const generated = '<!-- Generated from docs/design/brand/identity.js by tools/Sync-Brand.mjs. -->';
const ramp = Object.fromEntries([['G','graphite'],['J','jade']].flatMap(([k,name])=>
  colors[name].map(([level])=>[k+level, 'Stealth'+(k==='G'?'Graphite':'Jade')+level])));
const colorKey = name => ramp[name] || 'Stealth'+name[0].toUpperCase()+name.slice(1);
const palette = [...Object.keys(ramp),...Object.keys(colors.signature),...Object.keys(colors.paper)];
const colorsXaml = palette.map(name=>'    <Color x:Key="'+colorKey(name)+'">'+ink(name)+'</Color>').join('\n');
const family = {
  Body: [...type.families.latin,...type.families.hans],
  Heading: [...type.families.display,'Noto Sans SC',...type.families.hans.slice(0,3)],
  Mono: [...type.families.mono,...type.families.hans,...type.families.latin]
};
const font = (key,stack) => '    <FontFamily x:Key="'+key+'">'+stack.join(', ')+'</FontFamily>';
const text = [
  font('ContentControlThemeFontFamily',family.Body),
  ...Object.entries(family).map(([name,stack])=>font('Stealth'+name+'Font',stack))
];
for (const [key,[,size,height,weight,tracking]] of Object.entries(type.roles)) {
  const name='Stealth'+key[0].toUpperCase()+key.slice(1);
  const face=key==='numbers'?'Mono':weight===600?'Heading':'Body';
  text.push(`    <x:Double x:Key="${name}Size">${size}</x:Double>
    <Style x:Key="${name}Style" TargetType="TextBlock">
        <Setter Property="FontFamily" Value="{StaticResource Stealth${face}Font}"/>
        <Setter Property="FontSize" Value="{StaticResource ${name}Size}"/>
        <Setter Property="FontWeight" Value="${weight===600?'SemiBold':'Normal'}"/>
        <Setter Property="LineStackingStrategy" Value="MaxHeight"/>
        <Setter Property="LineHeight" Value="${height}"/>
    </Style>`);
  // Use the Latin override only for a fully Latin heading. Do not track Chinese text.
  if (tracking) text.push(`    <Style x:Key="${name}LatinStyle" TargetType="TextBlock" BasedOn="{StaticResource ${name}Style}">
        <Setter Property="CharacterSpacing" Value="${Math.round(1000*tracking)}"/>
    </Style>`);
}
for (const [key,role] of Object.entries({ControlContentThemeFontSize:'body',ContentControlFontSize:'body',
  BodyTextBlockFontSize:'body',BodyStrongTextBlockFontSize:'body',CaptionTextBlockFontSize:'note',
  ToolTipContentThemeFontSize:'note',TabViewItemHeaderFontSize:'note',SubtitleTextBlockFontSize:'subtitle',
  TitleTextBlockFontSize:'title',TitleLargeTextBlockFontSize:'headline'})) {
  text.push('    <x:Double x:Key="'+key+'">'+type.roles[role][1]+'</x:Double>');
}

// Light, Dark, system color in HighContrast. Omitted third entries intentionally
// defer to native WinUI HighContrast resources for built-in control templates.
const tokens={
  WorkspaceChromeBrush:['G050','night','Window'],
  LockPanelBrush:['white','plate','Window'],
  WorkspaceMarkPlateBrush:['plate','cut','WindowText'],
  WorkspaceMarkInkBrush:['cut','plate','Transparent'],
  WorkspaceWordBrush:['word','inverse','WindowText'],
  StealthCanvasBrush:['G025','G950','Window'],
  StealthSurfaceBrush:['white','G900','Window'],
  StealthBrandBrush:['J700','J200','WindowText'],
  StealthOnBrandBrush:['white','G900','Window'],
  StealthBrandSubtleBrush:['J050','J950','Window'],
  StealthFocusBrush:['J600','J200','Highlight'],
  StealthSelectedBrush:['J050','J900','Highlight'],
  StealthSelectedHoverBrush:['J100','J800','Highlight'],
  StealthPreviewLightBrush:['mist','mist','Window'],
  StealthPreviewDarkBrush:['pine','pine','Window'],
  StealthPreviewSystemBrush:['G100','G800','Window'],
  StealthGraphicBrush:['J200','J800','WindowText'],
  StealthGraphicEdgeBrush:['J600','J200','WindowText'],
  LayerFillColorDefaultBrush:['G025','G950'],
  LayerFillColorAltBrush:['white','G900'],
  CardBackgroundFillColorDefaultBrush:['white','G900'],
  CardBackgroundFillColorSecondaryBrush:['G050','G800'],
  CardStrokeColorDefaultBrush:['G100','G800'],
  DividerStrokeColorDefaultBrush:['G100','G800'],
  ControlStrokeColorDefaultBrush:['G200','G700'],
  ControlStrokeColorSecondaryBrush:['G300','G600'],
  ControlStrongStrokeColorDefaultBrush:['G500','G400'],
  TextFillColorPrimaryBrush:['G900','G050'],
  TextFillColorSecondaryBrush:['G600','G300'],
  TextFillColorTertiaryBrush:['G600','G300'],
  TextFillColorDisabledBrush:['G500','G400'],
  AccentFillColorDefaultBrush:['J600','J200'],
  AccentFillColorSecondaryBrush:['J700','J100'],
  AccentFillColorTertiaryBrush:['J800','J300'],
  AccentTextFillColorPrimaryBrush:['J700','J200'],
  AccentTextFillColorSecondaryBrush:['J800','J100'],
  AccentTextFillColorTertiaryBrush:['J700','J300'],
  TextOnAccentFillColorPrimaryBrush:['white','G900'],
  TextOnAccentFillColorSecondaryBrush:['white','G900'],
  TextOnAccentFillColorDisabledBrush:['white','G950'],
  MenuFlyoutPresenterBackground:['white','G900'],
  MenuFlyoutPresenterBorderBrush:['G200','G700'],
  MenuFlyoutItemBackgroundPointerOver:['G050','G800'],
  MenuFlyoutItemBackgroundPressed:['G100','G700'],
  ButtonBackgroundPointerOver:['G050','G800'],
  ButtonBackgroundPressed:['G100','G700'],
  SubtleFillColorSecondaryBrush:['G100','G800'],
  SubtleFillColorTertiaryBrush:['G200','G700'],
  TextControlBorderBrushFocused:['J600','J200'],
  ListViewItemBackgroundSelected:['J050','J900'],
  ListViewItemBackgroundSelectedPointerOver:['J100','J800'],
};
const fill = (name,c) => {
  const value=c==='Transparent'?c:palette.includes(c)?ink(c):'{ThemeResource SystemColor'+c+'Color}';
  return `            <SolidColorBrush x:Key="${name}" Color="${value}"/>`;
};
const backgrounds={
  LockBackdropBrush:[['mist','ice'],['night','pine']],
  LockFoldBrush:[['J100','mist'],['J900','pine']],
  LockEdgeBrush:[['G025','ice'],['G950','night']],
  StealthHeroBrush:[['mist','ice'],['night','pine']]
};
const themes=['Light','Dark','HighContrast'].map((theme,i)=>{
  const brushes=Object.entries(tokens).filter(([,pair])=>pair[i]).map(([key,pair])=>fill(key,pair[i]));
  for (const [name,scale] of Object.entries(backgrounds)) {
    if(i===2) brushes.push(fill(name,/Fold|Edge/.test(name)?'Transparent':'Window'));
    else brushes.push(`            <LinearGradientBrush x:Key="${name}" StartPoint="0,0" EndPoint="1,0.4">
                <GradientStop Color="${ink(scale[i][0])}" Offset="0"/>
                <GradientStop Color="${ink(scale[i][1])}" Offset="1"/>
            </LinearGradientBrush>`);
  }
  return `        <ResourceDictionary x:Key="${theme}">
${brushes.join('\n')}
        </ResourceDictionary>`;
});
const accents=['J600','J300','J200','J100','J700','J800','J900'].map((name,i)=>
  '    <Color x:Key="SystemAccentColor'+(['','Light1','Light2','Light3','Dark1','Dark2','Dark3'][i])+'">'+ink(name)+'</Color>');
// Parse only the SVG vocabulary emitted by the checked-in identity. Paths stay in
// master coordinates. The even-odd plate leaves a genuine knockout in HC.
function template(part,key) {
  const svg=logo('light',part);
  const [,scale,x,y]=svg.match(/scale\(([\d.]+)\) translate\((-?\d+) (-?\d+)\)/);
  const [,cut]=svg.match(/<path fill="[^"]+" d="([^"]+)"/);
  const [,outer]=logo('black','mark').match(/fill-rule="evenodd" d="([^"]+)"/);
  assert.ok(outer.endsWith(cut));
  const letters=[...svg.matchAll(/<path(?: transform="translate\(([\d.]+) 0\)")? d="([^"]+)"\/>/g)];
  assert.equal(letters.length,part==='full'?7:0);
  const glyphs=letters.map(([,dx,d])=>`                <Path${dx?' Canvas.Left="'+dx+'"':''} Stretch="None" Fill="{ThemeResource WorkspaceWordBrush}" Data="F0 ${d}"/>`);
  return `    <ControlTemplate x:Key="${key}" TargetType="ContentControl">
        <Viewbox Stretch="Uniform" IsHitTestVisible="False" HighContrastAdjustment="None">
            <Canvas Width="${part==='full'?g.width:g.plate}" Height="${g.height}" UseLayoutRounding="False">
                <Canvas Width="1024" Height="1024">
                    <Canvas.RenderTransform>
                        <MatrixTransform Matrix="${scale},0,0,${scale},${scale*x},${scale*y}"/>
                    </Canvas.RenderTransform>
                    <Path Stretch="None" Fill="{ThemeResource WorkspaceMarkPlateBrush}" Data="F0 ${outer}"/>
                    <Path Stretch="None" Fill="{ThemeResource WorkspaceMarkInkBrush}" Data="${cut}"/>
                </Canvas>
${glyphs.join('\n')}
            </Canvas>
        </Viewbox>
    </ControlTemplate>`;
}
assert.equal(Object.keys(ramp).length,24);
assert.equal(g.plate+g.gap+g.wordWidth,g.width);
for (const i of [0,1]) {
  for (const [a,b] of [['TextFillColorPrimaryBrush','StealthCanvasBrush'],['TextFillColorSecondaryBrush','StealthSurfaceBrush'],
    ['StealthBrandBrush','StealthBrandSubtleBrush'],['StealthOnBrandBrush','StealthBrandBrush'],
    ...['Default','Secondary','Tertiary'].map(k=>['TextOnAccentFillColorPrimaryBrush','AccentFillColor'+k+'Brush'])]) {
    assert.ok(contrast(tokens[a][i],tokens[b][i])>=4.5,a+' / '+b);
  }
}
emit('Controls/BrandResources.xaml',`${generated}
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <ResourceDictionary.ThemeDictionaries>
${themes.join('\n')}
    </ResourceDictionary.ThemeDictionaries>
${colorsXaml}
${accents.join('\n')}
${text.join('\n')}
${template('mark','WorkspaceBrandTemplate')}
${template('full','StealthSignatureTemplate')}
</ResourceDictionary>`);

// Dialogs and detached browser windows both import this local resource scope.
// UI templates check their host before the application dictionary.
const panels=['Light','Dark','HighContrast'].map((theme,i)=>{
  const rows=Object.entries({TextControlBorderBrushFocused:'StealthFocusBrush',
    ListViewItemBackgroundSelected:'StealthSelectedBrush',ListViewItemBackgroundSelectedPointerOver:'StealthSelectedHoverBrush'})
    .map(([role,key])=>fill(role,tokens[key][i]));
  return `        <ResourceDictionary x:Key="${theme}">
${rows.join('\n')}
            <Thickness x:Key="TextControlBorderThemeThicknessFocused">${i===2?2:1}</Thickness>
        </ResourceDictionary>`;
});
emit('Controls/PanelResources.xaml',`${generated}
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <ResourceDictionary.ThemeDictionaries>
${panels.join('\n')}
    </ResourceDictionary.ThemeDictionaries>
    <CornerRadius x:Key="ListViewItemCornerRadius">9</CornerRadius>
</ResourceDictionary>`);

// The account screens are served by one isolated Worker. Keep its module graph
// unchanged, and bundle just the vectors, without any DOM or file access at runtime.
const accountLayout = 'cloud-sync-worker/account-layout.js';
const layout = readFileSync(new URL(accountLayout,root),'utf8').replaceAll('\r\n','\n');
const vectorBlock = /\/\/ BEGIN Stealth vectors[\s\S]*?\/\/ END Stealth vectors/;
assert.match(layout,vectorBlock);
emit(accountLayout,layout.replace(vectorBlock,()=>[
  '// BEGIN Stealth vectors — generated by tools/Sync-Brand.mjs',
  'export const mark = `'+logo('light','mark').replace('role="img" aria-label="Stealth"','aria-hidden="true"')+'`;',
  'export const signature = `'+logo('light','full')+'`;',
  '// END Stealth vectors'
].join('\n')));
console.log('Stealth identity: 24 shades, 8 type roles, 3 themes, paired contrast and original vector paths OK.');

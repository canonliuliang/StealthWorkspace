# Stealth identity — offset aperture

Original geometric artwork created for this project on 2026-11-14. Two opposing corners create an open, offset aperture: a private space, with a subtle S silhouette. Flat jade (#91E5CD) on graphite (#152622), without gradients, shadows, fine outlines, borrowed marks or font dependencies.

- AppIcon.svg: editable vector source, 1024-unit view box.
- AppIcon.Source.png: reproducible 1024px raster master.
- AppIcon.png: fixed 256px raster export of the system identity.
- AppIcon.ico: 16/20/24/32/40/48/64/128px classic DIB frames and a 256px PNG frame.
- tools/New-BrandMaster.ps1: rebuilds matching geometry and runs the icon packager.
- tools/New-AppIcon.ps1: generates Windows-compatible size variants.

Regenerate with ./tools/New-BrandMaster.ps1. The pre-overhaul icon remains in the verified snapshot and backup/pre-overhaul-20261114 Git tag. AppIcon.Legacy.svg is older historical artwork and is not used at runtime.

The executable embeds the ICO; AppWindow.SetIcon uses that same file. The shortcut installer retains its content-hashed icon copy under the user's local application data directory to avoid stale Shell icon caching. No existing shortcuts are silently redirected by rebuilding the source.

## In-app use

The lock screen, new tab, Settings and About use the `WorkspaceBrandTemplate` vector in App.xaml. Its plate uses graphite #152622 on light surfaces and jade #91E5CD on dark surfaces. The aperture uses the opposite color. In a Windows contrast theme the template uses the system window text and window background colors. Native theme resources repaint these marks from the current window theme, including when following Windows. A dialog keeps following its owning window while it is open.

The taskbar, Start menu, native title bar, application executable and desktop shortcut use the fixed jade-on-graphite system icon. No icon regeneration is needed when a user changes themes.

The workspace uses WinUI text styles and Windows' language-specific font fallback. Page titles, section headings and captions share application styles. Body text and interactive controls inherit the native type ramp and support Windows text scaling. [Windows typography](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/typography) · [Geometry in Windows](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/geometry)

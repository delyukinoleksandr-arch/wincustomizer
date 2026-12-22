# Windows Customizer

Native **Windows 11** desktop personalization application built with **C# / .NET 8 / WinUI 3** and the **Windows App SDK**.

Customize original Windows 11 folder icons, ZIP archives, Recycle Bin, Word documents, This PC, Network, and optional third-party app shortcuts (Beta) while preserving the authentic Windows visual identity.

## Features

- **Authentic Windows 11 Geometry**: Extracts native icons directly from the local OS (`imageres.dll`) — zero redistributed system binaries.
- **Independent Color & Material Customization**: Choose any color (HEX, RGB, Color Picker, or live **Sync with Windows Accent Color**) independently from material (`Original`, `Standard`, `Matte`, `Glossy`, `Metallic`, `Frosted Glass`, `Liquid Glass`, `Clear Glass`).
- **True-Transparency Liquid Glass Engine**: Linear-time Euclidean SDF normals, bevel refraction, subtle chromatic dispersion, Schlick Fresnel grazing reflectivity, bottom caustic bounce light, and real alpha translucency.
- **Folder Contents Toggle**: Show or hide translucent layered files peeking inside folders across both Glass and Opaque materials.
- **Matching System & File Icons**:
  - **ZIP Archives** rendered directly on top of the exact same folder master with the metallic zipper cleanly overlaid.
  - **Recycle Bin (Empty & Full)**, **Word Documents (`.docx`)**, **This PC**, and **Network** (safe per-user `HKCU` overrides with full backup & restore).
- **Third-Party App Shortcuts (Beta)**: Opt-in customization of `.lnk` shortcuts via native COM `IShellLinkW`, automatically restored when disabled.
- **Backup & Restore**: Captures original `desktop.ini` bytes, folder attributes, and registry values before applying changes.
- **GitHub Releases Updater**: Checks GitHub Releases with mandatory SHA-256 package digest verification.

## Build from Source

Requires the **.NET 8 SDK** on Windows 10/11 (x64):

```powershell
dotnet build src\WindowsCustomizer.App\WindowsCustomizer.App.csproj -c Release -p:Platform=x64 -r win-x64
```

To create a release archive and print its SHA-256 checksum:

```powershell
.\build-release.ps1 -Version 0.1.0
```

## Acknowledgments

Glass lighting and highlight contract principles inspired by Apple's Liquid Glass documentation and the MIT-licensed [`frontedu/liquid-composer`](https://github.com/frontedu/liquid-composer) project.

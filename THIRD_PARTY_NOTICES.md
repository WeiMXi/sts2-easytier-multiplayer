# Third-party notices

- **STS2 LAN Connect (Mod source):** MIT, original copyright (c) 2026 Yang LIU. See `LICENSE`. Based on [upstream commit e86e53f](https://github.com/emptylower/Slay-the-Spire-2-multiplayer-LAN-mod/commit/e86e53f65409f69071a7500fcb1ba1e540f860ec); the public repository is a cleaned source snapshot, not a copy of the upstream history or its decompilation material. The installed game's assets and assemblies are not redistributables of this project.
- **EasyTier v2.6.4 (legacy native packages only, executables omitted in v0.2.11):** LGPL-3.0 with its upstream notices. [Upstream release](https://github.com/EasyTier/EasyTier/releases/tag/v2.6.4) and [source tag](https://github.com/EasyTier/EasyTier/tree/v2.6.4). A copy of GPLv3, referenced by LGPLv3, is included in the distribution and in third_party. It is run as a separate executable rather than linked into the Mod.
  - Linux x64: unmodified official EasyTier v2.6.4 core and CLI. Windows x64 CLI is likewise the unmodified official executable. The exact corresponding [upstream source archive](https://github.com/WeiMXi/sts2-easytier-multiplayer/releases/download/v0.1.34/EasyTier-2.6.4-upstream.tar.gz) is unchanged from v0.1.29.
  - Windows x64 core: no-TUN build of v2.6.4. The Release asset `EasyTier-2.6.4-sts2-no-tun-source.tar.gz` is the actual modified source tree, with its patch, Rust lockfile, MinGW/protoc build recipe and the modified vendored pnet_datalink crate’s dual MIT/Apache notices. The release ZIP contains the EasyTier notice; its unchanged Windows core uses this [corresponding source archive](https://github.com/WeiMXi/sts2-easytier-multiplayer/releases/download/v0.1.34/EasyTier-2.6.4-sts2-no-tun-source.tar.gz). Users may replace the independent EasyTier executable with a compatible build without rebuilding the Mod.

- **EasyTier app icon:** unchanged [128×128 PNG from the EasyTier v2.6.4 GUI source](https://github.com/EasyTier/EasyTier/blob/v2.6.4/easytier-gui/src-tauri/icons/128x128.png), in the upstream LGPL-3.0 distribution linked above. Used only to identify the EasyTier transport, not to imply affiliation or endorsement.
- **Twemoji COLR (`twemoji-colr.ttf`):** unmodified `Twemoji.Mozilla.ttf` from [mozilla/twemoji-colr v0.7.0](https://github.com/mozilla/twemoji-colr/releases/tag/v0.7.0) (SHA-256 `6d90152ee0d29e82fe2a87793af5aa4b7ad13e6538360889e141e81ed299ee8e`). Font build and packaging are licensed under the [Apache License, Version 2.0](https://www.apache.org/licenses/LICENSE-2.0); Twemoji emoji artwork is copyright Twitter, Inc and other contributors, licensed under [CC-BY 4.0](https://creativecommons.org/licenses/by/4.0/). Used as the mod's bundled color emoji fallback font.


## EasyTier remote-room card illustration

`easytier-spire-art.webp` is a new generated illustration for this mod's
remote host/resume tile. The visual motif references the upstream EasyTier
app icon described above. The illustration is not an official game or EasyTier
asset, and no game texture or screenshot is redistributed with it.

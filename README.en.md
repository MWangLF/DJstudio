# DJstudio - Music Player, Lyrics & Action Audio Replacement for FFXIV

<p>
  <a href="README.md"><img alt="中文" src="https://img.shields.io/badge/%E4%B8%AD%E6%96%87-lightgrey?style=flat-square"></a>
  <a href="README.en.md"><img alt="English" src="https://img.shields.io/badge/English-blue?style=flat-square"></a>
  <a href="README.ja.md"><img alt="日本語" src="https://img.shields.io/badge/%E6%97%A5%E6%9C%AC%E8%AA%9E-lightgrey?style=flat-square"></a>
  <a href="README.ko.md"><img alt="한국어" src="https://img.shields.io/badge/%ED%95%9C%EA%B5%AD%EC%96%B4-lightgrey?style=flat-square"></a>
</p>

<p>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Release" src="https://img.shields.io/github/v/release/MWangLF/DJstudio?style=flat-square&label=Release&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/MWangLF/DJstudio/total?style=flat-square&label=Downloads&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio"><img alt="Repo" src="https://img.shields.io/badge/GitHub-DJstudio-blue?style=flat-square"></a>
</p>

> **Latest Release [0.1.3.2](https://github.com/MWangLF/DJstudio/releases/tag/v0.1.3.2)** · [Changelog](CHANGELOG.md) · [Install & Update](#install--update) · [Issues](https://github.com/MWangLF/DJstudio/issues)

**DJstudio** is a Dalamud audio plugin for Final Fantasy XIV. It supports Simplified Chinese, English, Japanese, and Korean UI (automatically following the game client language, with instant switching in Settings). Built-in audio codecs require no FFmpeg and power local library management, online music search, public NetEase collection import, playback queue control, an expandable vinyl lyric preview, standalone floating lyrics, a live lyric editor, Honorific lyric titles, Penumbra action/emote audio replacement, and authorized Pulsar sharing via Lightless.

## Features

- **Dark-Purple 3-Column UI & Mini Player**
  - Clean 3-column Brio Dark layout (Navigation / Content / Queue) that smoothly collapses into a compact Mini Player with synchronized fade transitions while preserving playback and seek position.
  - Automatically loads sidecar, embedded, folder, and online album cover art; pins the active track at the top of the queue, deduplicates additions, supports drag-to-reorder and drag-to-bar instant playback, and offers Sequential, Shuffle, Repeat All, and Repeat One modes.
- **Vinyl Lyric Preview, Floating Lyrics & Live Editor**
  - **Lyric Preview**: Click the bottom-left album cover or timeline lyric badge to expand smoothly in place. Offers 5 visual modes (*Standard / Vinyl* × *Ambient / Full Cover*, plus pure *Lyrics*) with a spinning vinyl record, animated tonearm, and cover-tinted ambient background.
  - **Floating Lyrics**: Standalone overlay with Always on Top, Click-Through Lock (hover near the top lock anchor to fade in an unlock button; preserves off-edge placement), hover quick toolbar, system font/size/weight/outline customization, single/dual line, horizontal/vertical layout, alignment, color presets (default DJ Purple), and karaoke progress sweep.
  - **Live Lyric Editor**: Separate secondary editor window with sidebar timestamps separated from plain lyric lines and a synced bottom timeline featuring one-click *Stamp & Next*. Supports importing downloaded lyrics, `DJstudio/Lyrics`, local `.lrc` files, or plain text with live sync to the preview and Honorific.
- **Character Music Timeline & Honorific Lyric Titles**
  - Bottom timeline tracks modded audio currently playing on your character and its SCD loop points—even when actions are triggered manually.
  - Integrates with [Honorific](https://github.com/Caraxi/Honorific) to display the song title or synced lyrics (supporting per-track bindings, common lyrics, and same-name auto-matching; see [sample LRC](Examples/称号同步示例.lrc)), scoped strictly to active DJstudio replacements, Pulsar queue, or Beefweb playback.
- **Penumbra Action Replacement, Presets & Temporary Mod Linking**
  - Search emotes/actions to resolve existing `.scd` paths or create standalone ones with lossless sound event injection into `.pap` / `.tmb` timelines—never modifying third-party source mods and automatically pruning obsolete files.
  - Manage Action Presets (each storing its own action, path, and linked mods) and Penumbra V5 temporary mod overrides (enable toggle, priority, single/multi option groups, or one-click import of currently enabled mods; automatically restored on disable, mode switch, or plugin unload).
  - Anchored Replacement mode builds looping SCDs by default (decoupled from queue order, looping the final track while awaiting newly queued songs), automatically publishes, redraws your character, and triggers the bound action. Built-in NAudio / NVorbis / Media Foundation decoding and pure managed Ogg Vorbis / MS ADPCM encoding work out of the box.
- **Online Search, Custom Sources & Local Storage**
  - Connects to the [GD Music Studio](https://music.gdstudio.xyz/) public developer API by default (with automatic public fallback for NetEase on HTTP 521–524), imports public NetEase albums/playlists (up to 5,000 tracks), and supports custom GD-compatible or JSON GET sources.
  - Manages recent playback cache (`Cache`), SCD reuse cache (`ScdCache`, skipping redundant transcoding and stabilizing sync hashes for identical parameters), authorized downloads (`Downloads`), and edited lyrics (`Lyrics`) inside a single `DJstudio` folder. **GD's public terms prohibit downloading, redistribution, and commercial use—only cache, save, or share content you are explicitly authorized to use.**
- **Pulsar Sync Broadcast & Beefweb Integration**
  - Broadcasts audio, title, and playback progress to paired Pulsar listeners via Lightless Sync (disabled by default; no local paths are transmitted; temporary files are cleaned up on exit).
  - Optionally follows and controls local foobar2000 playback through [Beefweb](https://github.com/hyperblast/beefweb) (with SSE live updates; credentials stay in memory only and are never saved to disk).

## Commands

- `/djstudio`: Open or restore the main window
- `/djstudio lyrics`: Toggle standalone Floating Lyrics
- `/djstudio lock` / `/djstudio unlock`: Lock or unlock Floating Lyrics

## Install & Update

Requires **Dalamud API 15 / .NET 10**. Action replacement requires [Penumbra](https://github.com/xivdev/Penumbra), lyric titles require [Honorific](https://github.com/Caraxi/Honorific), and Pulsar broadcasting requires Lightless on the sender side.

### 📦 Install via Dalamud Custom Repository (Recommended)

1. Run `/xlsettings` in-game and open the **Experimental** tab.
2. Add the following URL under **Custom Plugin Repositories**, enable it, and click Save:
   ```text
   https://raw.githubusercontent.com/MWangLF/Blackest-Night/main/repo.json
   ```
3. Open `/xlplugins`, search for **DJstudio**, and install or update it.
4. Run `/djstudio` to open the main window.

### 🛠️ Manual Install (Dev Plugin)

1. Download the latest archive from [Releases](https://github.com/MWangLF/DJstudio/releases) and extract all files (keep all bundled dependency DLLs).
2. Add the full path to `DJstudio.dll` in `/xlsettings` → **Experimental** → `Dev Plugin Locations`.
3. Open `/xlplugins` → **Dev Tools** and enable DJstudio.

## Feedback & Support

Report bugs or suggest features in [Issues](https://github.com/MWangLF/DJstudio/issues). For detailed release notes, see [CHANGELOG.md](CHANGELOG.md).

## Building from Source

Requires the .NET 10 SDK and Dalamud (API 15):

```bat
dotnet build DJstudio.sln -c Release -p:Platform=x64 -p:DalamudLibPath=%APPDATA%\XIVLauncherCN\addon\Hooks\dev\
```

## Acknowledgements

- [WayuSama/Pulsar](https://github.com/WayuSama/Pulsar) & [GD Music Studio](https://music.gdstudio.xyz/): Online search design and public developer API
- [Pulsar](https://github.com/Drovolon/Pulsar) / [Lightless](https://git.lightless-sync.org/Lightless-Sync/LightlessClient) / [Beefweb](https://github.com/hyperblast/beefweb): Sync broadcast and foobar2000 control integration
- [Aetherphone](https://gitlab.com/aetherphone/ffxiv-aetherphone) / [Honorific](https://github.com/Caraxi/Honorific): Temporary song title and synced lyric title integration
- [Penumbra](https://github.com/xivdev/Penumbra) / [Dalamud VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor): Mod IPC, SCD, and action resource format references
- [NAudio](https://github.com/naudio/NAudio) / [NVorbis](https://github.com/ioctlLR/NVorbis) / [.NET Ogg Vorbis Encoder](https://github.com/SteveLillis/.NET-Ogg-Vorbis-Encoder) / [Blake3.NET](https://github.com/xoofx/Blake3.NET): Audio codecs and hashing

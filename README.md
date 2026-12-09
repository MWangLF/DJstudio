# DJstudio - FFXIV 本地曲库与动作音效替换插件

<p>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Release" src="https://img.shields.io/github/v/release/MWangLF/DJstudio?style=flat-square&label=Release&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/MWangLF/DJstudio/total?style=flat-square&label=Downloads&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio"><img alt="Repo" src="https://img.shields.io/badge/GitHub-DJstudio-blue?style=flat-square"></a>
</p>

> **当前版本：0.0.1.0**。插件仍在持续迭代中，欢迎通过 [GitHub Issues](https://github.com/MWangLF/DJstudio/issues) 反馈问题或建议。

**DJstudio** 是一款面向 FFXIV 的 Dalamud 音频插件。它可以导入本地音乐、预听与排队播放，并把 MP3 / OGG / WAV 等音频自动转换为游戏使用的 SCD，写入由插件自管的 Penumbra 模组，用来替换指定动作或表情的音效。内置完整的解码与编码器，无需安装或配置 FFmpeg。

## 特色与功能

- **本地曲库与播放队列**
  - 导入单个音频文件或递归扫描文件夹，支持 MP3、OGG Vorbis、WAV、AIFF，以及系统编解码可用的 FLAC / M4A / AAC / WMA。
  - 播放队列支持加入、上移、下一首、暂停、停止与自然结束推进，曲库搜索按标题与路径匹配。
  - 本地预听使用独立的播放会话，不影响游戏内声音。
- **内置音频编解码**
  - 解码：NAudio（MP3 / WAV / AIFF）、NVorbis（OGG Vorbis）、Windows Media Foundation（FLAC / M4A / AAC / WMA）。
  - 编码：纯托管 Ogg Vorbis 编码器与自研 MS ADPCM 编码器，统一输出 48 kHz 立体声或模板原生格式。
  - 转换过程不启动任何外部进程，首次使用即可直接工作。
- **Penumbra 动作音效替换**
  - 通过表情名称、斜杠命令或 ID 搜索动作与表情，自动解析其 SCD 与时间轴引用。
  - 支持直接借用其他 Penumbra 模组中的 `.scd` 路径作为模板，转换结果仍写入 DJstudio 自管模组，绝不修改源模组。
  - 对没有声音引用的动作可「创建音频路径」，生成独立 `.scd` 并向 `.pap` / `.tmb` 时间轴无损注入 `C063` 音效事件，保留原有动画数据。
  - 自动把自管模组优先级提升到高于冲突模组（默认 `999`），确保替换稳定生效。
- **锚定替换与实时应用**
  - 「转换并启用替换（接管播放队列）」会停用本地预览，实时把当前播放歌曲写入替换模组。
  - 切歌后自动发布、重绘当前角色，再触发绑定的动作或表情；未解锁时会给出「未解锁」提示。
  - 支持随时切换回本地音频预览。
- **SCD 音频设置**
  - 可设置循环播放、音频类型（BGM / 音效 / 语音 / 系统 / 环境）与音量覆盖。
  - 每次切换会自动删除不再使用的旧 SCD 与时间轴文件，保持模组目录干净。

## 安装

需要 **Dalamud API 15 / .NET 10**。

### 📦 通过卫月自定义插件库安装（推荐）

1. 在游戏内输入 `/xlsettings` 打开卫月设置，进入 **实验性功能**（Experimental）。
2. 在 **自定义插件库** 中添加以下地址，勾选启用并点击保存：
   ```text
   https://raw.githubusercontent.com/MWangLF/Blackest-Night/main/repo.json
   ```
3. 打开 `/xlplugins`，搜索并安装 **DJstudio**。
4. 输入 `/djstudio` 打开主窗口。

### 🛠️ 手动安装（开发插件）

1. 前往 [Releases](https://github.com/MWangLF/DJstudio/releases) 下载最新版本的压缩包并解压。
2. 在 `/xlsettings` → **实验性功能** → `Dev Plugin Locations` 中添加 `DJstudio.dll` 的完整路径。
3. 打开 `/xlplugins` → **开发工具** 启用 DJstudio。

## 反馈与支持

遇到问题或有功能建议，欢迎前往 [Issues](https://github.com/MWangLF/DJstudio/issues) 提交反馈。

## 从源码构建

需要 .NET 10 SDK 与 Dalamud（API 15）：

```bash
set DALAMUD_HOME=%APPDATA%\XIVLauncherCN\addon\Hooks\dev\
dotnet build -c Release
```

产物位于 `bin/x64/Release/`，`DJstudio/latest.zip` 为打包结果。

## 致谢

- [Dalamud VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor)：SCD 与动作资源格式参考
- [Penumbra](https://github.com/xivdev/Penumbra) / [Penumbra API](https://github.com/Ottermandias/Penumbra.Api)：模组加载与 IPC
- [NAudio](https://github.com/naudio/NAudio)（MIT）：MP3 / WAV / AIFF 解码与播放
- [NVorbis](https://github.com/ioctlLR/NVorbis)（MIT）：Ogg Vorbis 解码
- [.NET Ogg Vorbis Encoder](https://github.com/SteveLillis/.NET-Ogg-Vorbis-Encoder)（MIT）：Ogg Vorbis 编码

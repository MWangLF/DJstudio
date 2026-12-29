# DJstudio - FFXIV 音乐播放、歌词与动作音效替换插件

<p>
  <a href="README.md"><img alt="中文" src="https://img.shields.io/badge/%E4%B8%AD%E6%96%87-blue?style=flat-square"></a>
  <a href="README.en.md"><img alt="English" src="https://img.shields.io/badge/English-lightgrey?style=flat-square"></a>
  <a href="README.ja.md"><img alt="日本語" src="https://img.shields.io/badge/%E6%97%A5%E6%9C%AC%E8%AA%9E-lightgrey?style=flat-square"></a>
  <a href="README.ko.md"><img alt="한국어" src="https://img.shields.io/badge/%ED%95%9C%EA%B5%AD%EC%96%B4-lightgrey?style=flat-square"></a>
</p>

<p>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Release" src="https://img.shields.io/github/v/release/MWangLF/DJstudio?style=flat-square&label=Release&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/MWangLF/DJstudio/total?style=flat-square&label=Downloads&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio"><img alt="Repo" src="https://img.shields.io/badge/GitHub-DJstudio-blue?style=flat-square"></a>
</p>

> **当前版本 [0.1.3.0](https://github.com/MWangLF/DJstudio/releases/tag/v0.1.3.0)** · [更新记录](CHANGELOG.md) · [安装与更新](#安装与更新) · [反馈问题](https://github.com/MWangLF/DJstudio/issues)

**DJstudio** 是一款面向 FFXIV 的 Dalamud 音频插件。支持简体中文、English、日本語、한국어四语界面（默认跟随游戏语言，可在设置中即时切换）。内置完整音频编解码（无需 FFmpeg），支持本地曲库、联网搜歌、网易云公开列表导入与播放队列管理，提供展开式黑胶歌词预览、独立悬浮歌词、实时歌词编辑器与 Honorific 歌词称号联动，并可通过 Penumbra 替换动作/表情音乐，或经 Lightless 向 Pulsar 同步分享已获授权的音乐。

## 特色与功能

- **黑紫三栏界面与迷你播放器**
  - 采用 Brio Dark 暗紫三栏布局（导航 / 内容 / 播放队列），支持平滑收起为迷你播放器并同步淡入淡出，保持当前播放与进度。
  - 自动读取同名图片、内嵌封面或目录封面及在线专辑封面；播放队列固定当前曲目、自动去重，支持拖动排序、拖到底部立即播放，以及顺序 / 随机 / 列表循环 / 单曲循环四种模式。
- **黑胶歌词预览、独立悬浮歌词与实时编辑**
  - **歌词预览页**：点击底部专辑封面或时间轴「词」按钮原地平滑展开，提供「标准 / 黑胶 · 光影黑胶 / 全屏封面」与纯「歌词」共 5 种模式、旋转黑胶与落针唱臂，背景自动随封面主色柔和渲染。
  - **独立悬浮歌词**：支持总在最前、锁定点击穿透（靠近顶部锁位淡入解锁按钮，保留贴边/出屏位置）、悬停快捷栏、系统字体/字号/字粗/描边、单双行、横竖排、对齐方式、多款配色预设（默认 DJ紫）与卡拉 OK 逐行扫色。
  - **实时歌词编辑器**：独立二级编辑窗口，侧边时间戳与纯歌词分离输入，底部通栏同步时间轴支持一键「打点并下一行」；支持导入已下载歌词、`DJstudio/Lyrics`、本机 `.lrc` 或纯文本，编辑与保存实时同步生效。
- **角色音乐时间轴与 Honorific 歌词称号**
  - 底部时间轴实时跟随本机角色正在播放的 Mod 曲目进度与 SCD 循环区间，手动触发动作也可查看。
  - 启用 [Honorific](https://github.com/Caraxi/Honorific) 后可同步显示歌名或时间戳歌词（支持单曲绑定、公共歌词与同名自动匹配，附[示例 LRC](Examples/称号同步示例.lrc)），仅针对本机实际播放的 DJstudio 替换音轨、Pulsar 队列或 Beefweb 生效。
- **Penumbra 动作音效替换、动作预设与临时模组联动**
  - 支持搜索表情/动作并解析原模组/游戏 `.scd` 路径或新建独立音频路径，向 `.pap` / `.tmb` 无损注入音效事件，不修改其他源模组并自动清理旧文件。
  - 支持动作预设管理（每个预设独立保存动作、路径与联动模组）以及 Penumbra V5 临时模组联动（可配置启用状态、优先级与单选/多选选项组，或一键导入当前已启用模组；停用、切模式或卸载时自动还原）。
  - 锚定替换模式默认生成循环 SCD（与播放顺序解耦，队列末曲循环等待新曲追加），自动发布、重绘角色并触发绑定动作；内置 NAudio / NVorbis / Media Foundation 解码及纯托管 Ogg Vorbis / MS ADPCM 编码，开箱即用。
- **联网搜歌、自定义音源与本地存储**
  - 默认接入 [GD 音乐台国际版](https://music.gdstudio.xyz/)公开开发者接口（网易云 521～524 时可自动回退公开备用线路），支持导入网易云公开专辑/歌单（最多 5,000 首），并支持添加自定义 GD 兼容或 JSON GET 音源。
  - 可在 `DJstudio` 文件夹下自动管理最近播放缓存（`Cache`）、SCD 复用缓存（`ScdCache`，同曲同参数跳过重复转码并稳定同步哈希）、授权下载（`Downloads`）与已编辑歌词（`Lyrics`）。**GD 公开条款禁止下载、传播及商用，请仅对已获权利人明确授权的内容执行保存、缓存或分享。**
- **Pulsar 同步广播与 Beefweb 联动**
  - 通过 Lightless Sync 向已配对并允许同步的 Pulsar 用户广播音频、歌名与进度（默认关闭，广播不含本机路径，退出自动清理临时文件）。
  - 可选跟随本机 foobar2000 的 [Beefweb](https://github.com/hyperblast/beefweb) 播放与控制（支持 SSE 实时更新，认证密码仅存内存不落盘）。

## 常用命令

- `/djstudio`：打开或切回主窗口
- `/djstudio lyrics`：开关独立悬浮歌词
- `/djstudio lock` / `/djstudio unlock`：锁定或解锁悬浮歌词

## 安装与更新

需要 **Dalamud API 15 / .NET 10**。动作替换需启用 [Penumbra](https://github.com/xivdev/Penumbra)，歌词称号需启用 [Honorific](https://github.com/Caraxi/Honorific)，Pulsar 广播发送端需启用 Lightless。

### 📦 通过卫月自定义插件库安装（推荐）

1. 在游戏内输入 `/xlsettings` 打开卫月设置，进入 **实验性功能**（Experimental）。
2. 在 **自定义插件库** 中添加以下地址，勾选启用并点击保存：
   ```text
   https://raw.githubusercontent.com/MWangLF/Blackest-Night/main/repo.json
   ```
3. 打开 `/xlplugins`，搜索并安装或更新 **DJstudio**。
4. 输入 `/djstudio` 打开主窗口。

### 🛠️ 手动安装（开发插件）

1. 前往 [Releases](https://github.com/MWangLF/DJstudio/releases) 下载最新版本的压缩包并完整解压（保留全部依赖 DLL）。
2. 在 `/xlsettings` → **实验性功能** → `Dev Plugin Locations` 中添加 `DJstudio.dll` 的完整路径。
3. 打开 `/xlplugins` → **开发工具** 启用 DJstudio。

## 反馈与支持

遇到问题或有功能建议，欢迎前往 [Issues](https://github.com/MWangLF/DJstudio/issues) 提交反馈。详细版本改动请查看 [更新记录](CHANGELOG.md)。

## 从源码构建

需要 .NET 10 SDK 与 Dalamud（API 15）：

```bat
dotnet build DJstudio.sln -c Release -p:Platform=x64 -p:DalamudLibPath=%APPDATA%\XIVLauncherCN\addon\Hooks\dev\
```

## 致谢

- [WayuSama/Pulsar](https://github.com/WayuSama/Pulsar) & [GD 音乐台](https://music.gdstudio.xyz/)：联网搜歌思路与公开开发者接口
- [Pulsar](https://github.com/Drovolon/Pulsar) / [Lightless](https://git.lightless-sync.org/Lightless-Sync/LightlessClient) / [Beefweb](https://github.com/hyperblast/beefweb)：同步广播与 foobar2000 控制接口
- [Aetherphone](https://gitlab.com/aetherphone/ffxiv-aetherphone) / [Honorific](https://github.com/Caraxi/Honorific)：临时歌名与歌词称号联动
- [Penumbra](https://github.com/xivdev/Penumbra) / [Dalamud VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor)：模组 IPC、SCD 与动作资源格式参考
- [NAudio](https://github.com/naudio/NAudio) / [NVorbis](https://github.com/ioctlLR/NVorbis) / [.NET Ogg Vorbis Encoder](https://github.com/SteveLillis/.NET-Ogg-Vorbis-Encoder) / [Blake3.NET](https://github.com/xoofx/Blake3.NET)：音频编解码与哈希计算

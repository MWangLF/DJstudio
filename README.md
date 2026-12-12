# DJstudio - FFXIV 本地曲库与动作音效替换插件

<p>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Release" src="https://img.shields.io/github/v/release/MWangLF/DJstudio?style=flat-square&label=Release&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/MWangLF/DJstudio/total?style=flat-square&label=Downloads&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio"><img alt="Repo" src="https://img.shields.io/badge/GitHub-DJstudio-blue?style=flat-square"></a>
</p>

> **当前版本 [0.0.2.0](https://github.com/MWangLF/DJstudio/releases/tag/v0.0.2.0)**。插件仍在持续迭代中，欢迎通过 [GitHub Issues](https://github.com/MWangLF/DJstudio/issues) 反馈问题或建议。

**DJstudio** 是一款面向 FFXIV 的 Dalamud 音频插件。你可以导入本地音乐、联网搜歌、排队播放，也可以把歌曲转换成 SCD，通过 Penumbra 替换动作或表情音效。播放时可查看角色音乐时间轴，并通过 Honorific 把歌名或歌词显示在称号上。内置音频编解码，无需安装 FFmpeg。

## 特色与功能

- **本地曲库与播放队列**
  - 导入单个音频文件或递归扫描文件夹，支持 MP3、OGG Vorbis、WAV、AIFF，以及系统编解码可用的 FLAC / M4A / AAC / WMA。
  - 播放队列支持加入、上移、下一首、暂停、停止与自然结束推进，曲库搜索按标题与路径匹配。
  - 本地预听使用独立的播放会话，不影响游戏内声音。
- **角色音乐时间轴**
  - 在「播放队列」顶部查看本机角色正在播放的 Mod 曲目、当前时间和总时长。手动做动作也能显示，无需开启锚定替换。
  - 播放头跟随游戏声音实例返回的时间，循环曲目按 SCD 循环区间换算。悬停可查看循环点、音轨和已匹配的动作声音事件。
  - 仅显示游戏标记为本机角色、可读取本地 SCD 的声音。多条候选音乐无法区分时会提示，时间轴仅供查看。
- **歌名与歌词称号**
  - 启用 [Honorific](https://github.com/Caraxi/Honorific) 后，在 DJstudio 的「设置」勾选「使用 Honorific 显示正在播放的音乐」，选择仅歌名、同步歌词或歌名 + 歌词。默认关闭，本地预听可单独开启。
  - 把 UTF-8 歌词放在原曲旁，例如 `Song.mp3` 配 `Song.lrc`，也可以在「本地曲库」选中歌曲后点「绑定歌词」。可用[示例 LRC](Examples/称号同步示例.lrc) 测试，解除绑定后恢复自动查找。第三方 Mod 按实际播放的 `.scd` 查找同目录同名歌词。
  - 时间戳示例如 `[00:12.50]第一句`。前奏、带时间戳的空行和找不到歌词时显示歌名，长句按时间分页。可在设置里预览，歌词提前量为正时提前显示，为负时延后。
  - 在线歌曲启用歌词称号后，优先读取手动绑定的 LRC，未绑定时才向对应音源取词。仅歌名模式不请求歌词。本地曲库不向在线音源发送文件名或本地路径。
  - 停止播放后释放临时称号。角色重绘或原称号恢复后会自动重新同步。检测到持续的其他自定义称号时会暂停写入，可在「设置 → 角色称号」点「恢复称号同步」直接跟回当前歌词，无需重新取词。其他插件可能把称号同步给他人，显示频率由对应插件决定。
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

## 联网搜歌

打开 `/djstudio` → **联网搜歌**，输入歌名、歌手或专辑后按回车或点「搜索」。默认使用 [GD音乐台(music.gdstudio.xyz)](https://music.gdstudio.xyz) 的网易云平台，初始音质为 128 kbps。也可选择 JOOX、哔哩哔哩及其他音质，以服务实际返回为准。

- 选中结果后可播放、加入队列、用于动作或绑定歌词。联网和本地曲目共用播放队列。已入队曲目保留来源、平台和音质。停用或删除其音源后，待播放的曲目将提示音源不可用。
- 播放前才解析音频并缓冲，单曲上限 128 MiB。没有下载导出或广播功能。解码所需临时文件会在用完后清理。动作替换会把 SCD 写入 DJstudio 自管模组，请仅对允许此用途的音乐使用。
- [GD 官方 API](https://music-api.gdstudio.xyz/api.php) 声明仅供个人学习参考，禁止下载、传播及商用。搜索、翻页、解析地址和取词共用限额，10 秒内最多 5 次、每分钟最多 10 次。请遵守服务条款及音乐授权。

### 缓存最近播放的歌曲

打开「设置 → 联网音乐缓存」，点「选择缓存文件夹」。插件会在所选位置使用专属子目录 `DJstudio-cache-v1`。默认保留最近成功解码的 5 首不同歌曲，可设置 1 至 100 首，修改后点「应用数量」。设置成 0 会停用缓存，原文件保留。只缓存音源和权利人允许本地保存的内容。

- 同一音源、平台、歌曲和音质再次播放时优先读取缓存，不必重新解析播放链接。也可以在缓存列表中直接播放、加入队列或用于动作。搜索和翻页仍需联网，播放时需要保留对应的音源配置并启用它。
- 音频保存在 `.dja` 文件，自动获取的时间戳歌词和曲目信息保存在对应的 `.djmeta` 文件。已绑定本地歌词时优先使用绑定文件。缺少歌词不影响播放，下次播放可再尝试获取。
- 重播会更新最近使用顺序，同一首歌切换音质后，只保留最后成功使用的版本。超过上限时，最久未播放的音频和歌词一起淘汰。更换目录不会搬移或删除原目录缓存。缓存与 Penumbra 自管模组、临时预听 WAV 相互独立。

### 添加自己的音源

从「联网搜歌」点 **管理音源**，或在「设置 → 联网音源管理」点「新增音源」。填好后保存，勾选「默认」可让插件启动时选用该源。地址保存到本地配置，请勿填写密码、密钥或令牌。仅支持公网 HTTP(S) GET，建议使用 HTTPS。不执行音源脚本。

**GD 兼容服务**只需填写名称、接口地址和平台代码。例如接口地址 `https://music-api.gdstudio.xyz/api.php`，平台 `netease`。插件自动生成搜索、播放和歌词参数。

**自定义 JSON GET** 支持独立接口、嵌套属性和数组索引。以下是填写示例，`example.org` 需换成实际服务。假设搜索返回 `{"data":{"songs":[{"id":42,"title":"示例","singers":[{"name":"示例歌手"}],"album":"示例专辑","lrcId":"A42"}]}}`。

| 配置项 | 示例值 |
| --- | --- |
| 搜索地址 | `https://example.org/find?q={query}&page={page}&limit={count}` |
| 结果列表 | `data.songs`，若响应是根数组则留空 |
| 歌曲 ID、歌名、歌手、专辑 | 分别填 `id`、`title`、`singers.0.name`、`album` |
| 音频地址 | `https://example.org/play?id={id}&quality={br}` |
| 音频响应 | 若返回 `{"data":{"url":"https://…"}}`，填 `data.url` |
| 歌词 ID | `lrcId`，缺失时使用歌曲 ID |
| 歌词地址 | `https://example.org/lyrics?id={lyricId}`，不提供歌词则留空 |
| 歌词响应 | `data.lyric`，若直接返回 LRC 文本则留空 |

如果搜索结果已包含音频地址，留空「音频地址」，在「音频直链」填该字段路径。直链过期时请重新搜索。`{query}` 是关键词，`{source}` 是平台代码，`{page}` 从 1 开始，`{count}` 为 10，`{br}` 为 128、192、320、740 或 999。参数由插件自动转义。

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

- [WayuSama/Pulsar](https://github.com/WayuSama/Pulsar) 的联网搜歌流程参考，以及 [GD音乐台(music.gdstudio.xyz)](https://music.gdstudio.xyz) 提供的[公开接口](https://music-api.gdstudio.xyz/api.php)。
- [Aetherphone](https://gitlab.com/aetherphone/ffxiv-aetherphone) 的临时歌名称号联动思路与 [Honorific](https://github.com/Caraxi/Honorific) 的公开 IPC 接口。
- [Dalamud VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor)：SCD 与动作资源格式参考
- [Penumbra](https://github.com/xivdev/Penumbra) / [Penumbra API](https://github.com/Ottermandias/Penumbra.Api)：模组加载与 IPC
- [NAudio](https://github.com/naudio/NAudio)（MIT）：MP3 / WAV / AIFF 解码与播放
- [NVorbis](https://github.com/ioctlLR/NVorbis)（MIT）：Ogg Vorbis 解码
- [.NET Ogg Vorbis Encoder](https://github.com/SteveLillis/.NET-Ogg-Vorbis-Encoder)（MIT）：Ogg Vorbis 编码

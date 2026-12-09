# DJstudio

DJstudio 是面向 FF14 国服 Dalamud API 15 的本地音频插件。用 `/djstudio` 打开曲库、播放队列和动作替换。首版提供本地音源，其他音源可以实现 `ITrackSource`，并注册到 `TrackSources`。音源负责搜索和按曲目 ID 打开音频流。播放和转码共用该接口。

## 安装与使用

0. 在 Dalamud 的「插件仓库」中添加 `https://raw.githubusercontent.com/MWangLF/Blackest-Night/main/repo.json`，然后在插件列表中安装 DJstudio。该清单同时提供 XcpCam（来自 XcpCam 仓库），不包含 SlappyGrabby；DJstudio 的源码与发布包位于本仓库。
1. 编译后，在 Dalamud 开发者插件设置中添加 `src/DJstudio/bin/x64/Release/DJstudio.dll`，让同目录的清单和依赖随 DLL 加载。`src/DJstudio/bin/x64/Release/DJstudio/latest.zip` 是打包产物。
2. 无需安装 FFmpeg：解码与编码已全部内置在插件中。支持 MP3、OGG Vorbis、WAV、AIFF，以及系统编解码可用的 FLAC / M4A / AAC / WMA；输出为 48 kHz Vorbis 或模板原生 MS ADPCM，首次使用即可直接转换。
3. 在「本地曲库」导入文件或扫描文件夹。选择曲目后可以立即播放、加入队列，或跳到动作替换。队列按自然结束推进，停止后可以手动从队首恢复。
4. 在 Penumbra 里为要测试的角色分配专用个人 collection。回到 DJstudio 的「动作替换」，点击「刷新」并选用这个 collection。
5. 在「动作替换」点击「搜索表情」，可按名称、斜杠命令或 ID 查找，选中表情后会自动搜索声音事件。也可以输入动作或表情 ID 并点击「查找音效」，或手动填写游戏内 SCD 路径和 Audio 索引。如果该动作/表情原本没有声音引用，可点击「创建音频路径」，插件会为其生成独立的自定义 `.scd` 路径，并在 DJstudio 自管模组中向对应时间轴注入 `C063` 音效事件（表情优先使用并保留原 `.pap` 动画数据，动作为 `.tmb`），不修改原版文件。
6. 借用已安装模组的路径时，在 Penumbra 的模组设置页点击「在 DJstudio 中浏览音效」，或者在 DJstudio 点击「从 Penumbra 选路径」。选取 v4 模组清单中 `sound/` 或 `vfx/` 下的 `.scd` 游戏路径后，插件会优先通过 Penumbra 读取原模组的 SCD 作为格式模板（若未启用或不存在则回退到原版客户端或自动生成 48kHz 立体声 Vorbis SCD）。转换后音频仍写入 DJstudio 自管模组，绝不修改原模组；当原模组在同一 collection 中也映射了该路径时，DJstudio 会自动把自管模组的优先级提高到高于其他已启用模组以正常覆盖生效，停用后自动回退到原模组。
7. 点击「检查模板」可查看模板来源、编码和声道。点击「转换并启用替换（接管播放队列）」后，插件会自动停用本地音频预览并接管播放队列：若队列中正在播放歌曲，会实时应用当前正在播放的歌曲；后续在曲库点击「替换并触发」或队列点击「下一首」时，会按「检查动作解锁（未解锁提示未解锁）→ 转码并发布到 Penumbra → 重绘当前角色 → 触发绑定动作」顺序自动执行。也可以在「播放队列」页通过「锚定替换」开关随时切换锚定模式与本地音频预览。

本机国服资源中，「灵光一现」表情 ID `125` 的候选包括 `sound/vfx/etc/se_vfx_etc_emot_idea.scd`，Sound `0` 对应 Audio `0`。该路径已通过真实模板的离线解码验证。游戏内听测需要角色已解锁该表情。动作共享同一 SCD 时也会共享替换。选择候选时应核对具体资源路径和触发阶段。

插件支持将非循环、无额外标记、位于物理末尾的 Vorbis 或 MS ADPCM 条目替换为新音频。随机音轨或多个 Audio 索引的动作需要手动核对。动作替换生效后，可用「停用动作替换」还原后续请求。插件内播放器的暂停、停止和队列控制适用于本地预听。游戏声音的播放寿命由动作事件决定。

## 构建与离线验证

Windows x64，.NET 10 SDK，国服 Dalamud API 15 程序集。PowerShell 示例：

```powershell
$env:DALAMUD_HOME = "$env:APPDATA\XIVLauncherCN\addon\Hooks\dev"
dotnet build DJstudio.sln -c Release
```

冒烟测试仅在测试阶段用 FFmpeg 合成输入音源，并使用 vgmstream 独立解码插件输出的 SCD；插件运行时不再调用任何外部程序。第三个参数可选，用于针对用户客户端的原始单条目 MS ADPCM SCD 验证 A/B/A 替换。测试使用临时目录。

```powershell
dotnet run --project tests/DJstudio.SmokeTests -c Release -- C:\ffmpeg\bin\ffmpeg.exe C:\tools\vgmstream\vgmstream-cli.exe
```

## 工程模块

- `src/DJstudio.Core/Sources` 提供音源契约和本地目录扫描。
- `src/DJstudio.Core/Playback` 管理队列、停止和续播。
- `src/DJstudio.Core/Audio` 负责内置解码/编码（NAudio、NVorbis、OggVorbisEncoder）、Ogg 校验和 SCD 写入。
- `src/DJstudio.Core/Mods` 负责模组清单、内容寻址与原子文件提交。
- `src/DJstudio/Game` 解析动作、表情及 TMB/PAP/AVFX 音效引用。
- `src/DJstudio/Penumbra` 负责 IPC、角色 collection、发布确认与回退。
- `src/DJstudio/Audio` 和 `src/DJstudio/UI` 连接本地预听、动作替换和 ImGui 界面。

格式参考 [FFXIV VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor)。模组集成使用 [Penumbra API](https://github.com/Ottermandias/Penumbra.Api) 和 [Penumbra-CN v4 模组格式](https://github.com/MeowZWR/Penumbra-CN/blob/42eff2d0ff7f2abd387e326e90eff430db409c67/schemas/mod_meta-v4.json)。内置音频能力使用 [NAudio](https://github.com/naudio/NAudio)（MIT）、[NVorbis](https://github.com/ioctlLR/NVorbis)（MIT）与 [.NET Ogg Vorbis Encoder](https://github.com/SteveLillis/.NET-Ogg-Vorbis-Encoder)（MIT）。

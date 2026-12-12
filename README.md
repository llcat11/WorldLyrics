# WorldLyrics

在《最终幻想 XIV》中边跑图边听歌。每句同步歌词固定在生成时的世界坐标上，走近能看到字面后的立体棱边。穿过字幕时，字面随脚步轻推上浮，光尘向两侧散开，从侧面绕过则平滑淡出。歌词跟随 Windows SMTC 播放器，暂停时停在当前进度。没有同步歌词时可显示曲名、发光图案牌或两者。

WorldLyrics places synchronized lyrics along your path in Final Fantasy XIV. Each line stays where it appeared, grows in perspective as you approach and dissolves into drifting stardust on contact. Passing beside it fades it out. Lyrics follow the current Windows SMTC player and pause with it. Tracks without synced lyrics can show a title, glowing pattern cards, or both.

## 中文

### 安装和首次预览

适用环境为 Windows x64、XIVLauncherCN、Dalamud 15.0.4.2（API 15）。本地编译需要 .NET 10 SDK。

1. **开发版**　在项目根目录运行 `dotnet build -c Release -warnaserror`。打开 `/xlsettings` → 插件 → 本地插件（旧版为实验性 → 开发插件位置），添加 `bin\Release\net10.0-windows\WorldLyrics.dll` 的完整路径并保存，再到 `/xlplugins` 的已安装开发版插件中启用。保留 DLL 同目录的依赖和清单。[Dalamud CN 开发说明](https://ottercorp.github.io/faq/development.html)
2. **已发布版本**　在项目首次发布后，将对应 GitHub 仓库地址加上 `/releases/latest/download/pluginmaster.json`，填入 Dalamud 的「自定义插件仓库」。保存后在插件安装器中搜索 WorldLyrics。
3. 在野外输入 `/wlyrics` 或 `/wl`，点击「预览测试歌词」。六种生成位置分别为**镜头前方**、**角色前方**、**前方扇形随机**（默认）、**360° 周围随机**、**路侧广告牌（沿路两侧）**和**周身环绕漂浮**。可调节随机扩散角度、距离/高度浮动、字号、粒子、发光与消散时间。

### 播放器和歌词

- **网易云音乐与其他播放器**　插件优先读取网易云音乐 PC 客户端 3.0+ 的本地 `cloudmusic.elog`，无需 BetterNCM，可获取曲目、songId、暂停与拖动进度；其余播放器通过 Windows 系统媒体控制（SMTC）读取当前曲目与时间轴，浏览器网页版（Edge / Chrome / Firefox）、Spotify、Apple Music、QQ 音乐可直接识别。日志不可用时可回退到网易云网页版或搭配 BetterNCM 的 SMTC 插件（如 `InfLink-rs`）。可在「音乐与歌词」页关闭客户端日志读取。
- **进度校正**　插件用 SMTC 的位置和最后更新时间校准，并在两次上报间按播放速率用单调时钟推算。暂停时停止推进，拖动进度条时重新定位。偏移范围为 ±5000 ms，正数让歌词提前出现。
- **本地 LRC**　在「音乐与歌词」中查看默认目录或填写自选目录。保存 UTF-8 编码的 `艺术家 - 曲名.lrc` 或 `曲名.lrc`，前者优先。中文翻译用同名的 `.zh.lrc`，按时间戳对齐。Windows 文件名中的非法字符替换成下划线。放入文件后点击「重新读取当前歌词」即可生效。
- **在线来源**　本地文件优先，可选在线来源包括 LRCLIB（默认开）、网易云和 QQ 音乐公开接口（均默认关）。QQ 音乐播放时优先查询已启用的 QQ 音乐接口，网易云客户端播放时优先使用日志中的 songId 精确取词并优先查询网易云来源。在线查询会将匹配所需的歌曲信息发给相应服务。若未获取歌词，时长修正超过 2 秒时最多重查两次，空结果也会有限退避重试两次。各来源先按原严格时长匹配，曲名和歌手一致时可回退到相差 15 秒以内的最近版本。插件识别纯音乐标记，支持双语歌词并处理请求限流，检索失败时使用纯音乐展示设置。关闭全部三个在线来源后仅检索本地文件。[LRCLIB API](https://lrclib.net/docs)
- **缓存**　成功匹配的在线结果保存在插件配置目录的 `lyrics-cache` 中，最多 256 项，有效期 30 天。在「音乐与歌词」点击「清理歌词缓存」可手动删除旧缓存，本地 LRC 和当前显示的歌词会保留。可选择 Windows 字体，也可将单个不超过 30 MiB 的 TTF / OTF 放入插件配置目录的 `fonts/` 顶层，在「字体与双语排版」刷新后选择带 `[本地]` 前缀的字体。位图按需生成，纹理缓存上限为 32 项、32 MiB，普通换曲与卸载时释放，飞散结束后解除对应纹理的占用。
- **氛围模式**　支持 `{title}`、`{artist}`、`{album}`。首次识别后显示标题，默认每 32 秒或累计移动 75 米重现一次。可分别关闭重现、移动触发及氛围星光。「纯音乐展示模式」默认仅显示曲名。「仅飘图案」和「曲名 + 图案」复用世界空间的生成、动效与碰撞设置。图案默认每 4.5 秒生成一次，尺寸为当前字号的 1.5 倍，可跟随字幕粒子、随机或指定内置形状，也可选择 `particles/` 中的 PNG。

### 立体字幕与碰撞

「文字与星光」中可调节立体厚度、悬浮呼吸和碰撞效果。文字默认厚 0.14 米，有 5 层双面对称的半透明背衬。步行或骑乘穿过字面时，整句微亮、上浮、轻推并放大，在约 0.42 秒内淡出。52 颗光尘在接触处最密，顺着移动方向向两侧散开，约 1.25～1.45 秒消失。「逸散强度」调节推移和粒子速度。绕行时字幕按原定时间淡出。

「风格预设」提供海盐奶霜狼（默认）、葡萄气泡狼、蓝莓苏打狼、奶油橙子狼、蜜桃气泡狼、薄荷松石狼和彩虹糖霜狼。预设包含字体、双语排版、字面材质、装饰、字号、立体厚度、动效与粒子。调好后可命名保存、覆盖或删除自定义预设。「导出分享码到剪贴板」复制完整风格，「从剪贴板导入」校验并应用。分享码仅记录字体名称，另一台电脑使用本地字体时需将对应文件放入其 `fonts/` 目录。缺少字体时回退到默认字体。

「字体与双语排版」可调粗体、斜体、字距和行距。独立译文字体、颜色、透明度和字号比例作用于同步翻译，默认字号为原文的 72%。GPose 自由多行统一使用主行排版。全局字幕不透明度与「调整字幕」中的单句不透明度相乘，重置单句微调恢复 100%。可选远景淡化从镜头距离 25 米逐渐生效，75 米起保留手动设置的 35%。双色渐变和彩虹渐变共用角度。彩虹沿字面依次经过红、橙、黄、绿、青、蓝、紫。「色彩、渐变、描边与阴影」和「3D 厚度与极简装饰」中的静态效果随字面缓存，支持上下细线、左侧标尺和柔边底条。

「出入场动效」默认柔和淡入淡出。「轻浮升起」从下方 0.32 米入场，退场时略微上浮。「缩放淡入」从 90% 放大到原始尺寸，入场时字边短暂提亮。「流光擦入」跟随本句播放进度逐渐显现，时长为句长的 72%，最短为淡入时长，最长 3.2 秒。预览与氛围标题使用淡入时长。擦入和扫光共用左→右、中心向外或右→左的方向设置，光前缘随字面弯曲，退场时整句淡出。冻结及摆拍时直接显示完整牌面。「当前句柔和扫光」默认开启，跟随播放器在本句与下一时间戳之间按所选方向扫过字面，末句和预览采用「停留」时长。氛围标题和摆拍文字没有进度扫光。

「周身环绕漂浮」在角色周围的八个方位交替生成低、中、高三层字幕，牌面带轻微倾角，可用「漂浮半径（基准距离 m）」调整范围。旧配置中的「仰望天幕」会自动切换为「前方扇形随机」。锚定方式默认使用世界坐标，也可选弹性跟随角色，或锁定当前位置为舞台。舞台切图后清除，路侧广告牌始终保留生成时的坐标。

过场动画和 NPC 对话期间默认隐藏，战斗中默认显示。GPose 沿用摆拍页的显示开关。

「世界空间」中的「自动避让游戏菜单窗口」默认开启。背包、任务搜索器、地图等窗口覆盖字幕时，只裁掉重叠部分，文字和光尘一起被挡住。

**路侧广告牌（沿路两侧）**左右交替，轮流出现在前方、身侧和镜头可见的斜后方。镜头看不到斜后方时，依次尝试身侧和前方。默认字号下牌中心离道路中线约 3.0～4.2 米，调大字号时会略向外移。字牌长边与道路成 24°～32°，正面朝向路内和来路。同侧字牌沿路错开。走过后字牌留在原地，主动走向牌面仍可触发碰撞。停步后沿最后的行进方向继续排布，尚未移动时使用镜头朝向。旧「沿路铺字」和「身后拖尾」配置均使用此模式。

### GPose 摆拍

勾选「允许 GPose 显示」后，集体动作中可以显示字幕，即使开启了副本隐藏。默认自动冻结字幕寿命、出入场、呼吸、扫光、粒子、光尘和自动换句。镜头和单句微调仍可自由操作。

窗口顶部的「冻结字幕」与 `/wl freeze` 共用状态。普通世界也可以定住字幕，在「调整字幕」里调位置、旋转、缩放和单句不透明度。选择「单条多行」可把整段放在一张牌上。其他六种阵型支持自动拆分、按行或按 Unicode 字素拆分。自动模式下，多行按行分，单行英文按词分，无空格短句按字素分。超过共存上限时按原顺序均匀合块，冻结时最多 16 块。

「从当前歌曲选句」支持搜索原文或译文，按时间戳多选、带译文生成或填入输入框。「重排当前字幕为所选阵型」保留每块牌的原文、译文和不透明度，重置位姿微调。生成锚点可选镜头前方或角色自身。旧配置中的目标锚点会切换为镜头前方。角色锚点的单条多行在角色前方 2.25 米生成，并额外抬高 0.45 米。背面自动翻转正读默认开启，可在「3D 厚度与极简装饰」切换。360° 环形剧场围绕锚点，双翼左右对称，竖排侧翼留出中央人物空间。

### 阶段二动效与场景分享

在「3D 厚度与极简装饰」调节单牌弧面弯曲度，零为平面。碰撞可选关闭、光尘破碎、字块撞飞、水波涟漪或流星坠落。字块撞飞按字幕宽高比每行横向切成 10～14 块（双语 20～28 块）。单行保留完整字高，有译文时按实际行间位置分开撞飞。接触点迸出 20 颗微光，附近的字块先随跑动方向翻飞，两侧在 0.10 秒内依次震开、下落并淡出。支持冻结和场景码回放。水波从接触点扩散并在约 1.8 秒后平复。可调碰撞水波的强度、速度与频率。自定义出入场提供空间位移、缩放、旋转、缓动和入场闪光。呼吸幅度及速度倍率默认为 1。当前句扫光可设独立颜色、半宽、亮度和三个方向。

开启「启用字幕星光粒子」可调每句数量（默认 20，范围 0–80）、颜色、尺寸、速度、漂浮方向与形状。内置几何形状包括爪印、音符、泡泡和雪花。光尘破碎沿用碰撞时的粒子配色、尺寸、形状或贴图。将透明 PNG 放入插件**配置目录**下的 `particles/` 顶层，选择「本地自定义 PNG」，再点「刷新本地粒子」。每张上限 128×128 像素、1 MiB，最多加载 32 张。缺失或无效贴图回退到圆形光点。风格码 `WL2:` 保存视觉参数和贴图文件名，支持导入旧 `WL1:`。

「导出摆拍快照到剪贴板」记录当前未碎裂的字幕牌。`WLP1:` 保存文本、译文、锚点基准距离、相对位置与朝向、尺寸限制和每句微调。快照上限 32 KiB，最多 16 张牌，每条原文及译文各限 2048 个 UTF-16 码元。导入成功后在选定锚点还原并冻结，失败时保留当前场景。

### 快捷命令

两种前缀 `/wl`、`/wlyrics` 共用以下命令。

| 命令示例 | 作用 |
| --- | --- |
| `/wl` | 打开设置，再次输入关闭 |
| `/wl toggle` | 切换启用或停用并保存 |
| `/wl freeze` | 切换冻结。日常手动冻结时可隐藏 HUD 拍照；在自动冻结的 GPose 内，切换只影响本次摆拍，退出后恢复进场前的手动状态 |
| `/wl clear` | 清空当前字幕和正在逸散的光尘 |
| `/wl preview` | 在可显示字幕的场景生成测试句，无需播放音乐 |
| `/wl preset 奶油橙子狼` | 切换并保存内置或自定义预设，名称可含空格，英文字母忽略大小写 |

### 手动游戏内验收

- [ ] 在同一句上试关闭、光尘破碎与水波。分别在波峰和光尘散开时冻结、绕到背面、推近镜头、用背包遮住半句，再解冻。检查水波不改变字幕寿命，光环、字面和粒子均受菜单裁切。
- [ ] 调节自定义出入场的位移、缩放、旋转及各条曲线，切换悬浮呼吸。对同一句试三种扫光方向、宽度、颜色和亮度，在半程冻结、解冻。
- [ ] 试各个飘动方向、形状和独立颜色。选择透明 PNG 后刷新，移走该文件再刷新，检查透明边缘及几何回退。用风格码往返核对所有参数。
- [ ] 分别以镜头前方和角色自身为锚点生成阵型。冻结一套带不同单句微调的阵型，复制场景码，换锚点导入，核对文字、朝向、间距、粒子和透明度。粘贴截断码确认原场景保留。

- [ ] 依次选择七套预设，核对字色、微光、厚度和粒子。保存名为 `My Glow` 的预设，修改后覆盖，用 `/wlyrics preset my glow` 调回，重载插件核对保存值，再删除。
- [ ] 分别预览三种内置动效，在入场、退场或光尘逸散中途用 `/wl freeze` 定格并转动镜头。等待数秒，确认呼吸、缩放、光尘和透明度定格，解冻后连续推进。
- [ ] 播放含长短句和末句的本地 LRC，在句中暂停、继续、拖动并切换扫光。用背包遮住半句、从背面与近镜观察。检查旧句、摆拍字幕和纯音乐标题上没有扫光。
- [ ] 把「最多共存条数」设为 2，在冻结的 GPose 分别试七种阵型。粘贴 17 个非空行并夹入空行，检查拆行阵型将全部原文合并为 16 块，独立调整和重置其中一行。解冻后恢复 2 条。
- [ ] 交替用两个命令前缀开关窗口、启停、预览、清空。分别以已冻结和已解冻状态进入 GPose，在里面手动切换，退出后核对原来的状态。

- [ ] 在 `/xlplugins` 中停用并重新启用 WorldLyrics，打开 `/wlyrics`。分别预览六种生成位置，再选择「镜头前方」，从斜侧观察并切换厚度和呼吸。
- [ ] 在字幕前打开背包、地图和任务搜索器，拖动并叠放窗口，再关闭。检查字面、粒子只在未遮挡区域显示，小地图和技能栏不产生额外的裁剪空洞。
- [ ] 分别直穿、斜穿和绕过字幕。穿过时看整句轻推、光尘分流，绕过时按时淡出。关闭逸散再直穿，拉近镜头检查近平面渐隐。
- [ ] 选择路侧广告牌，边跑边预览长句，再转弯、停步。检查前方、身侧和可见的斜后方均有落点，两侧交替，同侧前后错开，停步后保持最后的行进方向。
- [ ] 拉近镜头预览广告牌，沿中线穿过两侧字牌，再主动走向一块牌面。检查中间留有通道，碰到字牌时按所选效果响应。
- [ ] 带着可见字幕进入 GPose，等待超过停留时间并切歌。生成两条摆拍字幕，其中一条输入多行。选一条调整和重置，检查另一条保持原位。退出后检查原句平滑淡出、自动歌词接续。
- [ ] 播放带时间戳的歌曲并向前跑，查看新旧歌词共存、描边和粒子。暂停、继续、前后拖动进度条并调整偏移。
- [ ] 添加本地原文及翻译，重新读取，确认状态显示「本地 LRC」，翻译可切换。
- [ ] 播放纯音乐，检查首次标题、定时或移动重现。切歌、切地图后确认没有上一首或上个地图的残影。
- [ ] 在「音乐与歌词」清理缓存，核对结果提示和本地 LRC，再重新读取当前歌词。勾选「副本内隐藏」，检查普通副本与 GPose 显示。

## English

### Install and preview

Use 64-bit Windows with XIVLauncherCN and Dalamud **15.0.4.2 / API 15**. Building from source requires the .NET 10 SDK.

1. **Development build** — Run `dotnet build -c Release -warnaserror` in the project root. In `/xlsettings` → Experimental → Dev Plugin Locations, add the absolute path to `bin\Release\net10.0-windows\WorldLyrics.dll`. Enable it in the Dev Plugins section of `/xlplugins`. Keep its neighboring files together.
2. **Release feed** — After the first release, append `/releases/latest/download/pluginmaster.json` to the GitHub repository URL. Add the result to Custom Plugin Repositories, save and install WorldLyrics in the plugin installer.
3. Open `/wlyrics` or `/wl` outdoors. The preview button works without music. The default anchor is about 14 m ahead and 1.38 m above the player's feet. Choose character or camera heading, a Windows font, physical size, face and glow colors, particle count and fade timing. Duty hiding is on by default.

### Playback and lyric sources

- NetEase Cloud Music 3.0+ is read directly from its local `cloudmusic.elog` playback log (no BetterNCM required): track, song id, pause state and seeks. Other players publish through **SMTC / system media controls**; QQ Music, Spotify, Apple Music and browsers work when they expose the current Windows media session. If the log is unavailable the plugin falls back to NetEase's SMTC session. The client log reader can be switched off in the music and lyrics tab.
- SMTC events update the track, playback state and timeline. LastUpdatedTime and a monotonic clock interpolate sparse reports at the player's playback rate. Adjust synchronization by up to 5000 ms in either direction. Positive values show lines earlier.
- Place UTF-8 `Artist - Title.lrc` or `Title.lrc` in the local folder shown in settings. Replace invalid Windows filename characters with underscores. An optional matching `.zh.lrc` supplies translations at the same timestamps. Use the reload button after editing files.
- Local LRC files take priority. Online sources include LRCLIB (on by default) and the optional NetEase and QQ Music public APIs (both off by default). When QQ Music is the player, its API is queried first if enabled. When the NetEase client is playing, its song id is used for an exact lyric lookup and the NetEase provider is queried first. Online providers receive the song metadata needed for lookup. Successful matches are cached for 30 days, up to 256 entries. Use the clear-cache button in the music and lyrics tab to remove cached results. Local LRC files and the current lyrics stay available. Switch all three providers off for local-only use.
- With instrumental or missing timed lyrics, the title card accepts `{title}`, `{artist}` and `{album}`. By default it reappears after 32 seconds or 75 m of accumulated travel. The instrumental tab offers titles, pattern cards, or both. Cards use the lyric placement and collision settings. The default interval is 4.5 seconds and the default scale is 1.5×.

### 3D effects and Group Pose

The text tab controls symmetric double-sided extrusion, hover and impact strength. On contact the whole line drifts, expands and fades over 0.42 s. A cloud of 52 motes follows the player's momentum and disperses to either side over 1.25–1.45 s. Native menu windows mask overlapping text and motes by default.

Roadside Billboards alternate left and right, cycling between positions ahead, beside the player and diagonally behind. When the rear position is outside the camera view, a sign tries the side and then the front. Each centre sits 3.0–4.2 m off the path at the default text size and moves farther out for larger text. The long edge runs at 24°–32° to the direction of travel, with the face turned inward and toward the approaching player. Signs on the same side are staggered. After stopping, new signs use the last direction of travel, or the camera heading before the first movement. Both legacy Trail Path and Wake Trail settings select this mode.

Body Ring alternates gently tilted cards around the player at low, middle and high elevations. The radius slider adjusts their spread. Old Skyward configurations migrate to Forward Fan. Moving lyrics can use a damped player anchor, or spawn around a stage locked for the current territory. Roadside billboards stay fixed in world coordinates. Cutscene and NPC dialogue hiding defaults on, and combat hiding defaults off. Group Pose follows its own display toggle. Freeze holds entry and exit progress, hover, sweep, lifetimes, particles and shatter. The camera and manual adjustments remain available.

The seven wolf presets are 海盐奶霜狼 (default), 葡萄气泡狼, 蓝莓苏打狼, 奶油橙子狼, 蜜桃气泡狼, 薄荷松石狼 and 彩虹糖霜狼. The last uses a seven-stop rainbow along the selected gradient angle. They capture fonts, bilingual layout, gradient, outline, shadow, decoration, world text size, extrusion, timing and particles. Export a style to the clipboard or import a versioned share code (8 KiB maximum). Place private TTF/OTF files of up to 30 MiB in the top level of the configuration directory's `fonts/` folder and refresh the font list. Share codes carry font names. Translations default to 72% size, while GPose multiline text uses the main font throughout. Global and per-plane opacity multiply. Optional distance fading eases from full manual opacity at 25 m to 35% of it at 75 m. Resetting a pose restores its individual opacity to 100%. Enter a name to save a custom style, or select an existing custom name to overwrite or delete it. Entry effects include Smooth Fade, Float Up, Scale Fade In, Custom and Sweep Reveal. Sweep Reveal follows the line clock for 72% of its duration, clamped between Fade In and 3.2 seconds. Its feathered edge follows the selected sweep direction. Untimed cards use Fade In. Frozen and posed cards show the full face. The optional soft sweep follows the playback position of the current timed line. The final line and preview use Hold. Instrumental titles and posed text have no sweep.

Use the top freeze button in the ordinary world or Group Pose to adjust individual cards. The seven formations include a full ring, mirrored wings and two vertical flanks. Auto split uses lines for multiline input and words or graphemes for a single line. Overflow is grouped evenly in order. Search the current song, select timestamped lines and optionally include translations. Reflow preserves text, translation and individual opacity. Choose the camera or player anchor. A saved target anchor migrates to the camera.

### Phase two effects and scene codes

Plane curvature and contact ripples share a mesh across extrusion, glyphs, glints and sweep. Customize contact ripple speed, motion offsets, easing, entry flash, hover multipliers and sweep tint, direction, width and brightness. Stars default to 20 per line, adjustable from 0 to 80. Glyph knockback divides each row into 10–14 blocks (20–28 for bilingual lines). Single lines retain their full height. Translations separate at the measured row boundary. The closest blocks tumble in the direction of travel, a 0.10-second shockwave reaches the outer blocks, and 20 small sparks flash at the contact point. Frozen scenes replay the same motion. Built-in particle shapes include paw prints, notes, bubbles and snowflakes. Shatter dust uses the particle tint, size, shape and local PNG selected at impact. Refresh the configuration directory’s `particles/` folder to load up to 32 top-level PNGs of at most 128×128 pixels and 1 MiB each. Unavailable textures fall back to round dots. `WL2:` carries all style settings and the texture filename. `WL1:` styles still import.

Export a `WLP1:` portrait snapshot to capture up to 16 intact cards, including translations, anchor distance, relative positions, orientation, size limits and pose adjustments. Import reconstructs the cards at the selected anchor and freezes the scene. The UTF-8 limit is 32 KiB, with 2048 UTF-16 code units per text or translation.

### Slash commands and in-game acceptance

Both `/wl` and `/wlyrics` toggle the settings window without arguments. Add `toggle` to enable or disable and save, `freeze` to freeze or thaw, `clear` to clear the scene, or `preview` for a test lyric. Use `preset <name>` with a built-in Chinese name or a custom name, including spaces. Matching ignores case. A freeze command during automatic GPose freeze overrides it for that session. Leaving restores the previous manual state.

Outside Group Pose, manually frozen subtitles remain visible when hiding the HUD for a screenshot.


- [ ] Cross a lyric in Off, Shatter and Water Ripple. Freeze on a crest or mid-burst, orbit behind the plane, approach the lens, cover half the text with a menu and thaw. Check masking and that the ripple leaves the line alive.
- [ ] Set custom entry and exit offsets, scale and roll. Try each easing curve and breathing. Freeze and thaw all three sweep directions at mid-line with a narrow and a wide colored band.
- [ ] Try the particle paths, shapes and independent tint. Select a transparent PNG, remove it and refresh. Check alpha edges and geometry fallback. Round-trip these choices through a style code.
- [ ] Generate formations with both camera and player anchors. Copy a frozen scene with different per-line adjustments and restore it at another anchor. Compare spacing, facing, particles and opacity. Paste a truncated code and check the scene stays intact.

- [ ] Apply all seven styles. Save, overwrite, recall by a mixed-case name with spaces, reload and delete a custom style.
- [ ] Preview all three built-in effects. Freeze mid-entry, mid-exit and mid-shatter. Orbit and thaw. Check hover, size, opacity and dust positions.
- [ ] Pause, resume and seek in a timed song. Check short lines, a long line and the final line. Toggle the sweep, move behind the text, approach the near plane and cover half the line with the inventory. Check that an instrumental title has no sweep.
- [ ] Set Max Planes to 2. Freeze, generate 17 nonblank lines with intervening blanks in each split formation and check that all 17 lines appear in 16 groups. Adjust and reset one. Check multiline mode, then thaw and verify the normal limit.
- [ ] Try both command aliases. Toggle settings twice, enable or disable, preview and clear. Enter and leave Group Pose from both manual freeze states and exercise the local override.

### Build and release / 构建与发布

```powershell
dotnet build -c Release -warnaserror
# Local automated checks (PowerShell 7)
dotnet run --project tools/VisualTests/VisualTests.csproj -c Release
./tools/Verify-Release.ps1 -UpdateManualPackage
# Optional override for another installation or CI
dotnet build -c Release -warnaserror "-p:DalamudLibPath=D:\build\Dalamud-15.0.4.2"
```

默认引用路径为 ` %APPDATA%\XIVLauncherCN\addon\Hooks\15.0.4.2 `。命令行属性或同名环境变量 `DalamudLibPath` 可覆盖该路径，也支持 `DALAMUD_HOME`。发布包位于 `bin/Release/net10.0-windows/WorldLyrics/latest.zip`。手动安装包为 `dist/WorldLyrics-v0.3.0.zip`，兼容文件名 `dist/WorldLyrics-v0.1.0.zip` 与 `dist/WorldLyrics-v0.2.0.zip` 使用相同内容，将其中 `WorldLyrics/` 整个文件夹解压至自选位置，再在本地开发插件设置中选择其中的 DLL。

The build uses the local CN libraries as references and embeds the MIT-licensed C#/WinRT projection runtime directly into `WorldLyrics.dll` (avoiding global `ComWrappers` registration conflicts across plugin reloads or other plugins). The Release ZIP includes the plugin, its manifest, and license notices. The Windows SDK, the game, Dalamud, music, lyrics and fonts are supplied separately by the host or selected providers.

推送形如 `v0.1.0` 的 Tag 时，GitHub Actions 在 Windows 上使用固定版本的 CN 库构建，检查 ZIP 内容，并向同一个 Release 上传 `WorldLyrics.zip` 和 `pluginmaster.json`。订阅地址会跟随最新正式版本，清单内的下载地址固定到对应 Tag。

Push a `vMAJOR.MINOR.PATCH` tag to build with pinned CN references. GitHub Actions verifies the package and publishes both assets together. Subscribers use the stable latest-release feed. No credentials beyond the workflow's standard GitHub token are required.

### Source layout

| Path | Responsibility |
| --- | --- |
| `Media/` | Windows SMTC session events, the NetEase client playback log and the merged playback timeline |
| `Lyrics/` | LRC parsing, bilingual timestamps, asynchronous providers and disk cache |
| `Rendering/` | System and private fonts, layered text rasterization, RGBA texture LRU, world anchors, clipped planes and projected stars |
| `Plugin.cs` | Dalamud lifecycle, current-line selection, title repeats and scene resets |
| `Configuration.cs`, `SettingsUi.cs` | Saved settings, commands' configuration window and preview |
| `.github/workflows/release.yml` | Tag build, ZIP checks and custom repository feed |

### 许可与用途 / License and purpose

WorldLyrics 是独立的纯视觉娱乐插件。效果仅在本机显示。项目代码使用 MIT 许可，字体、音乐和歌词的权利归各自权利人所有。WorldLyrics 与 Square Enix 及音乐服务商无隶属关系。

WorldLyrics is an independent visual entertainment plugin. Its effects are visible only on the local client. Project code is MIT-licensed. Music, lyrics and fonts remain the property of their respective rights holders. WorldLyrics is unaffiliated with Square Enix or the music providers. [MIT license](LICENSE) · [C#/WinRT](https://github.com/microsoft/CsWinRT) · The NetEase log decoding table is adapted from the MIT-licensed [netease-cloudmusic-detector-py](https://github.com/YouRanCoder/netease-cloudmusic-detector-py) and [dsh-pet-qqmusic](https://github.com/344272586-sketch/dsh-pet-qqmusic).

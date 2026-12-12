using Dalamud.Bindings.ImGui;
using WorldLyrics.Core.DepthOcclusion;
using WorldLyrics.Gallery;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

namespace WorldLyrics;

internal sealed class SettingsUi(Configuration c, LyricLibrary library, WorldScene scene, FontCatalog fonts, ParticleCatalog particles, GallerySettingsUi? galleryUi = null) : IDisposable
{
    public bool Open;
    public bool FocusGalleryTab;
    public enum SceneAction { None, Import, Export, Rearrange, GenerateSelected, LegacyExport, LegacyImport }
    public SceneAction RequestedSceneAction;
    public string PoseStatus = "";
    private Sheet? pickerSheet;
    private readonly SortedSet<int> picked = [];
    private string filter = "";
    private bool includeTranslation;
    internal PortraitLine[] SelectedLyrics() => picked.Select(i => pickerSheet!.Lines[i])
        .Select(l => new PortraitLine(l.Original, includeTranslation && l.Translation.Length > 0 ? l.Translation : null)).ToArray();

    private string shareStatus = "";
    private const int PortraitInputBytes = 3 * SceneShare.MaxText * WorldScene.Capacity;
    private string portraitText = "";
    private string presetName = "";
    private string? requestedPortrait;
    private Task<string>? cacheClear;
    internal bool EditingLrcDirectory { get; private set; }
    internal bool HasPendingSceneWork => requestedPortrait != null || RequestedSceneAction != SceneAction.None;

    public string? TakePortrait()
    {
        var text = requestedPortrait;
        requestedPortrait = null;
        return text;
    }

    internal static readonly (SpawnMode Mode, string Label)[] Placements = [
        (SpawnMode.CameraFront, "镜头前方"), (SpawnMode.PlayerFront, "角色前方"),
        (SpawnMode.ForwardFan, "前方扇形随机"), (SpawnMode.Around360, "360° 周围随机"),
        (SpawnMode.TrailPath, "路侧广告牌（沿路两侧）"),
        (SpawnMode.OverheadRing, "周身环绕漂浮"),
    ];
    private static readonly string[] PlacementNames = Placements.Select(p => p.Label).ToArray();
    private static readonly string[] Effects = ["柔和淡入淡出", "轻浮升起", "缩放淡入", "自定义动效", "流光擦入"];
    private static readonly string[] Formations = ["单条多行", "弧形环绕", "错落阶梯", "纵深斜列", "360° 环形剧场", "双翼对称", "竖排侧翼"];

    private static readonly string[] ShapeNames = ["圆形光点", "菱形", "流星", "弯月", "四角星芒", "爱心", "本地自定义 PNG", "爪印", "音符", "泡泡", "雪花", "闪电", "四叶草"];
    private static readonly string[] GeometryNames = PatternCard.Geometry.Select(shape => ShapeNames[(int)shape]).ToArray();
    private static readonly string[] FillNames = ["纯色", "双色渐变", "彩虹渐变"];

    private static void Section(string title)
    {
        ImGui.Separator();
        ImGui.TextUnformatted(title);
    }

    private static void SmallHint(string text)
    {
        float fontScale = ImGuiP.GetCurrentWindowRead().FontWindowScale;
        ImGui.SetWindowFontScale(fontScale * 0.9f);
        ImGui.PushTextWrapPos();
        ImGui.TextDisabled(text);
        ImGui.PopTextWrapPos();
        ImGui.SetWindowFontScale(fontScale);
    }

    internal static string AnchorHint(Configuration config) => config.LeavesTrail
        ? "路侧广告牌固定在世界坐标，走过后仍留在原地。"
        : config.EffectiveAnchor switch
        {
            WorldAnchorMode.Elastic => "字幕会带一点轻柔弹性跟着角色一起移动，不会走丢。",
            WorldAnchorMode.Stage => "锁定一个地面点位后，无论人走到哪，新字幕都只围绕该点位生成（切图自动清除）。",
            _ => "字幕留在生成时的原地，走开后会甩在身后，回头穿过去可触发碰撞。",
        };

    public bool Draw(Playback playback, string source, Sheet? sheet, bool frozen, Action preview, Action reload, Action toggleFreeze,
        Func<string, string>? depthStatusFor = null, bool holoBoardYielding = false)
    {
        if (!Open)
        {
            EditingLrcDirectory = false;
            return false;
        }
        EditingLrcDirectory = false;
        if (!ReferenceEquals(sheet, pickerSheet))
        {
            pickerSheet = sheet;
            picked.Clear();
        }
        ImGui.SetNextWindowSize(new Vector2(640, 560), ImGuiCond.FirstUseEver);
        bool changed = false;
        if (ImGui.Begin("WorldLyrics · 世界歌词与图片###WorldLyricsSettings", ref Open))
        {
            changed |= ImGui.Checkbox("启用世界空间飘字", ref c.Enabled);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("启用世界图片", ref c.Gallery.Enabled);
            ImGui.SameLine();
            if (ImGui.Button("预览测试歌词")) preview();
            ImGui.SameLine();
            if (ImGui.Button("重新读取当前歌词")) reload();
            ImGui.SameLine();
            if (ImGui.Button(frozen ? "已冻结 · 点击解冻" : "冻结")) toggleFreeze();
            if (playback.Track is { } t)
            {
                ImGui.TextWrapped($"当前播放 · {t.Title} — {t.Artist}");
                ImGui.TextWrapped($"{t.Album}  ·  {t.App}");
            }
            else
            {
                ImGui.TextWrapped("提示：网易云 PC 客户端 3.0+ 可直接读取；也可使用网易云网页版（或 Spotify / QQ 音乐等）。若都识别不到，可搭配 BetterNCM 的 SMTC 插件。");
            }
            string duration = playback.Duration > 0 ? $" / {Time(playback.Duration)}" : "";
            ImGui.TextWrapped($"{playback.Status}  {Time(playback.Position)}{duration}  ·  {source}");
            if (ImGui.BeginTabBar("WorldLyricsTabs"))
            {
                if (ImGui.BeginTabItem("世界空间"))
                {
                    ImGui.Separator();
                    ImGui.TextUnformatted("生成与锚定");
                    int mode = Array.FindIndex(Placements, p => p.Mode == c.Placement);
                    if (ImGui.Combo("生成位置模式", ref mode, PlacementNames, PlacementNames.Length))
                    {
                        c.Placement = Placements[mode].Mode;
                        c.CameraHeading = c.Placement == SpawnMode.CameraFront;
                        changed = true;
                    }
                    int anchorMode = (int)c.EffectiveAnchor;
                    ImGui.BeginDisabled(c.LeavesTrail);
                    if (Choice("锚定方式", ref anchorMode, ["钉在世界坐标", "弹性跟随角色", "定点舞台"]))
                    {
                        c.WorldAnchor = (WorldAnchorMode)anchorMode;
                        changed = true;
                    }
                    ImGui.EndDisabled();
                    SmallHint(AnchorHint(c));
                    if (c.EffectiveAnchor == WorldAnchorMode.Stage)
                    {
                        ImGui.Indent();
                        ImGui.BeginDisabled(!scene.CanLockStage);
                        if (ImGui.Button("锁定当前位置为舞台")) scene.LockStage();
                        ImGui.EndDisabled();
                        ImGui.SameLine();
                        if (ImGui.Button("清除舞台")) scene.ClearStage();
                        ImGui.TextWrapped(scene.StagePosition is { } stage
                            ? $"舞台已锁定  X {stage.X:F1}  Y {stage.Y:F1}  Z {stage.Z:F1}"
                            : "舞台未锁定，字幕以角色当前位置为基准生成。");
                        ImGui.Unindent();
                    }
                    if (c.Placement is SpawnMode.ForwardFan or SpawnMode.Around360 or SpawnMode.TrailPath)
                    {
                        ImGui.Indent();
                        if (c.Placement == SpawnMode.ForwardFan)
                            changed |= ImGui.SliderFloat("扇形左右半角 (°)", ref c.RandomSpreadDeg, 10, 180);
                        if (c.Placement == SpawnMode.Around360)
                            ImGui.TextWrapped("提示：歌词在四周 360° 环绕生成，转动镜头即可看到周围词句");
                        if (c.Placement is SpawnMode.ForwardFan or SpawnMode.Around360)
                        {
                            changed |= ImGui.SliderFloat("随机距离浮动 (±m)", ref c.RandomDistanceRange, 0, 12);
                            changed |= ImGui.SliderFloat("随机高度浮动 (±m)", ref c.RandomElevationRange, 0, 4);
                        }
                        if (c.Placement == SpawnMode.TrailPath)
                            ImGui.TextWrapped("新句沿路左右交替，轮流出现在前方、身侧和镜头可见的斜后方。镜头拉近时会优先选身侧或前方。停步后沿最后的行进方向继续排列。");
                        ImGui.Unindent();
                    }
                    ImGui.Separator();
                    ImGui.TextUnformatted("显示与避让");
                    changed |= ImGui.Checkbox("自动避让游戏菜单窗口", ref c.OccludeByGameWindows);
                    if (DepthOcclusionRenderer.Included)
                    {
                        changed |= ImGui.Checkbox("[实验性] 歌词 3D 深度遮挡", ref c.DepthOcclusion);
                        string rawDepth = depthStatusFor?.Invoke("lyrics") ?? "已关闭";
                        string status = !c.DepthOcclusion ? "已关闭" : (rawDepth == "已关闭" ? "等待可见的 3D 世界内容" : rawDepth);
                        SmallHint($"3D 深度状态：{status}");
                    }
                    else if (depthStatusFor != null)
                    {
                        SmallHint(depthStatusFor("lyrics"));
                    }
                    changed |= ImGui.Checkbox("副本内隐藏", ref c.HideInDuty);
                    ImGui.SameLine();
                    changed |= ImGui.Checkbox("过场动画 / NPC 对话时隐藏", ref c.HideInCutscene);
                    ImGui.SameLine();
                    changed |= ImGui.Checkbox("战斗中隐藏", ref c.HideInCombat);
                    ImGui.Separator();
                    ImGui.TextUnformatted("距离与时长");
                    string distLabel = c.Placement switch
                    {
                        SpawnMode.OverheadRing => "漂浮半径（基准距离 m）",
                        SpawnMode.Around360 => "环绕半径 (m)",
                        _ => "前方距离 (m)",
                    };
                    changed |= ImGui.SliderFloat(distLabel, ref c.Distance, 3, 35, "%.2f", ImGuiSliderFlags.AlwaysClamp);
                    changed |= ImGui.SliderFloat("相对角色脚底高度 (m)", ref c.Elevation, 0.2f, 8, "%.2f", ImGuiSliderFlags.AlwaysClamp);
                    changed |= ImGui.SliderFloat("字号 (m)", ref c.TextHeight, 0.2f, 2);
                    changed |= ImGui.SliderInt("最多共存条数", ref c.MaxPlanes, 1, 16);
                    changed |= ImGui.SliderFloat("淡入 (s)", ref c.FadeIn, 0.05f, 3);
                    changed |= ImGui.SliderFloat("停留 (s)", ref c.Hold, 1, 30);
                    changed |= ImGui.SliderFloat("淡出 (s)", ref c.FadeOut, 0.05f, 3);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("文字与星光"))
                {
                    changed |= DrawVisuals();
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("GPose 摆拍"))
                {
                    Section("显示与冻结");
                    changed |= ImGui.Checkbox("允许 GPose 显示", ref c.EnableGPose);
                    if (c.EnableGPose)
                    {
                        ImGui.Indent();
                        changed |= ImGui.Checkbox("进入 GPose 时自动冻结字幕", ref c.GPoseFreeze);
                        ImGui.Unindent();
                    }
                    Section("摆拍内容与阵型");
                    ImGui.TextUnformatted("摆拍字幕内容（每行一句，按回车换行）：");
                    int capacity = Math.Clamp(System.Text.Encoding.UTF8.GetByteCount(portraitText) + 256, 8192, PortraitInputBytes + 1);
                    ImGui.InputTextMultiline("##PortraitText", ref portraitText, capacity, new Vector2(-1, 72));
                    int anchor = (int)c.Anchor;
                    if (Choice("生成锚点", ref anchor, ["镜头前方", "角色自身"]))
                    {
                        c.Anchor = (PoseAnchorKind)anchor;
                        changed = true;
                    }
                    int formation = (int)c.Formation;
                    if (ImGui.Combo("生成阵型", ref formation, Formations, Formations.Length))
                    {
                        c.Formation = (PoseFormation)formation;
                        changed = true;
                    }
                    if (c.Formation != PoseFormation.Multiline)
                    {
                        ImGui.Indent();
                        int split = (int)c.Split;
                        if (Choice("拆分方式", ref split, ["自动（多行按行，单行按词/字）", "按行", "按单字"]))
                        {
                            c.Split = (PoseSplit)split;
                            changed = true;
                        }
                        ImGui.Unindent();
                    }
                    ImGui.BeginDisabled(string.IsNullOrWhiteSpace(portraitText));
                    if (ImGui.Button("按锚点生成摆拍字幕")) requestedPortrait = portraitText.Trim();
                    ImGui.EndDisabled();
                    ImGui.SameLine();
                    if (ImGui.Button("清空全部字幕")) scene.Clear();
                    if (ImGui.TreeNode("从当前歌曲选句"))
                    {
                        DrawPicker();
                        ImGui.TreePop();
                    }
                    Section("重排与快照");
                    ImGui.BeginDisabled(!scene.Planes.Any(p => p.Recipe == null));
                    if (ImGui.Button("重排当前字幕为所选阵型")) RequestedSceneAction = SceneAction.Rearrange;
                    if (ImGui.Button("导出摆拍快照到剪贴板")) RequestedSceneAction = SceneAction.Export;
                    ImGui.EndDisabled();
                    ImGui.SameLine();
                    if (ImGui.Button("从剪贴板导入摆拍快照")) RequestedSceneAction = SceneAction.Import;
                    if (ImGui.TreeNode("完整冻结场景（WLS1）"))
                    {
                        ImGui.BeginDisabled(!scene.Frozen || scene.Planes.Count == 0);
                        if (ImGui.Button("复制冻结场景码")) RequestedSceneAction = SceneAction.LegacyExport;
                        ImGui.EndDisabled();
                        ImGui.SameLine();
                        if (ImGui.Button("从剪贴板还原并冻结场景")) RequestedSceneAction = SceneAction.LegacyImport;
                        ImGui.TreePop();
                    }
                    if (PoseStatus.Length > 0) ImGui.TextWrapped(PoseStatus);
                    if (scene.Selected != null) Section("单牌微调");
                    DrawPoseControls();
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("音乐与歌词"))
                {
                    Section("歌词来源");
                    changed |= ImGui.InputText("本地 LRC 目录", ref c.LrcDirectory, 512);
                    EditingLrcDirectory = ImGui.IsItemActive();
                    if (string.IsNullOrWhiteSpace(c.LrcDirectory)) ImGui.TextWrapped($"默认目录  {library.DefaultDirectory}");
                    changed |= ImGui.Checkbox("查询 LRCLIB", ref c.UseLrclib);
                    changed |= ImGui.Checkbox("允许网易云公开接口（听中文歌或需要翻译建议勾选）", ref c.UseNetEase);
                    changed |= ImGui.Checkbox("允许 QQ 音乐公开接口（用 QQ 音乐客户端或听腾讯曲库建议勾选）", ref c.UseQqMusic);
                    changed |= ImGui.Checkbox("读取网易云 PC 客户端播放状态（cloudmusic.elog）", ref c.UseNeteaseClient);
                    if (c.UseNeteaseClient)
                        ImGui.TextWrapped("直接读取网易云 3.0+ 客户端的本地播放日志，无需 BetterNCM，支持暂停、拖动进度和歌曲 ID 精确匹配；日志不可用时自动回退到 SMTC。歌词仍来自本地 LRC 或上方已勾选的在线来源，客户端的歌曲 ID 会用于精确取词。");
                    ImGui.TextWrapped("播放器提示：支持网易云 PC 客户端、网易云网页版（Edge/Chrome）、Spotify、Apple Music、QQ 音乐；其他客户端需向系统发布 SMTC 媒体会话。");
                    Section("歌词显示与同步");
                    changed |= ImGui.Checkbox("显示翻译行", ref c.Translation);
                    changed |= ImGui.SliderInt("SMTC 偏移 (ms，正值提前)", ref c.OffsetMs, -5000, 5000);
                    Section("歌词缓存");
                    ImGui.BeginDisabled(cacheClear is { IsCompleted: false });
                    if (ImGui.Button("清理歌词缓存")) cacheClear = Task.Run(ClearCache);
                    ImGui.EndDisabled();
                    if (cacheClear != null)
                        ImGui.TextWrapped(cacheClear.IsCompleted ? cacheClear.GetAwaiter().GetResult() : "正在清理歌词缓存…");
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("纯音乐"))
                {
                    changed |= DrawInstrumental();
                    ImGui.EndTabItem();
                }
                if (galleryUi != null)
                {
                    var tabFlags = FocusGalleryTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                    FocusGalleryTab = false;
                    if (ImGui.BeginTabItem("世界图片", tabFlags))
                    {
                        ImGui.PushID("gallery");
                        try { changed |= galleryUi.Draw(depthStatusFor?.Invoke("gallery") ?? "已关闭"); }
                        finally { ImGui.PopID(); }
                        ImGui.EndTabItem();
                    }
                }
                if (ImGui.BeginTabItem("悬浮板"))
                {
                    changed |= DrawBoardSettings(depthStatusFor?.Invoke("board") ?? "已关闭", holoBoardYielding);
                    ImGui.EndTabItem();
                }
                ImGui.EndTabBar();
            }
        }
        ImGui.End();
        return changed;
    }

    internal string BoardStatus => !c.Board.Enabled ? "已关闭" : scene.Board.Mode switch
    {
        BoardMode.Stay => "原地留驻",
        BoardMode.Showcase => "眼前展示",
        BoardMode.Orbit => "停步环绕",
        _ => c.Board.LeftShoulder ? "左肩跟随" : "右肩跟随",
    };

    private bool DrawBoardSettings(string depthStatus, bool holoBoardYielding)
    {
        var b = c.Board;
        if (holoBoardYielding)
        {
            ImGui.TextColored(new Vector4(0.55f, 0.85f, 1f, 1f),
                "已检测到 WorldHolo 悬浮板正在启用并独占接管，本插件内置悬浮板已自动退让（在 WorldHolo 中停用悬浮板后自动恢复）。");
            ImGui.Separator();
        }
        bool changed = ImGui.Checkbox("启用随行悬浮板", ref b.Enabled);
        if (changed && !b.Enabled) scene.Board.Reset();
        ImGui.SameLine();
        ImGui.TextDisabled(holoBoardYielding && b.Enabled ? "已退让给 WorldHolo" : BoardStatus);
        ImGui.BeginDisabled(!b.Enabled);
        BoardButtons();
        ImGui.EndDisabled();
        changed |= ImGui.Checkbox("显示迷你控制条", ref b.ShowBar);
        if (DepthOcclusionRenderer.Included)
        {
            changed |= ImGui.Checkbox("[实验性] 留驻/展示时 3D 深度遮挡", ref b.DepthOcclusion);
            string hint = !b.DepthOcclusion ? "已关闭"
                : scene.Board.Mode is not (BoardMode.Stay or BoardMode.Showcase) && !scene.Frozen
                    ? "当前为跟随/环绕模式，暂不遮挡（切为留驻或冻结时自动生效）"
                    : depthStatus == "已关闭" ? "等待可见的 3D 世界内容" : depthStatus;
            SmallHint($"3D 深度状态：{hint}");
        }
        Section("位置与跟随");
        int shoulder = b.LeftShoulder ? 1 : 0;
        if (Choice("肩侧", ref shoulder, ["右肩", "左肩"])) { b.LeftShoulder = shoulder == 1; changed = true; }
        changed |= ImGui.SliderFloat("肩侧距离（米）", ref b.Side, 0.2f, 3, "%.2f");
        changed |= ImGui.SliderFloat("前后偏移（米）", ref b.Forward, -3, 3, "%.2f");
        changed |= ImGui.SliderFloat("离地高度（米）", ref b.Height, 0.3f, 3.5f, "%.2f");
        int facing = b.FacePlayerHeading ? 1 : 0;
        if (Choice("朝向", ref facing, ["阻尼面向镜头", "跟随角色朝向"])) { b.FacePlayerHeading = facing == 1; changed = true; }
        changed |= ImGui.Checkbox("停步后自动环绕", ref b.AutoOrbit);
        Section("星轨悬镜");
        SmallHint("正文与译文同步「文字与星光」的字体、配色、发光和扫光。");
        changed |= ImGui.SliderFloat("悬浮板尺寸倍率", ref b.Scale, 0.5f, 2, "%.2f");
        changed |= ImGui.SliderFloat("正文字号倍率", ref b.TextScale, 0.5f, 2, "%.2f");
        changed |= ImGui.ColorEdit3("星轨弧环颜色", ref b.RingColor);
        changed |= ImGui.SliderFloat("星轨透明度", ref b.RingOpacity, 0, 1, "%.2f");
        changed |= ImGui.ColorEdit3("星芒光核颜色", ref b.CoreColor);
        return changed;
    }

    private void BoardButtons()
    {
        if (ImGui.SmallButton("跟随")) scene.Board.SetMode(BoardMode.Follow);
        ImGui.SameLine();
        if (ImGui.SmallButton("留驻")) scene.Board.SetMode(BoardMode.Stay);
        ImGui.SameLine();
        if (ImGui.SmallButton("环绕")) scene.Board.ToggleMode(BoardMode.Orbit);
    }

    private float barAlpha = 0.38f;
    internal void DrawBoardBar()
    {
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().WorkPos + new Vector2(32, 160), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowBgAlpha(0.52f);
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, barAlpha);
        if (ImGui.Begin("悬浮板控制条###WorldLyricsBoardBar", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoDocking))
        {
            var origin = ImGui.GetCursorScreenPos();
            float h = ImGui.GetTextLineHeight();
            ImGui.InvisibleButton("##拖动", new Vector2(h * 0.85f, h));
            var list = ImGui.GetWindowDrawList();
            uint color = ImGui.GetColorU32(ImGuiCol.TextDisabled);
            for (int i = 0; i < 2; i++)
            {
                var top = origin + new Vector2(h * (0.28f + 0.21f * i), h * 0.20f);
                list.AddLine(top, top + new Vector2(0, h * 0.60f), color);
            }
            bool dragging = ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left);
            if (dragging) ImGui.SetWindowPos(ImGui.GetWindowPos() + ImGui.GetIO().MouseDelta);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("拖动控制条");
            ImGui.SameLine();
            BoardButtons();
            barAlpha = float.Lerp(barAlpha, dragging || ImGui.IsWindowHovered() ? 1 : 0.38f,
                1 - MathF.Exp(-10 * ImGui.GetIO().DeltaTime));
        }
        ImGui.End();
        ImGui.PopStyleVar();
    }

    private bool DrawInstrumental()
    {
        Section("纯音乐展示");
        bool changed = ImGui.Checkbox("无同步歌词时启用纯音乐展示", ref c.Atmosphere);
        if (!c.Atmosphere) return changed;
        ImGui.Indent();
        int mode = (int)c.InstrumentalDisplay;
        if (Choice("纯音乐展示模式", ref mode, ["仅显示曲名", "仅飘图案", "曲名 + 图案"]))
        {
            c.InstrumentalDisplay = (InstrumentalMode)mode;
            changed = true;
        }
        if (c.ShowsTitles)
        {
            Section("曲名设置");
            ImGui.Indent();
            changed |= ImGui.InputText("标题格式", ref c.TitleFormat, 256);
            ImGui.TextUnformatted("{title} 曲名    {artist} 艺术家    {album} 专辑");
            changed |= ImGui.Checkbox("跑图时重现标题", ref c.Repeat);
            if (c.Repeat)
            {
                ImGui.Indent();
                changed |= ImGui.SliderFloat("重现间隔 (s)", ref c.RepeatSeconds, 5, 180, "%.1f", ImGuiSliderFlags.AlwaysClamp);
                changed |= ImGui.SliderFloat("累计移动距离 (m，0 关闭)", ref c.RepeatMeters, 0, 500, "%.1f", ImGuiSliderFlags.AlwaysClamp);
                ImGui.Unindent();
            }
            changed |= ImGui.Checkbox("氛围标题星光", ref c.AmbientStars);
            ImGui.Unindent();
        }
        if (c.ShowsPatterns)
        {
            Section("图案牌设置");
            ImGui.Indent();
            int source = (int)c.PatternSource;
            if (Choice("图案来源", ref source, ["跟随字幕粒子形状", "随机几何图案", "指定内置形状", "本地自定义 PNG"]))
            {
                c.PatternSource = (PatternSource)source;
                changed = true;
            }
            if (c.PatternSource == PatternSource.BuiltIn)
            {
                ImGui.Indent();
                int index = Array.IndexOf(PatternCard.Geometry, c.PatternShape);
                if (Choice("内置形状", ref index, GeometryNames))
                {
                    c.PatternShape = PatternCard.Geometry[index];
                    changed = true;
                }
                ImGui.Unindent();
            }
            if (c.PatternSource == PatternSource.LocalPng)
            {
                ImGui.Indent();
                changed |= ChooseTexture(ref c.PatternTexture);
                ImGui.Unindent();
            }
            changed |= ImGui.SliderFloat("生成间隔 (s)", ref c.PatternInterval, 1.5f, 30, "%.1f", ImGuiSliderFlags.AlwaysClamp);
            changed |= ImGui.SliderFloat("图案尺寸倍率", ref c.PatternScale, 0.6f, 3, "%.2f", ImGuiSliderFlags.AlwaysClamp);
            ImGui.Unindent();
        }
        ImGui.Unindent();
        return changed;
    }

    private void DrawPicker()
    {
        if (pickerSheet is not { Lines.Length: > 0 })
        {
            ImGui.TextUnformatted("当前没有已加载的歌词。");
            return;
        }
        ImGui.InputText("关键词过滤", ref filter, 256);
        ImGui.Checkbox("带译文生成", ref includeTranslation);
        ImGui.SameLine();
        if (ImGui.Button("全清勾选")) picked.Clear();
        if (ImGui.BeginChild("##LyricsList", new Vector2(0, 155)))
        {
            int rendered = 0;
            for (int i = 0; i < pickerSheet.Lines.Length; i++)
            {
                var lyric = pickerSheet.Lines[i];
                if (string.IsNullOrWhiteSpace(lyric.Original) ||
                    !(lyric.Original.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                      lyric.Translation.Contains(filter, StringComparison.OrdinalIgnoreCase))) continue;
                if (rendered == 512)
                {
                    ImGui.TextUnformatted("仅显示前 512 条匹配歌词，可输入更具体的关键词。");
                    break;
                }
                rendered++;
                ImGui.PushID(i);
                bool selected = picked.Contains(i);
                if (ImGui.Checkbox("##Pick", ref selected))
                {
                    if (selected) picked.Add(i); else picked.Remove(i);
                }
                ImGui.SameLine();
                ImGui.TextWrapped($"[{Time(lyric.Ms / 1000d)}] {lyric.Original}");
                if (includeTranslation && lyric.Translation.Length != 0) ImGui.TextWrapped(lyric.Translation);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
        ImGui.BeginDisabled(picked.Count == 0);
        if (ImGui.Button("按所选阵型生成选中句")) RequestedSceneAction = SceneAction.GenerateSelected;
        ImGui.SameLine();
        if (ImGui.Button("填入自定义输入框"))
        {
            var lines = SelectedLyrics();
            long bytes = lines.Sum(l => (long)System.Text.Encoding.UTF8.GetByteCount(l.Text) +
                (l.Translation == null ? 0 : 1 + System.Text.Encoding.UTF8.GetByteCount(l.Translation))) + lines.Length - 1;
            if (bytes <= PortraitInputBytes)
                portraitText = string.Join("\n", lines.Select(l => l.Translation == null ? l.Text : l.Text + "\n" + l.Translation));
            else PoseStatus = "所选歌词超出输入框容量，请减少选句。";
        }
        ImGui.EndDisabled();
    }

    private bool DrawVisuals()
    {
        bool changed = false;
        var before = c.Raster;
        if (ImGui.CollapsingHeader("风格预设与分享码", ImGuiTreeNodeFlags.DefaultOpen)) changed |= DrawPresets();
        if (ImGui.CollapsingHeader("字体与双语排版")) changed |= DrawTypography();
        if (ImGui.CollapsingHeader("色彩、渐变、描边与阴影")) changed |= DrawMaterial();
        if (ImGui.CollapsingHeader("3D 厚度与极简装饰"))
        {
            Section("立体与牌面形态");
            changed |= ImGui.Checkbox("3D 立体厚度", ref c.Extrusion);
            if (c.Extrusion)
            {
                ImGui.Indent();
                changed |= ImGui.SliderFloat("挤压厚度 (m)", ref c.Thickness, 0.02f, 0.45f);
                changed |= ImGui.SliderInt("背衬层数", ref c.ExtrusionLayers, 2, 8);
                ImGui.Unindent();
            }
            if (Slider("单牌弧面弯曲度", c.Dynamics.PlaneCurvature, -1, 1, out var curvature))
            {
                c.Dynamics = c.Dynamics with { PlaneCurvature = curvature };
                changed = true;
            }
            changed |= ImGui.Checkbox("背面自动翻转正读", ref c.ReadableBackface);
            Section("极简装饰");
            DrawDecoration();
        }
        var original = c.Dynamics;
        if (ImGui.CollapsingHeader("动效与扫光")) changed |= DrawMotion();
        if (ImGui.CollapsingHeader("字幕星光粒子（常驻）")) changed |= DrawParticles();
        if (ImGui.CollapsingHeader("人物碰撞交互")) changed |= DrawInteraction();
        return changed || before != c.Raster || original != c.Dynamics;
    }

    private bool DrawMotion()
    {
        var d = c.Dynamics;
        bool changed = false;
        int effect = (int)c.EntryEffect;
        if (ImGui.Combo("出入场动效", ref effect, Effects, Effects.Length))
        {
            c.EntryEffect = (EntryEffect)effect;
            changed = true;
        }
        if (c.EntryEffect == EntryEffect.Custom)
        {
            ImGui.Indent();
            var entry = d.EntryOffset;
            var exit = d.ExitOffset;
            if (ImGui.SliderFloat3("入场位移 (右/上/法向 m)", ref entry, -3, 3, "%.2f", ImGuiSliderFlags.AlwaysClamp)) d = d with { EntryOffset = entry };
            if (ImGui.SliderFloat3("退场位移 (右/上/法向 m)", ref exit, -3, 3, "%.2f", ImGuiSliderFlags.AlwaysClamp)) d = d with { ExitOffset = exit };
            if (Slider("起始缩放", d.StartScale, 0.25f, 2.5f, out var v)) d = d with { StartScale = v };
            if (Slider("结束缩放", d.EndScale, 0.25f, 2.5f, out v)) d = d with { EndScale = v };
            if (Slider("入场旋转 (°)", d.EntryRoll, -30, 30, out v)) d = d with { EntryRoll = v };
            if (Slider("退场旋转 (°)", d.ExitRoll, -30, 30, out v)) d = d with { ExitRoll = v };
            if (Slider("入场闪光强度", d.EntryFlash, 0, 1, out v)) d = d with { EntryFlash = v };
            int curve = (int)d.Curve;
            if (Choice("缓动曲线", ref curve, ["Linear", "OutCubic", "EaseInOutSine", "BackOut", "Smooth"])) d = d with { Curve = (MotionCurve)curve };
            ImGui.Unindent();
        }
        changed |= ImGui.Checkbox("当前句柔和扫光", ref c.LyricSweep);
        if (c.LyricSweep)
        {
            ImGui.Indent();
            var color = d.SweepColor;
            bool own = d.OwnSweepColor;
            if (ImGui.Checkbox("独立扫光颜色", ref own)) d = d with { OwnSweepColor = own };
            if (own)
            {
                ImGui.Indent();
                if (ImGui.ColorEdit3("扫光颜色", ref color)) d = d with { SweepColor = color };
                ImGui.Unindent();
            }
            if (Slider("光带半宽 (字幕宽度比例)", d.SweepWidth, 0.03f, 0.4f, out var v)) d = d with { SweepWidth = v };
            if (Slider("扫光亮度倍率", d.SweepBrightness, 0, 2, out v)) d = d with { SweepBrightness = v };
            ImGui.Unindent();
        }
        if (c.LyricSweep || c.EntryEffect == EntryEffect.SweepReveal)
        {
            ImGui.Indent();
            int direction = (int)d.SweepDirection;
            if (Choice("扫光 / 擦入方向", ref direction, ["左→右", "中心向外", "右→左"])) d = d with { SweepDirection = (SweepDirection)direction };
            ImGui.Unindent();
        }
        changed |= ImGui.Checkbox("悬浮呼吸", ref c.Hover);
        if (c.Hover)
        {
            ImGui.Indent();
            if (Slider("呼吸速度倍率", d.BreathHz / (1.1f / MathF.Tau), 0, 8, out var v)) d = d with { BreathHz = v * (1.1f / MathF.Tau) };
            if (Slider("呼吸幅度倍率", d.BreathAmplitude / 0.045f, 0, 6, out v)) d = d with { BreathAmplitude = v * 0.045f };
            ImGui.Unindent();
        }
        c.Dynamics = d;
        return changed;
    }

    private bool DrawParticles()
    {
        var d = c.Dynamics;
        bool changed = ImGui.Checkbox("启用字幕星光粒子", ref c.Particles);
        if (c.Particles)
        {
            ImGui.Indent();
            changed |= ImGui.SliderInt("每句粒子数", ref c.ParticleCount, 0, VisualStyle.MaxParticles, "%d", ImGuiSliderFlags.AlwaysClamp);
            bool follow = d.FollowGlow;
            if (ImGui.Checkbox("粒子跟随文字与发光颜色", ref follow)) d = d with { FollowGlow = follow };
            var color = d.ParticleColor;
            if (!follow)
            {
                ImGui.Indent();
                if (ImGui.ColorEdit3("粒子颜色", ref color)) d = d with { ParticleColor = color };
                ImGui.Unindent();
            }
            if (Slider("粒子尺寸倍率", d.ParticleSize, 0.25f, 3, out var v)) d = d with { ParticleSize = v };
            if (Slider("粒子速度倍率", d.ParticleSpeed, 0, 4, out v)) d = d with { ParticleSpeed = v };
            int direction = (int)d.Drift, shape = (int)d.Shape;
            if (Choice("飘动方向", ref direction, ["向上", "向下", "环绕", "四散", "横向微风"])) d = d with { Drift = (ParticleDrift)direction };
            if (Choice("粒子形状", ref shape, ShapeNames)) d = d with { Shape = (ParticleShape)shape };
            if (d.Shape == ParticleShape.CustomPng)
            {
                ImGui.Indent();
                var texture = d.ParticleTexture;
                if (ChooseTexture(ref texture)) d = d with { ParticleTexture = texture };
                ImGui.Unindent();
            }
            ImGui.Unindent();
        }
        c.Dynamics = d;
        return changed;
    }

    private bool ChooseTexture(ref string texture)
    {
        var before = texture;
        if (ImGui.BeginCombo("本地贴图", texture == "" ? "圆形光点（默认）" : texture))
        {
            if (ImGui.Selectable("圆形光点（默认）", texture == "")) texture = "";
            foreach (var name in particles.Names)
                if (ImGui.Selectable(name, texture == name)) texture = name;
            ImGui.EndCombo();
        }
        DrawTextureLibrary();
        if (texture.Length != 0 && !particles.Contains(texture))
            ImGui.TextUnformatted("所选贴图不可用，已回退到圆形光点。");
        return texture != before;
    }

    private void DrawTextureLibrary()
    {
        ImGui.TextWrapped(particles.DirectoryPath);
        if (ImGui.Button("刷新本地粒子")) particles.Refresh();
        ImGui.TextWrapped(particles.Status);
    }

    private bool DrawInteraction()
    {
        ReadOnlySpan<InteractionMode> modes = [InteractionMode.None, InteractionMode.Shatter, InteractionMode.Crystal, InteractionMode.WaterRipple, InteractionMode.Meteor];
        var d = c.Dynamics;
        int index = modes.IndexOf(d.Interaction);
        bool changed = Choice("碰撞效果", ref index, ["关闭", "光尘破碎", "字块撞飞", "水波涟漪", "流星坠落"]);
        if (changed)
        {
            d = d with { Interaction = modes[index] };
            c.Shatter = d.Interaction != InteractionMode.None;
        }
        if (d.Interaction is InteractionMode.Shatter or InteractionMode.Crystal)
        {
            ImGui.Indent();
            bool dust = d.Interaction == InteractionMode.Shatter;
            changed |= ImGui.SliderFloat(dust ? "逸散强度" : "字块撞飞强度", ref c.ShatterStrength, 0.25f, 2, "%.2f", ImGuiSliderFlags.AlwaysClamp);
            if (dust) ImGui.TextWrapped("破碎粒子外观复用上方『字幕星光粒子』的形状、配色与尺寸设置");
            ImGui.Unindent();
        }
        if (d.Interaction == InteractionMode.WaterRipple)
        {
            ImGui.Indent();
            if (Slider("涟漪强度", d.RippleStrength, 0, 2, out var value)) d = d with { RippleStrength = value };
            if (Slider("水波扩散速度 (m/s)", d.RippleSpeed, 0.5f, 8, out value)) d = d with { RippleSpeed = value };
            if (Slider("波纹频率 (周期/m)", d.RippleFrequency, 0.5f, 5, out value)) d = d with { RippleFrequency = value };
            ImGui.Unindent();
        }
        if (d.Interaction == InteractionMode.Meteor)
            ImGui.TextWrapped("穿过字幕时，微光从接触处扫过字面。每次随机有 3～6 颗与字幕光尘同款的粒子拖着短尾，先后坠落。");
        c.Dynamics = d;
        return changed;
    }

    private static bool Slider(string label, float current, float min, float max, out float value)
    {
        value = current;
        return ImGui.SliderFloat(label, ref value, min, max, "%.2f", ImGuiSliderFlags.AlwaysClamp);
    }

    private static bool Choice(string label, ref int current, string[] options) =>
        ImGui.Combo(label, ref current, options, options.Length);

    private bool DrawTypography()
    {
        Section("通用排版");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.48f);
        bool changed = ChooseFont("原文字体", ref c.Font);
        ImGui.SameLine();
        var bold = c.Raster.Bold;
        if (ImGui.Checkbox("粗体", ref bold))
            c.Raster = c.Raster with { Bold = bold };
        ImGui.SameLine();
        var italic = c.Raster.Italic;
        if (ImGui.Checkbox("斜体", ref italic))
            c.Raster = c.Raster with { Italic = italic };
        var letterSpacing = c.Raster.LetterSpacing;
        if (ImGui.SliderFloat("字距 (px)", ref letterSpacing, -3, 20, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            c.Raster = c.Raster with { LetterSpacing = letterSpacing };
        var lineSpacing = c.Raster.LineSpacing;
        if (ImGui.SliderFloat("行距 (px)", ref lineSpacing, -8, 32, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            c.Raster = c.Raster with { LineSpacing = lineSpacing };
        Section("译文排版");
        var translationFont = c.Raster.TranslationFont;
        if (ChooseFont("译文字体", ref translationFont, allowFollow: true))
            c.Raster = c.Raster with { TranslationFont = translationFont };
        var translationScale = c.Raster.TranslationScale;
        if (ImGui.SliderFloat("译文字号比例", ref translationScale, 0.5f, 1.2f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            c.Raster = c.Raster with { TranslationScale = translationScale };
        var translationOpacity = c.Raster.TranslationOpacity;
        if (ImGui.SliderFloat("译文透明度", ref translationOpacity, 0.3f, 1, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            c.Raster = c.Raster with { TranslationOpacity = translationOpacity };
        var translationOwnColor = c.Raster.TranslationOwnColor;
        if (ImGui.Checkbox("译文独立颜色", ref translationOwnColor))
            c.Raster = c.Raster with { TranslationOwnColor = translationOwnColor };
        if (c.Raster.TranslationOwnColor)
        {
            ImGui.Indent();
            var translationColor = c.Raster.TranslationColor;
            if (ImGui.ColorEdit3("译文颜色", ref translationColor))
                c.Raster = c.Raster with { TranslationColor = translationColor };
            ImGui.Unindent();
        }
        if (ImGui.TreeNode("本地字体目录与刷新"))
        {
            ImGui.TextWrapped($"本地字体目录  {fonts.DirectoryPath}");
            if (ImGui.Button("刷新本地字体"))
            {
                fonts.Refresh();
                scene.RefreshInk(fontsChanged: true);
            }
            ImGui.TextWrapped(fonts.Status);
            ImGui.TreePop();
        }
        return changed;
    }

    private bool ChooseFont(string label, ref string value, bool allowFollow = false)
    {
        bool changed = false;
        if (!ImGui.BeginCombo(label, value.Length == 0 ? "跟随原文" : value)) return false;
        if (allowFollow && ImGui.Selectable("跟随原文", value.Length == 0)) { value = ""; changed = true; }
        foreach (string font in fonts.Choices)
        {
            if (ImGui.Selectable(font, value == font)) { value = font; changed = true; }
            if (font == value) ImGui.SetItemDefaultFocus();
        }
        ImGui.EndCombo();
        return changed;
    }

    private bool DrawMaterial()
    {
        Section("文字填色");
        int fill = (int)c.Raster.Fill;
        if (Choice("填色模式", ref fill, FillNames)) c.Raster = c.Raster.WithFill((FillMode)fill);
        bool changed = ImGui.ColorEdit3("文字颜色", ref c.Color);
        if (c.Raster.Fill != FillMode.Solid)
        {
            ImGui.Indent();
            if (c.Raster.Fill == FillMode.Gradient)
            {
                var end = c.Raster.GradientEnd;
                if (ImGui.ColorEdit3("渐变结束颜色", ref end)) c.Raster = c.Raster with { GradientEnd = end };
            }
            if (Slider("渐变角度 (°)", c.Raster.GradientAngle, 0, 360, out var angle))
                c.Raster = c.Raster with { GradientAngle = angle };
            ImGui.Unindent();
        }
        Section("光效与层次");
        changed |= ImGui.ColorEdit3("发光颜色", ref c.Glow);
        changed |= ImGui.SliderFloat("发光强度", ref c.GlowStrength, 0, 2, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        var outline = c.Raster.Outline;
        if (ImGui.Checkbox("独立描边", ref outline))
            c.Raster = c.Raster with { Outline = outline };
        if (c.Raster.Outline)
        {
            ImGui.Indent();
            var outlineColor = c.Raster.OutlineColor;
            if (ImGui.ColorEdit3("描边颜色", ref outlineColor))
                c.Raster = c.Raster with { OutlineColor = outlineColor };
            var outlineWidth = c.Raster.OutlineWidth;
            if (ImGui.SliderFloat("描边粗细 (px)", ref outlineWidth, 0.5f, 8, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                c.Raster = c.Raster with { OutlineWidth = outlineWidth };
            ImGui.Unindent();
        }
        var shadow = c.Raster.Shadow;
        if (ImGui.Checkbox("柔和投影", ref shadow))
            c.Raster = c.Raster with { Shadow = shadow };
        SmallHint("在文字背面叠加柔边阴影，亮背景或强光场景下更清晰。");
        if (c.Raster.Shadow)
        {
            ImGui.Indent();
            var shadowColor = c.Raster.ShadowColor;
            if (ImGui.ColorEdit3("阴影颜色", ref shadowColor))
                c.Raster = c.Raster with { ShadowColor = shadowColor };
            var shadowX = c.Raster.ShadowX;
            if (ImGui.SliderFloat("阴影 X 偏移 (px)", ref shadowX, -20, 20, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                c.Raster = c.Raster with { ShadowX = shadowX };
            var shadowY = c.Raster.ShadowY;
            if (ImGui.SliderFloat("阴影 Y 偏移 (px)", ref shadowY, -20, 20, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                c.Raster = c.Raster with { ShadowY = shadowY };
            var shadowOpacity = c.Raster.ShadowOpacity;
            if (ImGui.SliderFloat("阴影透明度", ref shadowOpacity, 0, 1, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                c.Raster = c.Raster with { ShadowOpacity = shadowOpacity };
            ImGui.Unindent();
        }
        Section("全局透明与远景");
        changed |= ImGui.SliderFloat("全局字幕不透明度", ref c.Opacity, 0.15f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        changed |= ImGui.Checkbox("远景距离淡化", ref c.DistanceFade);
        return changed;
    }

    internal static readonly (DecorationKind Kind, string Label)[] Decorations = [
        (DecorationKind.None, "无"),
        (DecorationKind.OrbitalSingle, "星轨刻度徽（单边）"),
        (DecorationKind.OnsetSingle, "起音弦徽（单边）"),
        (DecorationKind.OrbitalDual, "星轨微纹（双边）"),
        (DecorationKind.TuningPinDual, "音叉折光（双边）"),
        (DecorationKind.ResonanceDual, "流光星芒（双边）"),
    ];
    private static readonly string[] DecorationNames = Decorations.Select(d => d.Label).ToArray();

    private void DrawDecoration()
    {
        int index = Array.FindIndex(Decorations, d => d.Kind == c.Raster.Decoration);
        if (index < 0) index = 0;
        if (ImGui.Combo("装饰", ref index, DecorationNames, DecorationNames.Length))
            c.Raster = c.Raster with { Decoration = Decorations[index].Kind };
        if (!RasterStyle.IsActiveDecoration(c.Raster.Decoration) || c.Raster.Decoration == DecorationKind.None) return;
        ImGui.Indent();
        var decorationColor = c.Raster.DecorationColor;
        if (ImGui.ColorEdit3("静默底色", ref decorationColor))
            c.Raster = c.Raster with { DecorationColor = decorationColor };
        var decorationWidth = Math.Clamp(c.Raster.DecorationWidth, 0.5f, 8f);
        if (ImGui.SliderFloat("装饰尺寸", ref decorationWidth, 0.5f, 8f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            c.Raster = c.Raster with { DecorationWidth = decorationWidth };
        var decorationPadding = c.Raster.DecorationPadding;
        if (ImGui.SliderFloat("与文字间距 (px)", ref decorationPadding, 0, 32, "%.1f", ImGuiSliderFlags.AlwaysClamp))
            c.Raster = c.Raster with { DecorationPadding = decorationPadding };
        var decorationOpacity = c.Raster.DecorationOpacity;
        if (ImGui.SliderFloat("静默透明度", ref decorationOpacity, 0, 1, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            c.Raster = c.Raster with { DecorationOpacity = decorationOpacity };
        SmallHint("设为 0 时平时隐身；生产 / 采集状态反馈由下方『昼夜与生活玩法联动』中的开关控制。");
        ImGui.Unindent();
    }

    private bool DrawPresets()
    {
        bool changed = false;
        var active = c.FindPreset(c.PresetName);
        string label = active != null && active.Style == VisualStyle.Capture(c) ? active.Name : "自定义参数";
        if (ImGui.BeginCombo("风格预设", label))
        {
            var list = c.ActivePresets.ToArray();
            if (list.Length == 0)
            {
                ImGui.TextDisabled("暂无预设（可在下方输入名称保存新预设）");
            }
            else
            {
                float deleteWidth = ImGui.CalcTextSize("删除").X + ImGui.GetStyle().FramePadding.X * 2f;
                float gap = ImGui.GetStyle().ItemSpacing.X;
                for (int i = 0; i < list.Length; i++)
                {
                    var preset = list[i];
                    ImGui.PushID(i);
                    float rowWidth = Math.Max(48f, ImGui.GetContentRegionAvail().X - deleteWidth - gap);
                    if (ImGui.Selectable(preset.Name, preset.Name == label, ImGuiSelectableFlags.None, new Vector2(rowWidth, 0)))
                    {
                        changed |= c.ApplyPreset(preset.Name);
                        presetName = c.CustomPresets.Contains(preset) ? preset.Name : "";
                    }
                    ImGui.SameLine(0, gap);
                    if (ImGui.SmallButton("删除"))
                    {
                        if (c.DeletePreset(preset.Name))
                        {
                            if (Configuration.SameName(presetName, preset.Name)) presetName = "";
                            changed = true;
                        }
                    }
                    ImGui.PopID();
                }
            }
            ImGui.EndCombo();
        }
        ImGui.InputText("自定义预设名称", ref presetName, 128);
        string name = presetName.Trim();
        var existing = c.FindPreset(name);
        bool custom = existing != null && c.CustomPresets.Contains(existing);
        ImGui.BeginDisabled(name.Length == 0 || existing != null && !custom);
        if (ImGui.Button(custom ? "覆盖自定义预设" : "保存自定义预设")) changed |= c.SavePreset(name);
        ImGui.EndDisabled();
        if (ImGui.Button("导出分享码到剪贴板"))
        {
            try
            {
                ImGui.SetClipboardText(StyleShare.Export(c));
                shareStatus = "已复制风格分享码。";
            }
            catch (FormatException) { shareStatus = "当前风格包含无效值，无法导出。"; }
        }
        ImGui.SameLine();
        if (ImGui.Button("从剪贴板导入"))
        {
            if (StyleShare.TryImport(ImGui.GetClipboardTextU8(), c, out shareStatus))
            {
                presetName = "";
                changed = true;
            }
        }
        if (shareStatus.Length > 0) ImGui.TextWrapped(shareStatus);
        return changed;
    }

    private string ClearCache()
    {
        try
        {
            int count = library.ClearCache();
            return count == 0 ? "歌词缓存已为空" : $"已清理 {count} 个缓存文件";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"歌词缓存清理未完成：{e.Message}";
        }
    }

    public void Dispose() => cacheClear?.GetAwaiter().GetResult();

    private void DrawPoseControls()
    {
        var selected = scene.Selected;
        if (selected == null) return;
        if (ImGui.BeginCombo("调整字幕", selected.Caption))
        {
            for (int i = 0; i < scene.Planes.Count; ++i)
            {
                var p = scene.Planes[i];
                if (p.Recipe != null) continue;
                ImGui.PushID(i);
                if (ImGui.Selectable(p.Caption, ReferenceEquals(selected, p))) scene.Selected = selected = p;
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }
        var a = selected.Adjustment;
        ImGui.SliderFloat("前后推拉 (m)", ref a.Forward, -10, 10, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("左右平移 (m)", ref a.Side, -8, 8, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("上下高度 (m)", ref a.Height, -5, 5, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("Yaw (°)", ref a.Yaw, -180, 180, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("Pitch (°)", ref a.Pitch, -45, 45, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("缩放 (x)", ref a.Scale, 0.4f, 2.5f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        float opacity = a.Opacity;
        if (ImGui.SliderFloat("单句不透明度", ref opacity, 0.10f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            a.Opacity = opacity;
        if (ImGui.Button("重置本句微调")) selected.Adjustment = new();
    }

    private static string Time(double s) => $"{(int)(s / 60):00}:{(int)(s % 60):00}";
}

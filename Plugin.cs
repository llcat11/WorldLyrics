using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Textures;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using WorldLyrics.Core.DepthOcclusion;
using WorldLyrics.Gallery;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

namespace WorldLyrics;

public sealed class Plugin : IDalamudPlugin
{
    private const long SaveDebounceMs = 400;
    private const long SaveRetryCooldownMs = 2000;
    private const long BackupRetryCooldownMs = 5000;

    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IObjectTable objects;
    private readonly ParticleCatalog particles;
    private readonly ICondition condition;
    private readonly IClientState client;
    private readonly IPluginLog log;
    private readonly IChatGui chat;
    private readonly Configuration config;
    private readonly SettingsUi ui;
    private readonly MediaMonitor media;
    private readonly LyricLibrary library;
    private readonly TextureCache textures;
    private readonly FontCatalog fonts;
    private readonly WorldScene scene;
    private readonly GalleryController gallery;
    private readonly DepthOcclusionRenderer depth;
    private readonly WorldDrawList draws;
    private readonly WorldLyricsIpc ipc;
    private readonly bool ownsLongCommand, ownsAlias;

    private readonly object lookupGate = new();
    private bool disposed;
    private CancellationTokenSource? lookupStop;
    private Task<Sheet>? lookup;
    private readonly List<Task> retiring = [];
    private Sheet? sheet;
    private Track? active;
    private Sources sources;
    private bool reload;
    private long lookupTrackGeneration;
    private readonly LookupRecovery recovery = new();

    private long renderedTrackGeneration;
    private int line = -2;
    private long revision = -1;
    private double? lastTitle, lastPattern;
    private Vector3? lastPlayer;
    private float traveled;
    private bool preview, visible;
    private bool manualFreeze, autoFreeze;
    private bool? poseFreezeOverride;
    private uint territory;
    private bool resetAfterFreeze;
    private bool worldWasEnabled;

    private bool configCorruptNeedsBackup;
    private bool configDirty;
    private long configDirtySince;
    private long nextSaveRetryAt;
    private bool pendingGalleryDirCommit;
    private bool wasUiOpen;

    private const string BoardUsage = "pet（别名 board）[toggle | heel/follow | stay | side/left/right | show | orbit | bar]";
    private const string GalleryUsage = "img（别名 gallery）[toggle | next/spawn | clear | refresh]";

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IObjectTable objects,
                  ITextureProvider provider, ICondition condition, IClientState client, IPluginLog log, IChatGui chat)
    {
        this.pi = pi;
        this.commands = commands;
        this.objects = objects;
        this.condition = condition;
        this.client = client;
        this.log = log;
        this.chat = chat;

        string configFilePath = pi.ConfigFile.FullName;
        bool fileExisted = File.Exists(configFilePath);
        bool migrated = false;
        try
        {
            var loaded = pi.GetPluginConfig() as Configuration;
            if (loaded == null && fileExisted)
                throw new InvalidDataException("Existing plugin configuration file deserialized to null.");
            config = loaded ?? new();
            migrated = config.Migrate();
        }
        catch (Exception ex)
        {
            configCorruptNeedsBackup = true;
            log.Warning(ex, "Failed to load or migrate plugin configuration; starting with defaults and preserving the original file until backed up.");
            config = new();
            config.Migrate();
            config.UseLrclib = false;
        }

        worldWasEnabled = config.Enabled;
        string configDirectory = pi.GetPluginConfigDirectory();
        library = new(configDirectory);
        fonts = new(configDirectory);
        textures = new(provider, log, fonts);
        particles = new(configDirectory, (w, h, rgba) =>
            provider.CreateFromRaw(RawImageSpecification.Rgba32(w, h), rgba, "WorldLyrics particle"));
        particles.Refresh();
        depth = new(() => pi.UiBuilder.DeviceHandle, message => log.Warning("{Message}", message));
        draws = new(depth);
        scene = new(textures, config, particles);
        gallery = new(config.Gallery, provider, log);
        ui = new(config, library, scene, fonts, particles, gallery.Ui);
        sources = ReadSources();
        media = new(log, () => config.UseNeteaseClient);
        ipc = new(pi, config, configDirectory, () => media.Current, OnLyricsHeartbeat, onBoardYieldChanged: null);
        if (!configCorruptNeedsBackup && migrated) TrySaveConfig();

        pi.UiBuilder.DisableGposeUiHide = true;
        UpdatePoseUi();

        var command = new CommandInfo(OnCommand)
        {
            HelpMessage = "设置 /wl 或 /wlyrics。toggle（世界飘字）、freeze（冻结/解冻）、clear、preview、preset <预设名>、" + GalleryUsage + "、" + BoardUsage,
        };
        ownsLongCommand = commands.AddHandler("/wlyrics", command);
        ownsAlias = commands.AddHandler("/wl", new CommandInfo(OnCommand) { ShowInHelp = false, HelpMessage = command.HelpMessage });
        pi.UiBuilder.OpenConfigUi += Open;
        pi.UiBuilder.OpenMainUi += Open;
        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.ResizeBuffers += depth.Resize;
        pi.UiBuilder.HideUi += OnHideUi;
        condition.ConditionChange += OnConditionChange;
        client.TerritoryChanged += OnTerritoryChanged;
    }

    internal static bool TryBackupCorruptConfig(string configFilePath, Action<Exception>? onError = null)
    {
        if (string.IsNullOrWhiteSpace(configFilePath))
            return true;
        string? directory = Path.GetDirectoryName(configFilePath);
        if (!LocalFiles.TryResolveLocalPath(directory, out var fullDir) ||
            !LocalFiles.TryResolveLocalPath(configFilePath, out configFilePath))
            return false;
        try
        {
            using var chain = new LocalFiles.DirectoryChain(fullDir);
            if (!File.Exists(configFilePath)) return true;
            using var handle = LocalFiles.OpenEntry(configFilePath, directory: false);
            if (!LocalFiles.IsPlain(handle, directory: false) || RandomAccess.GetLength(handle) > 16 * 1024 * 1024)
                return false;
            using var src = new FileStream(handle, FileAccess.Read);
            string tmpPath = $"{configFilePath}.{Guid.NewGuid():N}.tmp";
            var dst = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (dst)
                {
                    src.CopyTo(dst);
                    dst.Flush(flushToDisk: true);
                }
                string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
                string backupPath = $"{configFilePath}.corrupt-{stamp}.bak";
                for (int suffix = 1; File.Exists(backupPath); suffix++)
                    backupPath = $"{configFilePath}.corrupt-{stamp}-{suffix}.bak";
                File.Move(tmpPath, backupPath, overwrite: false);
                return true;
            }
            catch
            {
                try { File.Delete(tmpPath); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return false;
        }
    }

    private void MarkConfigChanged(bool immediateSave)
    {
        bool commitGalleryDirectory = !ui.Open || !gallery.Ui.EditingDirectory;
        ipc.PublishConfig(config, commitGalleryDirectory);
        pendingGalleryDirCommit = !commitGalleryDirectory;

        if (immediateSave)
        {
            TrySaveConfig();
        }
        else
        {
            configDirty = true;
            configDirtySince = Environment.TickCount64;
        }
    }

    private void FlushDeferredConfigSave(bool force, bool respectRetryBackoff = true)
    {
        if (pendingGalleryDirCommit && (force || !ui.Open || !gallery.Ui.EditingDirectory))
        {
            pendingGalleryDirCommit = false;
            ipc.PublishConfig(config, commitGalleryDirectory: true);
        }
        if (!configDirty) return;
        long now = Environment.TickCount64;
        if (respectRetryBackoff && now < nextSaveRetryAt) return;
        if (!force && ui.Open && (ImGui.IsAnyItemActive() || now - configDirtySince < SaveDebounceMs))
            return;
        TrySaveConfig();
    }

    private bool TrySaveConfig()
    {
        if (configCorruptNeedsBackup)
        {
            if (!TryBackupCorruptConfig(pi.ConfigFile.FullName,
                    ex => log.Warning(ex, "Failed to back up corrupt configuration; refusing to overwrite the original file.")))
            {
                configDirty = true;
                nextSaveRetryAt = Environment.TickCount64 + BackupRetryCooldownMs;
                return false;
            }
            configCorruptNeedsBackup = false;
        }
        try
        {
            pi.SavePluginConfig(config);
            configDirty = false;
            nextSaveRetryAt = 0;
            return true;
        }
        catch (Exception ex)
        {
            configDirty = true;
            nextSaveRetryAt = Environment.TickCount64 + SaveRetryCooldownMs;
            log.Warning(ex, "Failed to save plugin configuration.");
            return false;
        }
    }

    internal static string FormatTitle(string? format, Track track, int maxLength = 512)
    {
        string template = format ?? "";
        var sb = new System.Text.StringBuilder(Math.Min(template.Length + 64, maxLength));
        int i = 0;
        while (i < template.Length && sb.Length < maxLength)
        {
            if (template[i] == '{')
            {
                if (template.AsSpan(i).StartsWith("{title}", StringComparison.Ordinal))
                {
                    AppendCapped(sb, track.Title, maxLength);
                    i += "{title}".Length;
                    continue;
                }
                if (template.AsSpan(i).StartsWith("{artist}", StringComparison.Ordinal))
                {
                    AppendCapped(sb, track.Artist, maxLength);
                    i += "{artist}".Length;
                    continue;
                }
                if (template.AsSpan(i).StartsWith("{album}", StringComparison.Ordinal))
                {
                    AppendCapped(sb, track.Album, maxLength);
                    i += "{album}".Length;
                    continue;
                }
            }
            sb.Append(template[i++]);
        }
        string title = sb.ToString();
        if (string.IsNullOrWhiteSpace(title))
        {
            sb.Clear();
            AppendCapped(sb, "♪ " + track.Title, maxLength);
            title = sb.ToString();
        }
        return title;

        static void AppendCapped(System.Text.StringBuilder builder, string value, int limit)
        {
            int remaining = limit - builder.Length;
            if (remaining <= 0 || value.Length == 0) return;
            if (value.Length <= remaining) { builder.Append(value); return; }
            int cut = remaining;
            if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
            builder.Append(value, 0, cut);
        }
    }

    private void Open() => ui.Open = true;

    private void OpenGalleryTab()
    {
        ui.Open = true;
        ui.FocusGalleryTab = true;
    }

    private void OnCommand(string command, string arguments)
    {
        string args = arguments.Trim();
        int space = args.AsSpan().IndexOfAny(' ', '\t');
        string verb = (space < 0 ? args : args[..space]).ToLowerInvariant();
        string name = space < 0 ? "" : args[(space + 1)..].Trim();
        switch (verb)
        {
            case "": ui.Open = !ui.Open; break;
            case "toggle":
                config.Enabled = !config.Enabled;
                MarkConfigChanged(immediateSave: true);
                UpdatePoseUi();
                chat.Print(config.Enabled ? "WorldLyrics 世界飘字已启用" : "WorldLyrics 世界飘字已停用");
                break;
            case "img":
            case "gallery":
                if (!gallery.HandleCommand(name, chat, OpenGalleryTab, out bool saveGallery))
                {
                    chat.Print($"用法：{command} {GalleryUsage}");
                    break;
                }
                if (saveGallery) MarkConfigChanged(immediateSave: true);
                UpdatePoseUi();
                break;
            case "pet":
            case "board":
                if (!scene.BoardCommand(name.ToLowerInvariant(), out bool saveBoard))
                {
                    chat.Print($"用法：{command} {BoardUsage}");
                    break;
                }
                if (saveBoard) MarkConfigChanged(immediateSave: true);
                UpdatePoseUi();
                chat.Print($"WorldLyrics 悬浮板 · {ui.BoardStatus}");
                break;
            case "freeze":
                if (!AnyLocalLayerActive(ipc.HoloBoardYielding) || !client.IsLoggedIn) break;
                bool frozen = UpdateFreeze(toggle: true);
                UpdatePoseUi();
                chat.Print(frozen ? "WorldLyrics 场景已冻结" : "WorldLyrics 场景已解冻");
                break;
            case "clear":
                scene.Clear();
                gallery.ClearScene();
                preview = false;
                break;
            case "preview": preview = true; break;
            case "preset" when config.ApplyPreset(name):
                scene.RefreshInk();
                MarkConfigChanged(immediateSave: true);
                break;
            case "preset": chat.Print($"WorldLyrics 找不到预设「{name}」。请使用「文字与星光」中的完整预设名。"); break;
            default: chat.Print($"用法：{command} [toggle | freeze | clear | preview | preset <预设名>] 或 {command} {GalleryUsage} 或 {command} {BoardUsage}"); break;
        }
    }

    private bool LocalLyricsOrBoardEnabled(bool holoBoardYielding) =>
        config.Enabled || (!holoBoardYielding && config.Board.Enabled);

    private bool AnyLocalLayerActive(bool holoBoardYielding) =>
        LocalLyricsOrBoardEnabled(holoBoardYielding) || config.Gallery.Enabled;

    private bool UpdateFreeze(bool toggle = false)
    {
        bool holoYielding = ipc.HoloBoardYielding;
        bool localLyrics = LocalLyricsOrBoardEnabled(holoYielding);
        bool localGallery = config.Gallery.Enabled;
        if ((!localLyrics && !localGallery) || !client.IsLoggedIn)
        {
            manualFreeze = autoFreeze = false;
            poseFreezeOverride = null;
            return false;
        }
        bool automatic = client.IsGPosing && config.GPoseFreeze &&
                         ((localLyrics && config.EnableGPose) || (localGallery && config.Gallery.EnableGPose));
        if (autoFreeze != automatic) poseFreezeOverride = null;
        autoFreeze = automatic;
        if (!automatic)
        {
            if (toggle) manualFreeze = !manualFreeze;
            return manualFreeze;
        }
        if (toggle) poseFreezeOverride = !(poseFreezeOverride ?? true);
        return poseFreezeOverride ?? true;
    }

    private Sources ReadSources() => new(config.LrcDirectory, config.UseLrclib, config.UseNetEase, config.UseQqMusic);

    private void RequestReload()
    {
        lock (lookupGate) reload = true;
    }

    private void CancelLookupLocked()
    {
        if (lookupStop == null) return;
        var cts = lookupStop;
        cts.Cancel();
        if (lookup != null)
            retiring.Add(lookup.ContinueWith(t => { _ = t.Exception; cts.Dispose(); }, TaskScheduler.Default));
        else cts.Dispose();
        lookupStop = null;
        lookup = null;
        retiring.RemoveAll(t => t.IsCompleted);
    }

    private void FinishLookupLocked()
    {
        try { sheet = lookup!.GetAwaiter().GetResult(); }
        catch (Exception e) { log.Debug(e, "Lyric lookup failed."); sheet = new("歌词源暂不可用", []); }
        recovery.Finished(sheet, Environment.TickCount64);
        lookup = null;
        lookupStop!.Dispose();
        lookupStop = null;
    }

    private void StartLookupLocked(Track current, double duration, Sources selected)
    {
        recovery.Started(duration);
        lookupStop = new();
        var token = lookupStop.Token;
        lookup = Task.Run(() => library.Find(current, duration, selected, token), token);
    }

    private (Playback State, Track? Active, Sheet? Sheet, bool LookupRunning, long Generation) TickLyricsLookup(
        bool wantsLyrics, bool allowSourceSwitch = true)
    {
        Playback state;
        Track? snapTrack;
        Sheet? snapSheet;
        bool running;
        long generation;
        lock (lookupGate)
        {
            state = media.Current;
            if (disposed) return (state, null, null, false, lookupTrackGeneration);
            if (lookup is { IsCompleted: true }) FinishLookupLocked();

            var desired = wantsLyrics ? state.Track : null;
            bool sourcesChanged = false;
            if (allowSourceSwitch)
            {
                var currentSources = ReadSources();
                if (sources != currentSources)
                {
                    sources = currentSources;
                    sourcesChanged = true;
                }
            }

            if (active != desired || reload || sourcesChanged)
            {
                CancelLookupLocked();
                recovery.Reset();
                reload = false;
                active = desired;
                sheet = null;
                lookupTrackGeneration++;
                if (desired != null) StartLookupLocked(desired, state.Duration, sources);
            }
            else if (desired != null && recovery.ShouldRestart(sheet, state.Duration, lookup != null, Environment.TickCount64))
            {
                CancelLookupLocked();
                StartLookupLocked(desired, state.Duration, sources);
            }

            snapTrack = active;
            snapSheet = sheet;
            running = lookup != null;
            generation = lookupTrackGeneration;
            ipc.PublishLyrics(snapTrack, snapSheet, config);
        }
        return (state, snapTrack, snapSheet, running, generation);
    }

    private void OnLyricsHeartbeat() => TickLyricsLookup(wantsLyrics: true, allowSourceSwitch: false);

    private (Track? Active, Sheet? Sheet, bool LookupRunning) PeekLookupState()
    {
        lock (lookupGate) return (active, sheet, lookup != null);
    }

    private bool BetweenAreas => condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51];
    private bool InDuty => condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95];
    private bool InCutscene => condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.WatchingCutscene78] ||
                               condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.OccupiedInQuestEvent];

    private void OnTerritoryChanged(uint id)
    {
        territory = id;
        scene.UpdateStageContext(id, null);
        ResetScene();
        gallery.OnTerritoryChanged(id);
    }

    private void OnHideUi()
    {
        FlushDeferredConfigSave(force: true);
        UpdatePoseUi();
    }

    private void UpdatePoseUi()
    {
        if (Volatile.Read(ref disposed)) return;
        bool holoYielding = ipc.HoloBoardYielding;
        bool localLyrics = LocalLyricsOrBoardEnabled(holoYielding);
        bool localGallery = config.Gallery.Enabled;
        bool anyLocal = localLyrics || localGallery;
        bool gposeVisible = (localLyrics && config.EnableGPose) || (localGallery && config.Gallery.EnableGPose);
        bool gposeAllowed = client.IsGPosing && gposeVisible;
        bool cutsceneVisible = (localLyrics && !config.HideInCutscene) || (localGallery && !config.Gallery.HideInCutscene);
        pi.UiBuilder.DisableCutsceneUiHide = anyLocal && (cutsceneVisible || gposeAllowed);
        pi.UiBuilder.DisableUserUiHide = anyLocal && (client.IsGPosing ? gposeVisible : manualFreeze);
    }

    private void OnConditionChange(ConditionFlag flag, bool value) => UpdatePoseUi();

    private void ResetScene()
    {
        scene.Clear();
        ResetPlaybackCursor();
    }

    private void ResetPlaybackCursor()
    {
        scene.EndLyric();
        line = -2;
        lastTitle = lastPattern = null;
        lastPlayer = null;
        traveled = 0;
    }

    private bool MayDrawDepth(Playback state, Track? currentTrack, Sheet? currentSheet, bool lookupRunning,
        bool lyricsAllowed, bool freeze, bool gpose, bool inDuty, bool inCutscene, bool inCombat, bool holoBoardYielding)
    {
        if (gallery.MayDrawDepth(freeze, gpose, inDuty, inCutscene, inCombat)) return true;
        if (config.DepthOcclusion && config.Enabled && lyricsAllowed &&
            (scene.Planes.Count != 0 || preview || ui.HasPendingSceneWork ||
             (currentTrack != null && (state.Playing || line >= 0) &&
              (lookupRunning || (currentSheet != null && (currentSheet.Lines.Length != 0 || config.Atmosphere))))))
            return true;
        if (!holoBoardYielding && config.Board.Enabled && config.Board.DepthOcclusion && lyricsAllowed &&
            (freeze || scene.Board.Mode is BoardMode.Stay or BoardMode.Showcase))
            return true;
        return false;
    }

    private void Draw()
    {
        if (wasUiOpen && !ui.Open)
            FlushDeferredConfigSave(force: true);
        wasUiOpen = ui.Open;
        FlushDeferredConfigSave(force: false);

        var state = media.Current;
        bool gpose = client.IsGPosing;
        bool inDuty = InDuty, inCutscene = InCutscene, inCombat = condition[ConditionFlag.InCombat];
        var player = objects.LocalPlayer;
        var position = player?.Position;
        bool validPosition = position is { } p && float.IsFinite(p.LengthSquared());
        bool available = client.IsLoggedIn && !BetweenAreas && validPosition && float.IsFinite(player!.Rotation);
        uint territoryId = client.IsLoggedIn ? client.TerritoryType : 0;
        Vector3? stageFeet = available || !validPosition ? position : null;
        scene.UpdateStageContext(territoryId, stageFeet);

        bool holoBoardYielding = ipc.HoloBoardYielding;

        bool resetStyle = false;
        if (ui.Open)
        {
            var (uiActive, uiSheet, uiLookup) = PeekLookupState();
            var source = state.Track != uiActive ? "等待读取" : uiLookup ? "检索歌词中" : uiSheet?.Source ?? "等待曲目";
            bool translation = config.Translation, atmosphere = config.Atmosphere;
            var display = config.InstrumentalDisplay;
            if (ui.Draw(state, source, state.Track == uiActive ? uiSheet : null, UpdateFreeze(),
                () => preview = true, RequestReload, () => UpdateFreeze(toggle: true),
                depth.StatusFor, holoBoardYielding))
            {
                config.Migrate();
                MarkConfigChanged(immediateSave: false);
                scene.RefreshInk();
                resetStyle = translation != config.Translation || atmosphere != config.Atmosphere || display != config.InstrumentalDisplay;
            }
        }

        if (worldWasEnabled != config.Enabled)
        {
            ResetScene();
            worldWasEnabled = config.Enabled;
        }
        if ((!config.Board.Enabled || holoBoardYielding) && scene.Board.Ready) scene.Board.Reset();

        bool wantsLyrics = config.Enabled || (!holoBoardYielding && config.Board.Enabled) || ipc.HoloWantsLyrics;
        bool freeze = UpdateFreeze();
        UpdatePoseUi();
        bool resumed = scene.Frozen && !freeze;
        scene.BeginFrame(freeze);
        if (!freeze && resetStyle && !resumed) ResetScene();

        var (tickedState, current, currentSheet, lookupRunning, trackGen) =
            TickLyricsLookup(wantsLyrics, allowSourceSwitch: !ui.Open || !ui.EditingLrcDirectory);
        state = tickedState;
        if (renderedTrackGeneration != trackGen)
        {
            renderedTrackGeneration = trackGen;
            revision = state.Revision;
            if (freeze) resetAfterFreeze = true;
            else if (resumed) ResetPlaybackCursor();
            else
            {
                ResetScene();
                textures.Clear();
            }
        }
        if (!freeze && resetAfterFreeze)
        {
            ResetPlaybackCursor();
            resetAfterFreeze = false;
        }

        bool lyricsAllowed = LocalLyricsOrBoardEnabled(holoBoardYielding) && available &&
                             config.AllowsScene(gpose, inDuty, inCutscene, inCombat);
        CameraFrame? rawCamera = available ? LocalMemory.ReadCamera() : null;
        if (lyricsAllowed && rawCamera != null && !holoBoardYielding && config.Board.Enabled && config.Board.ShowBar)
            ui.DrawBoardBar();

        bool depthRequested = config.AnyDepthOcclusion;
        var preparedCamera = depth.PrepareFrame(depthRequested, available, rawCamera,
            depthRequested && MayDrawDepth(state, current, currentSheet, lookupRunning, lyricsAllowed, freeze,
                gpose, inDuty, inCutscene, inCombat, holoBoardYielding));

        try
        {
            Vector3 pos = available ? player!.Position : default;
            float yaw = available ? player!.Rotation : 0;

            gallery.Update(territoryId, stageFeet, available, freeze, gpose, inDuty, inCutscene, inCombat,
                preparedCamera, pos, yaw, ui.Open);

            string? portrait = ui.TakePortrait();
            var sceneAction = ui.RequestedSceneAction;
            ui.RequestedSceneAction = SettingsUi.SceneAction.None;

            if (!lyricsAllowed || preparedCamera is not { } camera)
            {
                if (portrait != null || sceneAction != SettingsUi.SceneAction.None) ui.PoseStatus = "当前场景或镜头不可用。";
                if (!freeze && !lyricsAllowed && visible) ResetScene();
                if (!freeze && !lyricsAllowed) visible = false;
                preview = false;
                if (preparedCamera is { } galleryCam)
                {
                    gallery.SubmitDraw(galleryCam, draws);
                    draws.Draw();
                }
                return;
            }

            if (territory != territoryId)
            {
                ResetScene();
                territory = territoryId;
            }
            else if (!freeze && !resumed && lastPlayer.HasValue && Vector3.DistanceSquared(pos, lastPlayer.Value) > 10000)
                ResetScene();

            visible = true;
            scene.TrackMovement(pos, camera);

            if (!config.Enabled && (portrait != null || sceneAction != SettingsUi.SceneAction.None))
                ui.PoseStatus = "请先启用世界空间飘字。";
            else if (portrait != null || sceneAction != SettingsUi.SceneAction.None)
            {
                var anchor = PoseAnchor.Resolve(config.Anchor, camera, new(pos, yaw), config.Distance, config.Elevation);
                if (portrait != null)
                {
                    scene.SpawnPortrait(portrait, camera, anchor);
                    ui.PoseStatus = "已生成摆拍字幕。";
                }
                if (sceneAction == SettingsUi.SceneAction.GenerateSelected)
                {
                    scene.SpawnSelected(ui.SelectedLyrics(), camera, anchor);
                    ui.PoseStatus = "已生成选中句。";
                }
                if (sceneAction == SettingsUi.SceneAction.Rearrange)
                    ui.PoseStatus = $"已重排 {scene.Rearrange(camera, anchor)} 条字幕。";
                if (sceneAction is SettingsUi.SceneAction.Export or SettingsUi.SceneAction.LegacyExport)
                {
                    try
                    {
                        bool full = sceneAction == SettingsUi.SceneAction.LegacyExport;
                        ImGui.SetClipboardText(full ? SceneShare.Encode(scene.CaptureScene(anchor)) : PortraitShare.Export(scene.CapturePortrait(anchor)));
                        ui.PoseStatus = full ? "已复制冻结场景码。" : "已复制摆拍快照。";
                    }
                    catch (FormatException) { ui.PoseStatus = "无法导出，请检查字幕数量、文本长度与快照大小。"; }
                }
                else if (sceneAction is SettingsUi.SceneAction.Import or SettingsUi.SceneAction.LegacyImport)
                {
                    var code = ImGui.GetClipboardTextU8();
                    bool full = sceneAction == SettingsUi.SceneAction.LegacyImport;
                    if (full ? scene.ImportScene(code, anchor) :
                        scene.ImportPortrait(code, camera, new(pos, yaw)))
                    {
                        if (!freeze)
                        {
                            UpdateFreeze(toggle: true);
                            freeze = true;
                            UpdatePoseUi();
                        }
                        if (full) ipc.PublishConfig(config, commitGalleryDirectory: !ui.Open || !gallery.Ui.EditingDirectory);
                        bool saved = !full || TrySaveConfig();
                        ui.PoseStatus = saved
                            ? $"已还原并冻结 {scene.Planes.Count} 条字幕。"
                            : $"已还原并冻结 {scene.Planes.Count} 条字幕（配置已应用于本次会话，但保存失败）。";
                    }
                    else ui.PoseStatus = "场景码无效或超出限制，当前场景已保留。";
                }
            }

            if (preview)
            {
                if (config.Enabled) scene.Spawn("星光落在前路  ·  星の道  ·  Starlight", pos, yaw, camera, false, config.Hold);
                preview = false;
            }
            double trackPos = state.Position + config.OffsetMs / 1000d;
            if (!holoBoardYielding)
                scene.UpdateBoard(pos, yaw, camera, current, currentSheet, trackPos, state.Playing);

            if (!freeze)
            {
                if (!resumed && lastPlayer is { } last && state.Playing) traveled += Vector3.Distance(pos, last);
                lastPlayer = pos;
                if (resumed && revision != state.Revision)
                {
                    revision = state.Revision;
                    ResetPlaybackCursor();
                }
                if (config.Enabled && (state.Playing || line >= 0) && current != null && currentSheet != null)
                {
                    if (revision != state.Revision)
                    {
                        if (revision >= 0) scene.Clear();
                        revision = state.Revision;
                        line = -2;
                        lastTitle = lastPattern = null;
                    }
                    if (currentSheet.Lines.Length != 0)
                    {
                        int index = currentSheet.At(trackPos);
                        if (index != line) scene.EndLyric();
                        if (index != line && index >= 0 && currentSheet.Lines[index] is { Original.Length: > 0 } lyric)
                        {
                            string? translation = config.Translation && lyric.Translation.Length > 0 ? lyric.Translation : null;
                            double duration = index + 1 < currentSheet.Lines.Length
                                ? (currentSheet.Lines[index + 1].Ms - lyric.Ms) / 1000d : config.Hold;
                            scene.Spawn(lyric.Original, pos, yaw, camera, false, duration, synced: true, translation: translation);
                        }
                        line = index;
                        if (index >= 0) scene.UpdateLyric(trackPos - currentSheet.Lines[index].Ms / 1000d, resumed);
                    }
                    else if (state.Playing && config.Atmosphere)
                    {
                        var due = InstrumentalCue.Due(config, scene.Time, lastTitle, lastPattern, traveled);
                        if (due.Title)
                        {
                            scene.Spawn(FormatTitle(config.TitleFormat, current), pos, yaw, camera, true);
                            lastTitle = scene.Time;
                            traveled = 0;
                        }
                        if (due.Pattern)
                        {
                            scene.SpawnPattern(pos, yaw, camera);
                            lastPattern = scene.Time;
                        }
                        else if (due.Title && config.ShowsPatterns && lastPattern == null)
                            lastPattern = scene.Time;
                    }
                }
            }

            scene.Submit(camera, pos, draws, suppressBoard: holoBoardYielding);
            gallery.SubmitDraw(camera, draws);
            draws.Draw();
        }
        finally
        {
            try { draws.EndFrame(); }
            finally { depth.EndFrame(); }
        }
    }

    public void Dispose()
    {
        FlushDeferredConfigSave(force: true, respectRetryBackoff: false);
        ipc.Dispose();
        client.TerritoryChanged -= OnTerritoryChanged;
        condition.ConditionChange -= OnConditionChange;
        pi.UiBuilder.HideUi -= OnHideUi;
        pi.UiBuilder.ResizeBuffers -= depth.Resize;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Open;
        pi.UiBuilder.OpenConfigUi -= Open;
        if (ownsLongCommand) commands.RemoveHandler("/wlyrics");
        if (ownsAlias) commands.RemoveHandler("/wl");
        Task[] pendingTasks;
        lock (lookupGate)
        {
            Volatile.Write(ref disposed, true);
            CancelLookupLocked();
            pendingTasks = retiring.ToArray();
            retiring.Clear();
        }
        Task.WhenAll(pendingTasks).GetAwaiter().GetResult();
        ui.Dispose();
        gallery.Dispose();
        library.Dispose();
        media.Dispose();
        scene.Clear();
        particles.Dispose();
        textures.Dispose();
        fonts.Dispose();
        depth.Dispose();
    }
}

internal sealed class LookupRecovery
{
    private double lookupDuration;
    private int durationRestarts, retries;
    private long retryAt = long.MaxValue;

    internal void Reset()
    {
        durationRestarts = retries = 0;
        retryAt = long.MaxValue;
    }

    internal void Started(double duration)
    {
        lookupDuration = duration;
        retryAt = long.MaxValue;
    }

    internal void Finished(Sheet result, long now)
    {
        retryAt = result is { Lines.Length: 0, Instrumental: false } && retries < 2
            ? now + (retries == 0 ? 3000 : 7000) : long.MaxValue;
    }

    internal bool ShouldRestart(Sheet? result, double duration, bool running, long now)
    {
        if (result is { Instrumental: true } or { Lines.Length: > 0 }) return false;
        if (duration > 0 && Math.Abs(duration - lookupDuration) > 2 && durationRestarts < 2)
        {
            durationRestarts++;
            return true;
        }
        if (running || retries >= 2 || now < retryAt) return false;
        retries++;
        return true;
    }
}

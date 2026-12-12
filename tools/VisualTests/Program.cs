using System.Drawing.Text;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Lyrics;
using WorldLyrics.Rendering;

static class Program
{
    static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    static int Main(string[] args)
    {
        Migration();
        Shares();
        Opacity();
        FontsAndRaster();
        PhaseTwo.Run();
        Release022.Run();
        Release023.Run();
        Release024.Run();
        Release0212.Run();
        CompanionBoardTests.Run();
        LyricLookupTests.Run();
        NeteaseElogTests.Run();
        GalleryTests.Run();
        foreach (string linkedConfig in args)
        {
            using var catalog = new FontCatalog(linkedConfig);
            Check(!catalog.Choices.Any(n => n.StartsWith(FontCatalog.LocalPrefix)), "linked fonts must be skipped");
            Console.WriteLine("PASS  Reparse-point fixture: " + catalog.Status);
        }
        return 0;
    }

    static void Migration()
    {
        const string legacy = """
        {
          "Font":"Arial","Enabled":false,"HideInDuty":false,"OccludeByGameWindows":false,
          "PresetName":"My blue","Shatter":false,"Elevation":2.2,"RandomElevationRange":1.2,
          "TextHeight":1.7,"FadeIn":1.2,"Hold":18,"OffsetMs":421,"ParticleCount":19,
          "CustomPresets":[{"Name":"My blue","Style":{"Color":{"X":0.7,"Y":0.3,"Z":0.9},
          "Glow":{"X":0.2,"Y":0.4,"Z":0.8},"GlowStrength":1.25,"Extrusion":false,
          "Thickness":0.33,"ExtrusionLayers":7,"Particles":true,"ParticleCount":25}}]
        }
        """;
        foreach (int version in Enumerable.Range(0, 5))
        {
            var json = JsonNode.Parse(legacy)!;
            json["Version"] = version;
            var c = JsonConvert.DeserializeObject<Configuration>(json.ToJsonString())!;
            var initial = VisualStyle.Capture(c).WithLegacyInteraction();
            Check(c.Migrate() && c.Version == Configuration.CurrentVersion && !c.Migrate(), "migration must be idempotent");
            Check(initial == VisualStyle.Capture(c) && c.OffsetMs == 421 && !c.Enabled && !c.HideInDuty &&
                  !c.OccludeByGameWindows && c.Elevation == 2.2f && c.RandomElevationRange == 1.2f &&
                  c.PresetName == "My blue" && c.CustomPresets.Count == 1, "active legacy configuration");
            Check(c.ApplyPreset("my BLUE") && c.Color == new Vector3(0.7f, 0.3f, 0.9f) &&
                  c.Glow == new Vector3(0.2f, 0.4f, 0.8f) && c.GlowStrength == 1.25f &&
                  !c.Extrusion && c.ExtrusionLayers == 7 && c.Thickness == 0.33f && c.Particles &&
                  c.ParticleCount == 25 && c.Font == "Arial" && !c.Shatter && c.TextHeight == 1.7f &&
                  c.Hold == 18 && c.Raster == new RasterStyle(), "upgraded custom preset");
            var round = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(c))!;
            Check(!round.Migrate() && round.CustomPresets.Single() == c.CustomPresets.Single() &&
                  VisualStyle.Capture(c) == VisualStyle.Capture(round), "host config round trip");
        }

        foreach (bool shatter in new[] { true, false })
        {
            var v5 = new Configuration { Version = 5, Shatter = shatter, TextHeight = 1.7f };
            var saved = VisualStyle.Capture(v5) with { Shatter = !shatter, TextHeight = 0.9f, Opacity = 0.6f };
            v5.CustomPresets.Add(new("saved", saved));
            Check(v5.Migrate() && v5.Version == Configuration.CurrentVersion && !v5.Migrate() && v5.TextHeight == 1.7f &&
                  v5.Dynamics.Interaction == (shatter ? InteractionMode.Shatter : InteractionMode.None), "v5 active interaction");
            Check(v5.ApplyPreset("saved") && v5.Dynamics.Interaction == (!shatter ? InteractionMode.Shatter : InteractionMode.None)
                  && v5.TextHeight == 0.9f && v5.Opacity == 0.6f, "v5 independent preset");
        }
        var cfg = new Configuration();
        string[] names = ["海盐奶霜狼", "葡萄气泡狼", "蓝莓苏打狼", "奶油橙子狼", "蜜桃气泡狼", "薄荷松石狼", "彩虹糖霜狼"];
        Check(Configuration.BuiltIns.Select(p => p.Name).SequenceEqual(names), "seven wolf presets");
        Check(cfg.PresetName == names[0] && cfg.ParticleCount == 20 && cfg.ReadableBackface &&
              VisualStyle.Capture(cfg) == Configuration.BuiltIns[0].Style, "fresh install matches sea salt");
        foreach (var p in Configuration.BuiltIns)
        {
            var style = p.Style;
            Check(cfg.ApplyPreset(p.Name) && VisualStyle.Capture(cfg) == style && style == style.Checked() &&
                  style.ParticleCount is >= 16 and <= 24 && style.Particles && style.ReadableBackface &&
                  style.Raster.Rainbow == (p.Name == names[^1]) && style.Raster.Gradient == (p.Name != names[0] && p.Name != names[^1]) &&
                  !cfg.SavePreset(p.Name), "built-in " + p.Name);
        }
        Check(Configuration.BuiltIns.Select(p => p.Style.Glow).Distinct().Count() == 7 &&
              Configuration.BuiltIns[5].Style.Color == new Vector3(45,212,191)/255f, "distinct palettes, mint turquoise");
        foreach (var oldName in new[] { "星辉冷白", "幽紫魅影", "冰蓝霓虹", "映画暖金", "极简纯白" })
        {
            var old = JsonConvert.DeserializeObject<Configuration>(
                """{"Version":6,"PresetName":"OLD","ReadableBackface":false,"ParticleCount":7,"Dynamics":{"IdleRipple":true}}""".Replace("OLD", oldName))!;
            Check(old.Migrate() && !old.Migrate() && old.PresetName == "" && !old.ReadableBackface &&
                  old.ParticleCount == 7 && !old.Dynamics.IdleRipple && !old.Raster.Rainbow, "retired preset " + oldName);
        }
        cfg.Raster = cfg.Raster with { Bold = true, Gradient = true };
        Check(cfg.SavePreset("Test") && cfg.ApplyPreset(names[0]) && cfg.ApplyPreset("test") &&
              cfg.Raster.Bold && cfg.Raster.Gradient, "full custom style");
        Check(cfg.DeletePreset("test") && !cfg.DeletePreset("test") && cfg.PresetName == "", "delete custom preset");
        Check(cfg.ApplyPreset(names[1]) && cfg.DeletePreset(names[1]) && !cfg.DeletePreset(names[1]) &&
              cfg.PresetName == "" && !cfg.ApplyPreset(names[1]) &&
              cfg.ActivePresets.Select(p => p.Name).SequenceEqual(names.Where(n => n != names[1])),
              "delete built-in preset removes it from active dropdown and lookup");
        var persistedDel = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(cfg))!;
        Check(!persistedDel.Migrate() && !persistedDel.ApplyPreset(names[1]) &&
              persistedDel.ActivePresets.Count() == names.Length - 1, "deleted built-in preset persists across reload");
        Check(persistedDel.SavePreset(names[1]) && persistedDel.ApplyPreset(names[1]) &&
              persistedDel.DeletePreset(names[1]) && !persistedDel.ApplyPreset(names[1]),
              "deleted built-in name can be reused as custom and deleted again");
        foreach (string remaining in names.Where(n => n != names[1]))
            Check(persistedDel.DeletePreset(remaining), "delete remaining built-in " + remaining);
        Check(!persistedDel.ActivePresets.Any(), "all seven built-in presets can be deleted permanently");
        Console.WriteLine("PASS  Config migration, seven wolf presets, deletable built-in/custom presets, backface defaults and saved overrides");
    }

    static void Shares()
    {
        var c = new Configuration { Font = "[本地] 测试字体", GlowStrength = 0.3f, Color = new(0.2f, 0.6f, 0.7f),
            EntryEffect = EntryEffect.StarGather, Opacity = 0.55f, DistanceFade = true, ReadableBackface = true, Hover = false, Shatter = false,
            AmbientStars = false, LyricSweep = false, FadeIn = 1.5f, TextHeight = 1.5f,
            Raster = new() { Gradient = true, GradientEnd = Vector3.UnitX, GradientAngle = 137.4f, Bold = true,
                Italic = true, LetterSpacing = 3, LineSpacing = 5, TranslationFont = "Arial", TranslationOwnColor = true,
                TranslationColor = Vector3.UnitY, TranslationScale = 1.1f, TranslationOpacity = 0.65f,
                Outline = true, OutlineWidth = 5, OutlineColor = Vector3.UnitZ, Shadow = true, ShadowOpacity = 0.75f,
                ShadowColor = Vector3.UnitX, ShadowX = -8, ShadowY = 12, Decoration = DecorationKind.OrbitalDual,
                DecorationWidth = 2.2f, DecorationPadding = 12, DecorationColor = Vector3.UnitY,
                DecorationRadius = 11, DecorationOpacity = 0.45f } };
        string code = StyleShare.Export(c);
        var dest = new Configuration { Enabled = false, OffsetMs = -123, Distance = 30 };
        dest.SavePreset("kept");
        Check(Encoding.UTF8.GetByteCount(code) <= StyleShare.MaxBytes && StyleShare.TryImport(Encoding.UTF8.GetBytes(code), dest, out _) &&
            VisualStyle.Capture(dest) == VisualStyle.Capture(c) && StyleShare.Export(dest) == code &&
            !dest.Enabled && dest.OffsetMs == -123 && dest.Distance == 30 && dest.CustomPresets.Count == 1, "lossless share");
        var json = JsonNode.Parse(code[StyleShare.Prefix.Length..])!;
        void Edit(string field, JsonNode? value, bool valid)
        {
            var copy = json.DeepClone();
            var path = field.Split('.');
            JsonNode parent = copy;
            foreach (var key in path[..^1]) parent = parent[key]!;
            parent[path[^1]] = value;
            Attempt(StyleShare.Prefix + copy.ToJsonString(), valid);
        }
        void Attempt(string? input, bool valid)
        {
            dest.PresetName = "kept";
            var before = JsonConvert.SerializeObject(dest);
            Check(StyleShare.TryImport(Encoding.UTF8.GetBytes(input ?? ""), dest, out _) == valid, "unexpected import status");
            if (!valid) Check(before == JsonConvert.SerializeObject(dest), "failed import mutated configuration");
        }
        Edit("Opacity", -12, true);
        Check(dest.Opacity == 0.15f, "global opacity clamp");
        Edit("Raster.GradientAngle", 9999, true);
        Check(dest.Raster.GradientAngle == 360, "angle clamp");
        Edit("Color.X", -55, true);
        Check(dest.Color.X == 0, "RGB clamp");
        Edit("ParticleCount", 100, true);
        Check(dest.ParticleCount == 80, "particle ceiling");
        foreach (int count in new[] { -4, 0, 36, 79, 80 })
        {
            Edit("ParticleCount", count, true);
            Check(dest.ParticleCount == Math.Max(count, 0), "particle count " + count);
        }
        Edit("Raster.TranslationOpacity", -1, true);
        Check(dest.Raster.TranslationOpacity == 0.3f, "opacity clamp");
        Edit("Raster", null, false);
        foreach (int retired in new[] { 1, 2, 3 })
        {
            Edit("Raster.Decoration", retired, true);
            Check(dest.Raster.Decoration == DecorationKind.None, "retired decoration share repairs to None " + retired);
        }
        foreach (var activeKind in new[] { DecorationKind.OrbitalSingle, DecorationKind.OnsetSingle,
            DecorationKind.OrbitalDual, DecorationKind.TuningPinDual, DecorationKind.ResonanceDual })
        {
            Edit("Raster.Decoration", (int)activeKind, true);
            Check(dest.Raster.Decoration == activeKind, "active ornament share round-trip " + activeKind);
        }
        Edit("Raster.Decoration", 15, false);
        Edit("Raster.Decoration", -1, false);
        Edit("Raster.OutlineWidth", "NaN", false);
        Edit("Font", new string('a', 161), false);
        foreach (var invalid in new string?[] { null, "", "WL9:{}", "WL1:{}", "WL1:null", "WL1:{",
                 code.Replace("137.4", "NaN"), code.Replace("137.4", "1e9999"), code.Replace("137.4", "Infinity"),
                 code.Replace("\"Bold\":true", "\"Bold\":true,\"Bold\":false"),
                 code.Replace("\"Bold\":true,", ""), code + "x", code.Insert(5, new string(' ', 8193)),
                 new string('中', 3000) }) Attempt(invalid, false);
        Attempt(code + new string(' ', StyleShare.MaxBytes - Encoding.UTF8.GetByteCount(code)), true);
        Console.WriteLine("PASS  Share round trip, UTF-8 byte limit, non-finite/malformed input, clamps and atomic failure");
    }

    static void Opacity()
    {
        var c = new Configuration();
        Check(c.Opacity == 1 && !c.DistanceFade, "legacy opacity defaults");
        var line = new PoseAdjustment { Forward = 2, Yaw = 32, Opacity = 0.35f };
        var json = System.Text.Json.JsonSerializer.Serialize(line);
        var saved = System.Text.Json.JsonSerializer.Deserialize<PoseAdjustment>(json)!;
        Check(saved.Opacity == line.Opacity && saved.Forward == line.Forward && saved.Yaw == line.Yaw &&
              System.Text.Json.JsonSerializer.Deserialize<PoseAdjustment>("{}")!.Opacity == 1 &&
              new PoseAdjustment().Opacity == 1, "pose adjustment snapshot field and reset defaults");
        float bound = 0.65f * line.Opacity;
        Check(WorldScene.OpacityFactor(0.65f, line.Opacity, false, 10000) == bound &&
              WorldScene.OpacityFactor(0.65f, line.Opacity, true, 25 * 25) == bound, "manual opacity cap");
        float previous = bound;
        for (int metres = 25; metres <= 120; metres++)
        {
            float factor = WorldScene.OpacityFactor(0.65f, line.Opacity, true, metres * metres);
            Check(factor <= previous && factor >= bound * 0.3499f && factor <= bound, "far fade range");
            previous = factor;
        }
        Check(Math.Abs(previous - bound * 0.35f) < 1e-6f, "far fade floor");
        Console.WriteLine("PASS  Global/line opacity, pose field serialization, reset and monotone far fade");
    }

    static void FontsAndRaster()
    {
        var scratch = Directory.CreateTempSubdirectory("WorldLyrics-visual-");
        try
        {
            using var fonts = new FontCatalog(scratch.FullName);
            Check(Directory.Exists(fonts.DirectoryPath), "automatic directory creation");
            string fontDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            string path = Path.Combine(fonts.DirectoryPath, "sample.TTF");
            File.Copy(Path.Combine(fontDir, "arial.ttf"), path);
            File.WriteAllBytes(Path.Combine(fonts.DirectoryPath, "broken.otf"), [0, 3, 1, 255]);
            using (var large = File.Create(Path.Combine(fonts.DirectoryPath, "oversize.ttf")))
                large.SetLength(FontCatalog.MaxFileBytes + 1);
            var sub = Directory.CreateDirectory(Path.Combine(fonts.DirectoryPath, "sub"));
            File.Copy(Path.Combine(fontDir, "consola.ttf"), Path.Combine(sub.FullName, "nested.ttf"));
            fonts.Refresh();
            string local = fonts.Choices.Single(n => n.StartsWith(FontCatalog.LocalPrefix));
            Check(local.EndsWith("Arial") && fonts.Choices.Contains("Arial") && fonts.Status.Contains("2 个文件"),
                  "top-level private font filtering: " + fonts.Status);
            string resolved = fonts.WithFonts(local, "", 0.72f, FontStyle.Regular, (a, b) => a.Name + "|" + b.Name);
            Check(resolved == "Arial|Arial", "private font selection and translation inheritance");
            var cfg = new Configuration { Font = local, Color = Vector3.UnitX, GlowStrength = 0 };
            Pixels Render(string original = "Main glyph", string? translated = null)
            {
                var p = TextRaster.Make(original, translated, new Ink(cfg), fonts, CancellationToken.None);
                Check(p.Width > 0 && p.Height > 0 && p.Height % 2 == 0 && p.Rgba.Length == p.Width * p.Height * 4 &&
                      p.Rgba.Length <= TextureCache.ByteBudget / WorldScene.Capacity &&
                      p.GlyphSize.X >= p.Width && p.GlyphSize.Y >= p.Height / 2 &&
                      p.Rgba.Any(v => v != 0), "atlas dimensions, content and byte budget");
                for (int i = p.Rgba.Length / 2; i < p.Rgba.Length; i += 4)
                    if (p.Rgba[i + 3] != 0) Check(p.Rgba[i] == 255 && p.Rgba[i+1] == 255 && p.Rgba[i+2] == 255, "white sweep");
                return p;
            }
            var baseline = Render();
            cfg.Font = "[本地] broken";
            var fallback = Render();
            cfg.Font = VisualStyle.DefaultFont;
            Check(Render().Rgba.SequenceEqual(fallback.Rgba), "missing/bad local font uses default");
            cfg.Font = local;
            var plain = Render("Same\nSame");
            cfg.Raster = new() { TranslationOwnColor = true, TranslationColor = Vector3.UnitY, TranslationOpacity = 0.5f };
            Check(plain.Rgba.SequenceEqual(Render("Same\nSame").Rgba), "GPose multiline keeps one style");
            var parsed = Lrc.Parse("local", "[00:01]Same\n[00:01]Same again", "[00:01]Translated").Lines.Single();
            Check(parsed.Original.Contains('\n') && parsed.Translation == "Translated", "explicit translation boundary");
            var dual = Render(parsed.Original, parsed.Translation);
            int green = 0, red = 0, lastRed = -1, firstGreen = int.MaxValue;
            for (int i = 0; i < dual.Rgba.Length / 2; i += 4)
            {
                if (dual.Rgba[i] > 230 && dual.Rgba[i + 3] > 230) { red++; lastRed = i; }
                if (dual.Rgba[i+1] > 230 && dual.Rgba[i + 3] > 100)
                {
                    Check(dual.Rgba[i + 3] <= 128, "independent translation opacity");
                    firstGreen = Math.Min(firstGreen, i);
                    green++;
                }
            }
            Check(red > 0 && green > 0 && lastRed < firstGreen, "original and translation glyph colors and order");

            float cutPixel = dual.RowSplit * dual.Height / 2;
            Check(lastRed / (4 * dual.Width) < cutPixel && cutPixel < firstGreen / (4 * dual.Width) &&
                  plain.RowSplit == 0, "crystal seam between painted original and translation");
            cfg.Raster = new() { Gradient = true, GradientEnd = Vector3.UnitZ, GradientAngle = 0 };
            var grad = Render();
            Check(HasRgb(grad, (r,g,b) => r > 120 && b > 10) && HasRgb(grad, (r,g,b) => b > 120 && r < 120), "two-color gradient");
            cfg.Raster = cfg.Raster with { GradientAngle = 90 };
            Check(!grad.Rgba.SequenceEqual(Render().Rgba), "gradient angle");
            var plainInk = new Ink(cfg);
            cfg.Raster = cfg.Raster with { Rainbow = true, GradientAngle = 0 };
            var rainbow = Render("MMMMMMMMMMMMMM");
            int lastX = -1;
            foreach (var stop in new Vector3[] { new(255,107,117), new(255,171,89), new(255,232,99),
                         new(99,230,138), new(82,227,242), new(102,153,255), new(196,122,255) })
            {
                int columns = 0, sumX = 0;
                for (int x = 0; x < rainbow.Width; x++)
                for (int y = 0; y < rainbow.Height/2; y++)
                {
                    int k = 4*(y*rainbow.Width+x);
                    var rgb = new Vector3(rainbow.Rgba[k], rainbow.Rgba[k+1], rainbow.Rgba[k+2]);
                    if (rainbow.Rgba[k+3] < 248 || Vector3.Distance(rgb, stop) > 20) continue;
                    columns++;
                    sumX += x;
                    break;
                }
                Check(columns >= 3 && sumX/columns > lastX, $"ordered rainbow glyph pixels for {stop}: columns={columns}, sumX={sumX}, last={lastX}, width={rainbow.Width}");
                lastX = sumX/columns;
            }
            cfg.Raster = cfg.Raster with { Gradient = false };
            Check(rainbow.Rgba.SequenceEqual(Render("MMMMMMMMMMMMMM").Rgba), "rainbow takes precedence");
            cfg.Raster = cfg.Raster with { GradientAngle = 90 };
            Check(!rainbow.Rgba.SequenceEqual(Render("MMMMMMMMMMMMMM").Rgba), "rainbow angle");
            cfg.Raster = plainInk.Raster with { Rainbow = true };
            Check(!plainInk.Matches(cfg) && !new Ink(cfg).Equals(plainInk), "rainbow invalidates the atlas key");
            cfg.Raster = new() { Outline = true, OutlineColor = Vector3.UnitY, OutlineWidth = 5 };
            var outlined = Render();
            Check(HasRgb(outlined, (r,g,b) => r < 10 && g > 200 && b < 10) && SameMask(baseline, outlined), "independent outline");
            cfg.Raster = new() { Shadow = true, ShadowX = -8, ShadowY = 7, ShadowColor = Vector3.UnitZ };
            var shaded = Render();
            Check(HasRgb(shaded, (r,g,b) => r < 15 && g < 15 && b > 180, 5) && SameMask(baseline, shaded), "soft offset shadow");
            cfg.GlowStrength = 2;
            cfg.Glow = cfg.Color = Vector3.One;
            cfg.Raster = new() { ShadowX = 5, ShadowY = 4, ShadowColor = Vector3.Zero };
            var bright = Render();
            cfg.Raster = cfg.Raster with { Shadow = true };
            var shadowed = Render();
            int darkened = 0;
            for (int i = 0; i < bright.Rgba.Length / 2; i += 4)
                if (bright.Rgba[i+3] == 255 && bright.Rgba[i] > 245 && bright.Rgba[i] - shadowed.Rgba[i] > 15)
                    darkened++;
            Check(darkened > 20 && SameMask(bright, shadowed), "dark shadow visible within fully opaque glow");
            cfg.GlowStrength = 0;
            cfg.Color = Vector3.UnitX;
            var activeKinds = new[]
            {
                DecorationKind.OrbitalSingle, DecorationKind.OnsetSingle,
                DecorationKind.OrbitalDual, DecorationKind.TuningPinDual, DecorationKind.ResonanceDual,
            };
            Check(SettingsUi.Decorations.Select(d => d.Kind).SequenceEqual([DecorationKind.None, .. activeKinds]),
                  "UI lists None plus all five side ornaments");
            foreach (string legacyDeco in new[] { "1", "2", "3", "\"Rules\"", "\"Ruler\"", "\"SoftBar\"" })
            {
                var migrated = JsonConvert.DeserializeObject<Configuration>(
                    $"{{\"Version\":11,\"Raster\":{{\"Decoration\":{legacyDeco}}}}}")!;
                Check(migrated.Migrate() && migrated.Raster.Decoration == DecorationKind.None && !migrated.Migrate(),
                      "retired simple decoration migrates to None: " + legacyDeco);
            }
            cfg.Raster = new();
            var undecorated = Render();
            var ornamentAtlases = new List<byte[]>();
            foreach (var mode in activeKinds)
            {
                cfg.Raster = new() { Decoration = mode, DecorationColor = Vector3.UnitY, DecorationOpacity = 0.8f };
                var pureGlyphs = Render();
                Check(pureGlyphs.Rgba.SequenceEqual(undecorated.Rgba) &&
                      pureGlyphs.InkBounds.X < 0 && pureGlyphs.InkBounds.Z > 0 &&
                      pureGlyphs.InkBounds.Y < 0 && pureGlyphs.InkBounds.W > 0, "pure lyric atlas and tight ink bounds " + mode);

                var atlas = SideOrnament.Make(mode);
                Check(atlas.Width == SideOrnament.ZoneWidth && atlas.Height == SideOrnament.AtlasHeight &&
                      atlas.Rgba.Length == SideOrnament.ZoneWidth * SideOrnament.AtlasHeight * 4, "ornament atlas dimensions " + mode);
                bool hasEtch = false, hasBody = false, hasCore = false;
                for (int y = 0; y < SideOrnament.ZoneHeight; y++)
                for (int x = 0; x < SideOrnament.ZoneWidth; x++)
                {
                    int k0 = (y * SideOrnament.ZoneWidth + x) * 4;
                    if (atlas.Rgba[k0 + 3] > 40)
                    {
                        Check(atlas.Rgba[k0] == 0 && atlas.Rgba[k0 + 1] == 0 && atlas.Rgba[k0 + 2] == 0, "dark-etch zone is pure black");
                        hasEtch = true;
                    }
                    int k1 = ((SideOrnament.ZoneHeight + SideOrnament.Gutter + y) * SideOrnament.ZoneWidth + x) * 4;
                    if (atlas.Rgba[k1 + 3] > 120)
                    {
                        Check(atlas.Rgba[k1] == 255 && atlas.Rgba[k1 + 1] == 255 && atlas.Rgba[k1 + 2] == 255, "body zone is pure white");
                        hasBody = true;
                    }
                    int k2 = ((2 * (SideOrnament.ZoneHeight + SideOrnament.Gutter) + y) * SideOrnament.ZoneWidth + x) * 4;
                    if (atlas.Rgba[k2 + 3] > 140)
                    {
                        Check(atlas.Rgba[k2] == 255 && atlas.Rgba[k2 + 1] == 255 && atlas.Rgba[k2 + 2] == 255, "core zone is pure white");
                        hasCore = true;
                    }
                }
                for (int g = 0; g < SideOrnament.Gutter; g++)
                for (int x = 0; x < SideOrnament.ZoneWidth; x++)
                {
                    Check(atlas.Rgba[((SideOrnament.ZoneHeight + g) * SideOrnament.ZoneWidth + x) * 4 + 3] == 0 &&
                          atlas.Rgba[((2 * SideOrnament.ZoneHeight + SideOrnament.Gutter + g) * SideOrnament.ZoneWidth + x) * 4 + 3] == 0,
                          "transparent gutter isolation " + mode);
                }
                Check(hasEtch && hasBody && hasCore && ornamentAtlases.All(prev => !prev.SequenceEqual(atlas.Rgba)),
                      "distinct 3-zone ornament atlas " + mode);
                ornamentAtlases.Add(atlas.Rgba);
            }
            if (Environment.GetEnvironmentVariable("WORLDLYRICS_ORNAMENT_PREVIEW") is { Length: > 0 } previewPath)
                DumpOrnamentPreview(previewPath, activeKinds);
            cfg.Raster = new() { Bold = true, Italic = true, LetterSpacing = 6, LineSpacing = 12 };
            var spaced = Render("Same\nSame");
            Check(spaced.Width > plain.Width && spaced.Height > plain.Height, "type style and spacing");
            cfg.Raster = cfg.Raster with { Decoration = DecorationKind.ResonanceDual, DecorationPadding = 32, OutlineWidth = 8,
                Outline = true, Shadow = true, ShadowX = 20, Gradient = true, TranslationScale = 1.2f };
            var largeText = string.Concat(Enumerable.Repeat("长行 e\u0301 🐺 ", 200));
            var largest = Render(largeText, largeText);
            Check(largest.GlyphSize.X > largest.Width && TextRaster.FaceUvMax.Y == 0.5f, "large atlas downsampling");
            Console.WriteLine($"PASS  Private fonts, bad file fallback, bilingual and GPose masks, all static effects; stress atlas {largest.Width}x{largest.Height}, {largest.Rgba.Length:N0} bytes");
        }
        finally { scratch.Delete(true); }
    }

    static bool HasRgb(Pixels p, Func<int, int, int, bool> matches, int minAlpha = 64)
    {
        for (int i = 0; i < p.Rgba.Length / 2; i += 4)
            if (p.Rgba[i+3] >= minAlpha && matches(p.Rgba[i], p.Rgba[i+1], p.Rgba[i+2])) return true;
        return false;
    }

    static bool SameMask(Pixels a, Pixels b) => a.Width == b.Width && a.Height == b.Height &&
        a.Rgba.AsSpan(a.Rgba.Length / 2).SequenceEqual(b.Rgba.AsSpan(b.Rgba.Length / 2));

    static void DumpOrnamentPreview(string path, DecorationKind[] kinds)
    {
        int cellW = SideOrnament.ZoneWidth + 36, cellH = SideOrnament.ZoneHeight + 36;
        int cols = kinds.Length, rows = 4; // Row 0: Sunlit Stone Idle, Row 1: Sunlit Ruby, Row 2: Dark Plaza Rainbow, Row 3: Dark Plaza Gold HQ
        using var bmp = new System.Drawing.Bitmap(cols * cellW, rows * cellH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        for (int col = 0; col < cols; col++)
        {
            var atlas = SideOrnament.Make(kinds[col]);
            for (int row = 0; row < rows; row++)
            {
                var bg = row < 2 ? new Vector3(0.86f, 0.83f, 0.77f) : new Vector3(0.15f, 0.16f, 0.20f);
                for (int y = 0; y < cellH; y++)
                for (int x = 0; x < cellW; x++)
                {
                    float noise = 0.03f * MathF.Sin(x * 0.23f) * MathF.Cos(y * 0.19f);
                    var c = Vector3.Clamp(bg + new Vector3(noise), Vector3.Zero, Vector3.One);
                    int ox = x - (cellW - SideOrnament.ZoneWidth) / 2;
                    int oy = y - (cellH - SideOrnament.ZoneHeight) / 2;
                    if ((uint)ox < SideOrnament.ZoneWidth && (uint)oy < SideOrnament.ZoneHeight)
                    {
                        float etchA = atlas.Rgba[(oy * SideOrnament.ZoneWidth + ox) * 4 + 3] / 255f;
                        float bodyA = atlas.Rgba[((SideOrnament.ZoneHeight + SideOrnament.Gutter + oy) * SideOrnament.ZoneWidth + ox) * 4 + 3] / 255f;
                        float coreA = atlas.Rgba[((2 * (SideOrnament.ZoneHeight + SideOrnament.Gutter) + oy) * SideOrnament.ZoneWidth + ox) * 4 + 3] / 255f;
                        float vFrac = oy / (float)SideOrnament.ZoneHeight;

                        Vector3 bodyCol, coreCol;
                        float bScale, cScale, eScale;
                        if (row == 0) { bodyCol = Vector3.One; coreCol = Vector3.One; bScale = 0.78f; cScale = 0.72f; eScale = 0.48f; }
                        else if (row == 1) { bodyCol = new(1f, 0.28f, 0.30f); coreCol = new(1f, 0.68f, 0.64f); bScale = 0.95f; cScale = 1f; eScale = 0.54f; }
                        else if (row == 2)
                        {
                            bodyCol = SideOrnament.SampleOpalSpectrum(vFrac * 0.85f);
                            coreCol = Vector3.Lerp(bodyCol, Vector3.One, 0.52f);
                            bScale = 0.96f; cScale = 1f; eScale = 0.54f;
                        }
                        else { bodyCol = new(1f, 0.82f, 0.34f); coreCol = new(1f, 0.96f, 0.74f); bScale = 0.96f; cScale = 1f; eScale = 0.54f; }

                        c = Vector3.Lerp(c, Vector3.Zero, Math.Clamp(etchA * eScale, 0f, 1f));
                        c = Vector3.Lerp(c, bodyCol, Math.Clamp(bodyA * bScale, 0f, 1f));
                        c = Vector3.Lerp(c, coreCol, Math.Clamp(coreA * cScale, 0f, 1f));
                    }
                    bmp.SetPixel(col * cellW + x, row * cellH + y, System.Drawing.Color.FromArgb(255,
                        (int)(c.X * 255), (int)(c.Y * 255), (int)(c.Z * 255)));
                }
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}

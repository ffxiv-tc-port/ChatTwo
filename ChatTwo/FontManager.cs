using ChatTwo.Http;
using Dalamud.Interface;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using Dalamud.Bindings.ImGui;
using System.Text.Unicode;

namespace ChatTwo;

public class FontManager
{
    public IFontHandle Axis = null!;
    public IFontHandle AxisItalic = null!;

    public IFontHandle RegularFont = null!;
    public IFontHandle? ItalicFont;

    public IFontHandle FontAwesome = null!;

    // Lodestone symbol font: only the web interface and the debug HTML export use it, so it is read or
    // downloaded the first time one of them asks, never at load. A failed download returns empty and is
    // retried at most every 5 minutes.
    private readonly object GameSymGate = new();
    private Task<byte[]>? GameSymTask;
    private long GameSymFailedAt = long.MinValue / 2;

    private ushort[] Ranges = [];
    private ushort[] TcRange = [];
    private ushort[] JpRange = [];

    public static readonly HashSet<float> AxisFontSizeList =
    [
        9.6f, 10f, 12f, 14f, 16f,
        18f, 18.4f, 20f, 23f, 34f,
        36f, 40f, 45f, 46f, 68f, 90f,
    ];

    public Task<byte[]> GetGameSymFontAsync()
    {
        lock (GameSymGate)
        {
            if (GameSymTask is { IsCompleted: true, Result.Length: 0 } && Environment.TickCount64 - GameSymFailedAt >= 300_000)
                GameSymTask = null;
            return GameSymTask ??= Task.Run(LoadGameSymFont);
        }
    }

    private async Task<byte[]> LoadGameSymFont()
    {
        var filePath = Path.Combine(Plugin.Interface.ConfigDirectory.FullName, "FFXIV_Lodestone_SSF.ttf");
        try
        {
            if (File.Exists(filePath))
                return await File.ReadAllBytesAsync(filePath);

            using var response = await ServerCore.HttpClient.GetAsync("https://img.finalfantasyxiv.com/lds/pc/global/fonts/FFXIV_Lodestone_SSF.ttf");
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Dalamud.Utility.FilesystemUtil.WriteAllBytesSafe(filePath, bytes);
            return bytes;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Failed to load the Lodestone game symbol font");
            GameSymFailedAt = Environment.TickCount64;
            return [];
        }
    }

    private unsafe void SetUpRanges()
    {
        ushort[] BuildRange(IReadOnlyList<ushort>? chars, params nint[] ranges)
        {
            var builder = new ImFontGlyphRangesBuilderPtr(ImGuiNative.ImFontGlyphRangesBuilder());
            // text
            foreach (var range in ranges)
                builder.AddRanges((ushort*)range);

            // chars
            if (chars != null)
            {
                for (var i = 0; i < chars.Count; i += 2)
                {
                    if (chars[i] == 0)
                        break;

                    for (var j = (uint) chars[i]; j <= chars[i + 1]; j++)
                        builder.AddChar((ushort) j);
                }
            }

            // Ingame supported ranges
            var reader = new FdtReader(Plugin.DataManager.GetFile("common/font/axis_12.fdt")!.Data);
            foreach (var c in reader.Glyphs)
                builder.AddChar(c.Char);

            // various symbols
            // French
            // Romanian
            // builder.AddText("←→↑↓《》■※☀★★☆♥♡ヅツッシ☀☁☂℃℉°♀♂♠♣♦♣♧®©™€$£♯♭♪✓√◎◆◇♦■□〇●△▽▼▲‹›≤≥<«“”─＼～");
            builder.AddText("Œœ");
            builder.AddText("ĂăÂâÎîȘșȚț");

            // "Enclosed Alphanumerics" (partial) https://www.compart.com/en/unicode/block/U+2460
            for (var i = 0x2460; i <= 0x24B5; i++)
                builder.AddChar((char) i);

            builder.AddChar('⓪');
            return builder.BuildRangesToArray();
        }

        var ranges = new List<nint> { (nint)ImGui.GetIO().Fonts.GetGlyphRangesDefault() };
        foreach (var extraRange in Enum.GetValues<ExtraGlyphRanges>())
            if (Plugin.Config.ExtraGlyphRanges.HasFlag(extraRange))
                ranges.Add(extraRange.Range());

        Ranges = BuildRange(null, ranges.ToArray());
        TcRange = BuildTcRange();
        JpRange = BuildRange(GlyphRangesJapanese.GlyphRanges);
    }

    // GlyphRangesJapanese only covers the JIS kanji subset, so traditional Chinese characters
    // outside it never make it into the atlas and render as blanks. zh-TW pulls in the full
    // CJK Unified Ideographs block (plus Extension A) to cover them. Neither the global font's ranges nor
    // axis_12.fdt have bopomofo or its tone marks, so those come from this font too.
    internal static ushort[] BuildTcRange() =>
        default(FluentGlyphRangeBuilder)
            .WithLanguage("zh-TW")
            .With(
                UnicodeRanges.CjkSymbolsandPunctuation,
                UnicodeRanges.HalfwidthandFullwidthForms)
            .With(
                UnicodeRanges.Bopomofo,
                UnicodeRanges.BopomofoExtended,
                UnicodeRanges.CjkCompatibilityForms)
            // Symbols players type in chat. The first merged font wins a codepoint, so the ones the global
            // font already draws keep coming from it.
            .With(
                UnicodeRanges.LetterlikeSymbols,
                UnicodeRanges.NumberForms,
                UnicodeRanges.Arrows,
                UnicodeRanges.MathematicalOperators,
                UnicodeRanges.EnclosedAlphanumerics,
                UnicodeRanges.BoxDrawing,
                UnicodeRanges.BlockElements,
                UnicodeRanges.GeometricShapes,
                UnicodeRanges.MiscellaneousSymbols,
                UnicodeRanges.Dingbats,
                UnicodeRanges.KangxiRadicals,
                UnicodeRanges.CjkStrokes,
                UnicodeRanges.EnclosedCjkLettersandMonths,
                UnicodeRanges.CjkCompatibility,
                UnicodeRanges.CjkCompatibilityIdeographs,
                UnicodeRanges.SmallFormVariants)
            .With(0x02C7)
            .With(0x02C9, 0x02CB)
            .With(0x02D9)
            .With(0x02EA, 0x02EB)
            .BuildExact();

    public void BuildFonts()
    {
        // The atlas keeps building every handle it ever made, so the replaced ones are disposed. Not
        // right away: this runs from the settings window's Draw, inside a Push() of the old handle.
        IFontHandle?[] replaced = Axis == null ? [] : [Axis, AxisItalic, FontAwesome, RegularFont, ItalicFont];
        if (replaced.Length > 0)
            Plugin.Framework.RunOnTick(() =>
            {
                // Delayed work outlives an unload; by then the atlas already took the handles down.
                if (!Unloaded)
                    DisposeHandles(replaced);
            }, delayTicks: 1);

        SetUpRanges();

        Axis = Plugin.Interface.UiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, SizeInPx(Plugin.Config.FontSizeV2)));
        AxisItalic = Plugin.Interface.UiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, SizeInPx(Plugin.Config.FontSizeV2))
        {
            SkewStrength = SizeInPx(Plugin.Config.FontSizeV2) / 6
        });

        FontAwesome = Plugin.Interface.UiBuilder.FontAtlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk => tk.AddFontAwesomeIconFont(new SafeFontConfig { SizePx = GetFontSize() }));
            e.OnPostBuild(tk => tk.FitRatio(tk.Font));
        });

        RegularFont = Plugin.Interface.UiBuilder.FontAtlas.NewDelegateFontHandle(
            e => e.OnPreBuild(
                tk =>
                {
                    var config = new SafeFontConfig {SizePt = Plugin.Config.GlobalFontV2.SizePt, GlyphRanges = Ranges};
                    config.MergeFont = Plugin.Config.GlobalFontV2.FontId.AddToBuildToolkit(tk, config);

                    config.SizePt = Plugin.Config.JapaneseFontV2.SizePt;
                    config.GlyphRanges = TcRange;
                    Plugin.Config.JapaneseFontV2.FontId.AddToBuildToolkit(tk, config);

                    config.GlyphRanges = JpRange;
                    Plugin.Config.JapaneseFontV2.FontId.AddToBuildToolkit(tk, config);

                    config.SizePt = Plugin.Config.SymbolsFontSizeV2;
                    tk.AddGameSymbol(config);

                    tk.Font = config.MergeFont;
                }
            ));

        if (Plugin.Config.ItalicEnabled)
        {
            ItalicFont = Plugin.Interface.UiBuilder.FontAtlas.NewDelegateFontHandle(
                e => e.OnPreBuild(
                    tk =>
                    {
                        var config = new SafeFontConfig {SizePt = Plugin.Config.ItalicFontV2.SizePt, GlyphRanges = Ranges};
                        config.MergeFont = Plugin.Config.ItalicFontV2.FontId.AddToBuildToolkit(tk, config);

                        config.SizePt = Plugin.Config.JapaneseFontV2.SizePt;
                        config.GlyphRanges = TcRange;
                        Plugin.Config.JapaneseFontV2.FontId.AddToBuildToolkit(tk, config);

                        config.GlyphRanges = JpRange;
                        Plugin.Config.JapaneseFontV2.FontId.AddToBuildToolkit(tk, config);

                        config.SizePt = Plugin.Config.SymbolsFontSizeV2;
                        tk.AddGameSymbol(config);

                        tk.Font = config.MergeFont;
                    }
                ));
        }
        else
        {
            ItalicFont = null;
        }
    }

    private volatile bool Unloaded;

    public void MarkUnloaded() => Unloaded = true;

    private static void DisposeHandles(IFontHandle?[] handles)
    {
        foreach (var handle in handles)
        {
            try
            {
                handle?.Dispose();
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Could not dispose a replaced font handle");
            }
        }
    }

    public static float SizeInPt(float px) => (float) (px * 3.0 / 4.0);
    public static float SizeInPx(float pt) => (float) (pt * 4.0 / 3.0);
    public static float GetFontSize() => Plugin.Config.FontsEnabled ? Plugin.Config.GlobalFontV2.SizePx : SizeInPx(Plugin.Config.FontSizeV2);
}

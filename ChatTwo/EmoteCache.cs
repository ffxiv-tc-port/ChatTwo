using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChatTwo.Http;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Utility;
using Dalamud.Bindings.ImGui;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace ChatTwo;

public static class EmoteCache
{
    private static readonly string[] NotWorking =
    [
        ":tf:", "(ditto)", "c!", "h!", "l!", "M&Mjc", "LUL3D", "p!",
        "POLICE2", "r!", "Pussy", "s!", "v!", "w!", "x0r6ztGiggle",
        "z!", "xar2EDM", "iron95Pls", "Clap2", "AlienPls3", "Life",
        "peepoPogClimbingTreeHard4House", "monkaGIGAftRobertDowneyJr",
        "DogLookingSussyAndCold", "DICKS"
    ];

    private const string BetterTTV = "https://api.betterttv.net/3";
    private const string GlobalEmotes = $"{BetterTTV}/cached/emotes/global";
    private const string EmotePath = "https://cdn.betterttv.net/emote/{0}/3x";

    [Serializable]
    public struct Emote()
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("imageType")]
        public string ImageType { get; set; } = string.Empty;
    }

    public enum LoadingState
    {
        Unloaded,
        Loading,
        Done
    }

    // All of this data is uninitalized while State is not `LoadingState.Done`
    public static LoadingState State = LoadingState.Unloaded;

    private static readonly Dictionary<string, Emote> Cache = new();
    private static readonly Dictionary<string, EmoteBase> EmoteImages = new();

    public static string[] SortedCodeArray = [];

    public static async Task LoadData()
    {
        if (State is not LoadingState.Unloaded)
            return;

        State = LoadingState.Loading;

        // The online list is optional: without it the bundled SharedEmoteList.json still loads.
        Emote[]? globalEmotes = null;
        try
        {
            using var global = await ServerCore.HttpClient.GetAsync(GlobalEmotes);
            global.EnsureSuccessStatusCode();
            globalEmotes = JsonSerializer.Deserialize<Emote[]>(await global.Content.ReadAsStringAsync());
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "BetterTTV global emote list could not be downloaded; using only the bundled list");
        }

        try
        {
            foreach (var emote in globalEmotes ?? [])
                if (!NotWorking.Contains(emote.Code))
                    Cache.TryAdd(emote.Code, emote);

            var jsonString = await File.ReadAllTextAsync(Path.Combine(Plugin.Interface.AssemblyLocation.Directory!.FullName, "SharedEmoteList.json"));
            foreach (var emote in JsonSerializer.Deserialize<Emote[]>(jsonString)!)
                if (!NotWorking.Contains(emote.Code))
                    Cache.TryAdd(emote.Code, emote);

            SortedCodeArray = Cache.Keys.Order().ToArray();
            Plugin.Log.Information($"BetterTTV emote cache ready: {SortedCodeArray.Length} emotes (online list: {(globalEmotes != null ? "yes" : "no")}, static SharedEmoteList.json)");
            State = LoadingState.Done;
        }
        catch (Exception ex)
        {
            // Back to Unloaded so the next LoadData (settings save) tries again instead of staying stuck.
            Cache.Clear();
            State = LoadingState.Unloaded;
            Plugin.Log.Error(ex, "BetterTTV cache wasn't initialized");
        }
    }

    public static void Dispose()
    {
        foreach (var emote in EmoteImages.Values)
            emote.InnerDispose();
    }

    public static bool Exists(string code)
    {
        return State is LoadingState.Done && SortedCodeArray.Contains(code);
    }

    // Same answer as Exists(code.ToString()) (ordinal, like string[].Contains), without making the string.
    public static bool Exists(System.Text.StringBuilder code)
    {
        if (State is not LoadingState.Done)
            return false;

        foreach (var known in SortedCodeArray)
            if (known.Length == code.Length && code.Equals(known.AsSpan()))
                return true;

        return false;
    }

    public static EmoteBase? GetEmote(string code)
    {
        if (State is not LoadingState.Done)
            return null;

        if (!Cache.TryGetValue(code, out var emoteDetail))
            return null;

        if (EmoteImages.TryGetValue(emoteDetail.Id, out var emote))
            return emote;

        try
        {
            if (emoteDetail.ImageType == "gif")
            {
                var animatedEmote = new ImGuiGif().Prepare(emoteDetail);
                EmoteImages.Add(emoteDetail.Id, animatedEmote);
                return animatedEmote;
            }

            var staticEmote = new ImGuiEmote().Prepare(emoteDetail);
            EmoteImages.Add(emoteDetail.Id, staticEmote);

            return staticEmote;
        }
        catch
        {
            Plugin.Log.Error("Failed to convert");
            return null;
        }
    }

    public abstract class EmoteBase
    {
        public bool Failed;
        public bool IsLoaded;

        public byte[] RawData = [];

        protected IDalamudTextureWrap? Texture;

        public virtual void Draw(Vector2 size)
        {
            ImGui.Image(Texture!.Handle, size);
        }

        private static string CachedFilePath(Emote emote)
            => Path.Join(Plugin.Interface.ConfigDirectory.FullName, "EmoteCacheV1", $"{emote.Id}.{emote.ImageType}");

        // A file that did not decode is dropped, so the next session downloads it again.
        protected static void ForgetCachedFile(Emote emote)
        {
            try
            {
                File.Delete(CachedFilePath(emote));
            }
            catch (Exception)
            {
                // Best effort: the emote just stays broken, as before.
            }
        }

        public async Task<byte[]> LoadAsync(Emote emote)
        {
            var filePath = CachedFilePath(emote);
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            if (File.Exists(filePath))
            {
                RawData = await File.ReadAllBytesAsync(filePath);
            }
            else
            {
                // Only a complete, successful download is cached: an error page or a cut-off file would
                // otherwise be read back from disk forever. Throwing leaves Failed handling to the caller.
                using var content = await ServerCore.HttpClient.GetAsync(EmotePath.Format(emote.Id));
                content.EnsureSuccessStatusCode();
                RawData = await content.Content.ReadAsByteArrayAsync();

                var partPath = filePath + ".part";
                await File.WriteAllBytesAsync(partPath, RawData);
                File.Move(partPath, filePath, true);
            }

            return RawData;
        }

        public abstract void InnerDispose();
    }

    public sealed class ImGuiEmote : EmoteBase
    {
        public ImGuiEmote Prepare(Emote emote)
        {
            Task.Run(() => Load(emote));
            return this;
        }

        private async void Load(Emote emote)
        {
            try
            {
                var image = await LoadAsync(emote);
                if (image.Length <= 0)
                    return;

                Texture = await Plugin.TextureProvider.CreateFromImageAsync(image);
                IsLoaded = true;
            }
            catch (Exception ex)
            {
                Failed = true;
                ForgetCachedFile(emote);
                Plugin.Log.Error(ex, $"Unable to load {emote.Code} with id {emote.Id}");
            }
        }

        public override void InnerDispose()
        {
            Texture?.Dispose();
        }
    }

    public sealed class ImGuiGif : EmoteBase
    {
        private List<(IDalamudTextureWrap Texture, float Delay)> Frames = [];
        private float FrameTimer;
        private int CurrentFrame;
        private ulong GlobalFrameCount;

        public override void Draw(Vector2 size)
        {
            if (Frames.Count == 0)
                return;

            if (CurrentFrame >= Frames.Count)
            {
                CurrentFrame = 0;
                FrameTimer = -1f;
            }

            var frame = Frames[CurrentFrame];
            if (FrameTimer <= 0.0f)
                FrameTimer = frame.Delay;

            ImGui.Image(frame.Texture.Handle, size);

            if (GlobalFrameCount == Plugin.Interface.UiBuilder.FrameCount)
                return;

            GlobalFrameCount = Plugin.Interface.UiBuilder.FrameCount;

            FrameTimer -= ImGui.GetIO().DeltaTime;
            if (FrameTimer <= 0f)
                CurrentFrame++;
        }

        public override void InnerDispose()
        {
            Frames.ForEach(f => f.Texture.Dispose());
            Frames.Clear();
        }

        public ImGuiGif Prepare(Emote emote)
        {
            Task.Run(() => Load(emote));
            return this;
        }

        private async void Load(Emote emote)
        {
            try
            {
                var image = await LoadAsync(emote);
                if (image.Length <= 0)
                    return;

                using var ms = new MemoryStream(image);
                using var img = Image.Load<Rgba32>(ms);
                if (img.Frames.Count == 0)
                    return;

                var frames = new List<(IDalamudTextureWrap Tex, float Delay)>();
                foreach (var frame in img.Frames)
                {
                    var delay = frame.Metadata.GetGifMetadata().FrameDelay / 100f;

                    // Follows the same pattern as browsers, anything under 0.02s delay will be rounded up to 0.1s
                    if (delay < 0.02f)
                        delay = 0.1f;

                    var buffer = new byte[4 * frame.Width * frame.Height];
                    frame.CopyPixelDataTo(buffer);
                    var tex = await Plugin.TextureProvider.CreateFromRawAsync(RawImageSpecification.Rgba32(frame.Width, frame.Height), buffer);
                    frames.Add((tex, delay));
                }

                Frames = frames;
                IsLoaded = true;
            }
            catch (Exception ex)
            {
                Failed = true;
                ForgetCachedFile(emote);
                Plugin.Log.Error(ex, $"Unable to load {emote.Code} with id {emote.Id}");
            }
        }
    }
}
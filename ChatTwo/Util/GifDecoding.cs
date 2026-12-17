using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.PixelFormats;

namespace ChatTwo.Util;

// Contract: decodes GIF and nothing else. Image.Load picks the decoder from the bytes, so a downloaded or cached
// file that is really TIFF would reach ImageSharp 3.1.x's TIFF decoder (known advisories; 3.2 needs a licence key).
// Non-GIF input throws UnknownImageFormatException, which callers handle as an ordinary failed load.
// Kept free of Dalamud so an offline probe can compile this file as-is.
public static class GifDecoding
{
    private static readonly DecoderOptions Options = new()
    {
        Configuration = new SixLabors.ImageSharp.Configuration(new GifConfigurationModule()),
    };

    public static Image<Rgba32> Load(Stream stream) => Image.Load<Rgba32>(Options, stream);
}

using System.Text;

namespace ChatTwo.Util;

// Contract: ImGui's InputText callback reports and accepts CursorPos as a UTF-8 BYTE offset into
// data.Buf, while ChatInput and every other position Chat 2 keeps is a UTF-16 char index. Every
// read of a callback position and every write to data.CursorPos goes through this class.
// No Dalamud dependency on purpose: tests/Utf8CursorTests compiles this file on its own.
public static class Utf8Cursor
{
    // Char index of the given byte offset (clamped to the buffer). Invalid sequences count the way
    // Encoding.UTF8.GetString decodes them, so the result indexes the string built from the buffer.
    public static int ByteToChar(ReadOnlySpan<byte> utf8, int byteOffset)
    {
        byteOffset = Math.Clamp(byteOffset, 0, utf8.Length);
        return Encoding.UTF8.GetCharCount(utf8[..byteOffset]);
    }

    // Byte offset of the given char index (clamped to the buffer). An index that falls inside a
    // surrogate pair moves to after the pair, so the result never splits a code point.
    public static int CharToByte(ReadOnlySpan<byte> utf8, int charIndex)
    {
        if (charIndex <= 0)
            return 0;

        var chars = 0;
        var i = 0;
        while (i < utf8.Length)
        {
            System.Text.Rune.DecodeFromUtf8(utf8[i..], out var rune, out var consumed);
            chars += rune.Utf16SequenceLength;
            i += consumed;
            if (chars >= charIndex)
                break;
        }

        return i;
    }

    // The word Tab-completion replaces: from just after the last space before the cursor up to the
    // cursor, all in char indices of `text`.
    public static (string ToComplete, int Start, int End) CompletionSpan(string text, int cursorChar)
    {
        cursorChar = Math.Clamp(cursorChar, 0, text.Length);
        var start = cursorChar == 0 ? 0 : text.LastIndexOf(' ', cursorChar - 1) + 1;
        return (text[start..cursorChar], start, cursorChar);
    }
}

using System.Text;
using ChatTwo.Util;

// 離線測試：Utf8Cursor（ImGui InputText 回呼的 CursorPos 是 UTF-8 位元組位移，Chat 2 其餘位置是字元索引）。
// 執行：dotnet run -c Release --project tests/Utf8CursorTests/Utf8CursorTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。
// 校準：舊的混合單位算法（照抄改前的 InputHandler.Callback）在同樣例子上必須被判為錯。

internal static class Program
{
    private static int failures;
    private static int passes;

    private static int Main()
    {
        Run(nameof(ThreeCjkChars), ThreeCjkChars);
        Run(nameof(CompletionAfterCjkWordAndSpace), CompletionAfterCjkWordAndSpace);
        Run(nameof(CompletionAsciiAfterCjk), CompletionAsciiAfterCjk);
        Run(nameof(CompletionCjkAfterAsciiOnly), CompletionCjkAfterAsciiOnly);
        Run(nameof(CursorAtZeroAndPastEnd), CursorAtZeroAndPastEnd);
        Run(nameof(SurrogatePairNeverSplit), SurrogatePairNeverSplit);
        Run(nameof(InvalidUtf8MatchesGetString), InvalidUtf8MatchesGetString);
        Run(nameof(RandomRoundTrip), RandomRoundTrip);
        Run(nameof(CalibrationOldFormulaIsWrong), CalibrationOldFormulaIsWrong);

        Console.WriteLine($"passed {passes}, failed {failures}");
        return failures == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            passes++;
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine($"FAIL {name}: {ex.Message}");
        }
    }

    private static void Eq<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: expected {expected}, got {actual}");
    }

    private static byte[] U(string s) => Encoding.UTF8.GetBytes(s);

    // 「你好嗎」：3 字、9 位元組；要把游標放在字元 3（結尾）＝寫 9。
    private static void ThreeCjkChars()
    {
        var b = U("你好嗎");
        Eq(9, b.Length, "bytes");
        Eq(9, Utf8Cursor.CharToByte(b, 3), "CharToByte(3)");
        Eq(3, Utf8Cursor.ByteToChar(b, 9), "ByteToChar(9)");
        Eq(3, Utf8Cursor.CharToByte(b, 1), "CharToByte(1)");
    }

    // 「/p 你好 」：6 字、10 位元組；游標在結尾按 Tab ⇒ 要補全的是空字串，起訖都是 6。
    private static void CompletionAfterCjkWordAndSpace()
    {
        var s = "/p 你好 ";
        var b = U(s);
        Eq(10, b.Length, "bytes");
        var cur = Utf8Cursor.ByteToChar(b, b.Length);
        Eq(6, cur, "cursor char");
        var (word, start, end) = Utf8Cursor.CompletionSpan(s, cur);
        Eq("", word, "word");
        Eq(6, start, "start");
        Eq(6, end, "end");
        _ = s[..end] + s[end..];
    }

    // 「你好 abc」：游標在結尾 ⇒ 補全「abc」，起 3 訖 6。
    private static void CompletionAsciiAfterCjk()
    {
        var s = "你好 abc";
        var b = U(s);
        var (word, start, end) = Utf8Cursor.CompletionSpan(s, Utf8Cursor.ByteToChar(b, b.Length));
        Eq("abc", word, "word");
        Eq(3, start, "start");
        Eq(6, end, "end");
    }

    // 「/p 你好」：中文前只有 ASCII ⇒ 起 3 訖 5（改前也對，用來確認沒改壞）。
    private static void CompletionCjkAfterAsciiOnly()
    {
        var s = "/p 你好";
        var b = U(s);
        var (word, start, end) = Utf8Cursor.CompletionSpan(s, Utf8Cursor.ByteToChar(b, b.Length));
        Eq("你好", word, "word");
        Eq(3, start, "start");
        Eq(5, end, "end");
    }

    private static void CursorAtZeroAndPastEnd()
    {
        var b = U("ab你");
        Eq(0, Utf8Cursor.CharToByte(b, 0), "CharToByte(0)");
        Eq(0, Utf8Cursor.CharToByte(b, -5), "CharToByte(-5)");
        Eq(b.Length, Utf8Cursor.CharToByte(b, 99), "CharToByte(past end)");
        Eq(3, Utf8Cursor.ByteToChar(b, 99), "ByteToChar(past end)");
        Eq(0, Utf8Cursor.ByteToChar(b, -1), "ByteToChar(-1)");
        Eq(("", 0, 0), Utf8Cursor.CompletionSpan("abc", 0), "CompletionSpan at 0");
    }

    // 😀 是兩個 char、4 個位元組；落在 pair 中間的字元索引往後移到 pair 之後。
    private static void SurrogatePairNeverSplit()
    {
        var b = U("a😀b");
        Eq(1, Utf8Cursor.CharToByte(b, 1), "before pair");
        Eq(5, Utf8Cursor.CharToByte(b, 2), "inside pair");
        Eq(5, Utf8Cursor.CharToByte(b, 3), "after pair");
        Eq(3, Utf8Cursor.ByteToChar(b, 5), "ByteToChar after pair");
    }

    private static void InvalidUtf8MatchesGetString()
    {
        byte[] b = [0x61, 0xE4, 0xBD, 0x62, 0xFF, 0x63, 0xE4];
        var s = Encoding.UTF8.GetString(b);
        for (var i = 0; i <= b.Length; i++)
        {
            var c = Utf8Cursor.ByteToChar(b, i);
            Eq(Encoding.UTF8.GetString(b, 0, i).Length, c, $"ByteToChar({i})");
        }

        Eq(b.Length, Utf8Cursor.CharToByte(b, s.Length), "CharToByte(end)");
    }

    // 隨機混合 ASCII／中文／表情：每個碼位邊界都要互轉一致。
    private static void RandomRoundTrip()
    {
        var rng = new Random(1205);
        string[] pool = ["a", " ", "/", "你", "好", "嗎", "é", "😀", "　"];
        for (var n = 0; n < 2000; n++)
        {
            var sb = new StringBuilder();
            var len = rng.Next(0, 20);
            for (var k = 0; k < len; k++)
                sb.Append(pool[rng.Next(pool.Length)]);
            var s = sb.ToString();
            var b = U(s);
            for (var ci = 0; ci <= s.Length; ci++)
            {
                if (ci > 0 && ci < s.Length && char.IsLowSurrogate(s[ci]))
                    continue;
                var bi = Utf8Cursor.CharToByte(b, ci);
                Eq(Encoding.UTF8.GetByteCount(s.AsSpan(0, ci)), bi, $"CharToByte '{s}' {ci}");
                Eq(ci, Utf8Cursor.ByteToChar(b, bi), $"ByteToChar '{s}' {bi}");
            }
        }
    }

    // 改前的算法：以位元組往回找空白，起點是位元組、終點是混合單位。
    private static (string Word, int Start, int End) OldCompletion(byte[] buf, int cursorByte)
    {
        int white;
        for (white = cursorByte - 1; white >= 0; white--)
            if (buf[white] == ' ')
                break;
        var end = cursorByte - white - 1;
        var word = Encoding.UTF8.GetString(buf, white + 1, end);
        return (word, white + 1, cursorByte - (end - word.Length));
    }

    private static void CalibrationOldFormulaIsWrong()
    {
        var wrong = 0;
        foreach (var s in new[] { "/p 你好 ", "你好 abc" })
        {
            var b = U(s);
            var (_, start, end) = OldCompletion(b, b.Length);
            try
            {
                _ = s[..start] + s[end..];
            }
            catch (ArgumentOutOfRangeException)
            {
                wrong++;
            }
        }

        Eq(2, wrong, "old formula throws on the two non-ASCII-prefix examples");

        var ok = U("/p 你好");
        Eq((3, 5), (OldCompletion(ok, ok.Length).Start, OldCompletion(ok, ok.Length).End), "old formula on ASCII-only prefix");

        // 改前把字元數 3 直接寫進 CursorPos，ImGui 當位元組 3 換算回去＝第 1 字後，不是結尾。
        Eq(1, Utf8Cursor.ByteToChar(U("你好嗎"), 3), "old write (char count as bytes) lands after the first char");
    }
}

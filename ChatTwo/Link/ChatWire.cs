using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ChatTwo.Code;

namespace ChatTwo.Link;

// 本檔契約：不引用 Dalamud（離線測試直接編它）。這裡只有線上格式、上限與白名單；碰遊戲的事在 ChatLink。
// 線上的聊天只帶顯示用資料：文字塊（文字＋顏色樣式）與圖示塊。連結一律不帶：收到的那台點了也不能對自己的遊戲做事。

/// <summary>一個文字塊或圖示塊。<see cref="Source"/>＝ChunkSource（0 無、1 寄件者、2 內容）。</summary>
internal sealed record WireChunk(bool IsIcon, byte Source, string Text, ushort? Fallback, uint? Foreground, uint? Glow, bool Italic, uint Icon)
{
    internal static WireChunk OfText(byte source, string text, ushort? fallback = null, uint? foreground = null, uint? glow = null, bool italic = false)
        => new(false, source, text, fallback, foreground, glow, italic, 0);

    internal static WireChunk OfIcon(byte source, uint icon) => new(true, source, string.Empty, null, null, null, false, icon);
}

/// <summary>一則訊息。密語另帶對方名字與世界（<see cref="TellWorld"/>＝World 表列號，0＝沒有）。</summary>
internal sealed record WireMessage(
    Guid Id,
    long UnixMs,
    ushort Type,
    IReadOnlyList<WireChunk> Sender,
    IReadOnlyList<WireChunk> Content,
    string TellName,
    uint TellWorld);

internal static class ChatWire
{
    internal const int MaxChunksPerPart = 128;
    internal const int MaxChunkChars = 2000;
    internal const int MaxMessageChars = 8000;

    /// <summary>單則編碼後的上限；超過就不送（計數）。</summary>
    internal const int MaxMessageBytes = 24 * 1024;

    /// <summary>一個 chat 訊框最多幾則。</summary>
    internal const int MaxBatch = 64;

    internal const int MaxNameChars = 32;
    private const uint MaxIcon = 10_000;
    private const long EarliestUnixMs = 1_577_836_800_000; // 2020-01-01
    private const long LatestUnixMs = 4_102_444_800_000; // 2100-01-01

    /// <summary>編碼一則；超過 <see cref="MaxMessageBytes"/> 回 null。</summary>
    internal static byte[]? Encode(WireMessage m)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("id", m.Id.ToString("N"));
            w.WriteNumber("at", m.UnixMs);
            w.WriteNumber("ty", m.Type);
            WriteChunks(w, "s", m.Sender);
            WriteChunks(w, "c", m.Content);
            if (m.TellName.Length > 0 && m.TellWorld != 0)
            {
                w.WriteString("tn", m.TellName);
                w.WriteNumber("tw", m.TellWorld);
            }

            w.WriteEndObject();
        }

        return buffer.WrittenCount > MaxMessageBytes ? null : buffer.WrittenSpan.ToArray();
    }

    private static void WriteChunks(Utf8JsonWriter w, string name, IReadOnlyList<WireChunk> chunks)
    {
        w.WriteStartArray(name);
        foreach (var c in chunks)
        {
            w.WriteStartArray();
            if (c.IsIcon)
            {
                w.WriteNumberValue(1);
                w.WriteNumberValue(c.Source);
                w.WriteNumberValue(c.Icon);
            }
            else
            {
                w.WriteNumberValue(0);
                w.WriteNumberValue(c.Source);
                w.WriteStringValue(c.Text);
                WriteNullable(w, c.Fallback);
                WriteNullable(w, c.Foreground);
                WriteNullable(w, c.Glow);
                w.WriteNumberValue(c.Italic ? 1 : 0);
            }

            w.WriteEndArray();
        }

        w.WriteEndArray();
    }

    private static void WriteNullable(Utf8JsonWriter w, uint? value)
    {
        if (value is { } v)
            w.WriteNumberValue(v);
        else
            w.WriteNullValue();
    }

    private static void WriteNullable(Utf8JsonWriter w, ushort? value)
    {
        if (value is { } v)
            w.WriteNumberValue(v);
        else
            w.WriteNullValue();
    }

    /// <summary>一個 chat 訊框：已編碼的各則原樣放進陣列。</summary>
    internal static byte[] BuildFrame(IReadOnlyList<byte[]> encoded)
        => LinkJson.Build("chat", w =>
        {
            w.WriteStartArray("m");
            foreach (var raw in encoded)
                w.WriteRawValue(raw);
            w.WriteEndArray();
        });

    /// <summary>讀一則。不合格回 null 並給原因代碼（呼叫端計數；不斷線）。</summary>
    internal static WireMessage? TryRead(JsonElement e, out string why)
    {
        why = "bad-shape";
        if (e.ValueKind != JsonValueKind.Object)
            return null;
        if (!e.TryGetProperty("id", out var idEl) || !LinkJson.TryString(idEl, out var idText)
            || !Guid.TryParseExact(idText, "N", out var id) || id == Guid.Empty)
            return null;
        if (!e.TryGetProperty("at", out var atEl) || !LinkJson.TryInteger(atEl, EarliestUnixMs, LatestUnixMs, out var at))
            return null;
        if (!e.TryGetProperty("ty", out var tyEl) || !LinkJson.TryInteger(tyEl, 0, 127, out var ty) || !Enum.IsDefined(typeof(ChatType), (ushort) ty))
        {
            why = "bad-type";
            return null;
        }

        var chars = 0;
        if (!e.TryGetProperty("s", out var sEl) || ReadChunks(sEl, ref chars) is not { } sender
            || !e.TryGetProperty("c", out var cEl) || ReadChunks(cEl, ref chars) is not { } content)
        {
            why = chars > MaxMessageChars ? "too-large" : "bad-chunk";
            return null;
        }

        var tellName = string.Empty;
        long tellWorld = 0;
        if (e.TryGetProperty("tn", out var tnEl))
        {
            if (!LinkJson.TryString(tnEl, out tellName) || !e.TryGetProperty("tw", out var twEl)
                || !LinkJson.TryInteger(twEl, 0, uint.MaxValue, out tellWorld))
                return null;
            if (!RemoteSendRules.IsPlausibleName(tellName) || tellWorld == 0)
            {
                tellName = string.Empty;
                tellWorld = 0;
            }
        }

        why = string.Empty;
        return new WireMessage(id, at, (ushort) ty, sender, content, tellName, (uint) tellWorld);
    }

    private static List<WireChunk>? ReadChunks(JsonElement array, ref int chars)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxChunksPerPart)
            return null;
        var result = new List<WireChunk>(array.GetArrayLength());
        foreach (var c in array.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() < 3)
                return null;
            var v = new JsonElement[c.GetArrayLength()];
            var i = 0;
            foreach (var item in c.EnumerateArray())
                v[i++] = item;
            if (!LinkJson.TryInteger(v[0], 0, 1, out var kind) || !LinkJson.TryInteger(v[1], 0, 2, out var source))
                return null;
            if (kind == 1)
            {
                if (v.Length != 3 || !LinkJson.TryInteger(v[2], 0, MaxIcon, out var icon))
                    return null;
                result.Add(WireChunk.OfIcon((byte) source, (uint) icon));
                continue;
            }

            if (v.Length != 7 || !LinkJson.TryString(v[2], out var text))
                return null;
            chars += text.Length;
            if (text.Length > MaxChunkChars || chars > MaxMessageChars)
                return null;
            if (!TryNullableU16(v[3], out var fallback) || (fallback is { } fb && !Enum.IsDefined(typeof(ChatType), fb))
                || !TryNullableU32(v[4], out var fg) || !TryNullableU32(v[5], out var glow)
                || !LinkJson.TryInteger(v[6], 0, 1, out var italic))
                return null;
            result.Add(WireChunk.OfText((byte) source, CleanText(text), fallback, fg, glow, italic == 1));
        }

        return result;
    }

    private static bool TryNullableU32(JsonElement e, out uint? value)
    {
        value = null;
        if (e.ValueKind == JsonValueKind.Null)
            return true;
        if (!LinkJson.TryInteger(e, 0, uint.MaxValue, out var v))
            return false;
        value = (uint) v;
        return true;
    }

    private static bool TryNullableU16(JsonElement e, out ushort? value)
    {
        value = null;
        if (e.ValueKind == JsonValueKind.Null)
            return true;
        if (!LinkJson.TryInteger(e, 0, ushort.MaxValue, out var v))
            return false;
        value = (ushort) v;
        return true;
    }

    /// <summary>換行保留（遊戲的多行訊息），其他控制字元換成空白。</summary>
    internal static string CleanText(string s)
    {
        var dirty = false;
        foreach (var ch in s)
        {
            if (char.IsControl(ch) && ch != '\n')
            {
                dirty = true;
                break;
            }
        }

        if (!dirty)
            return s;
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            sb.Append(char.IsControl(ch) && ch != '\n' ? ' ' : ch);
        return sb.ToString();
    }

    /// <summary>不送的分類：戰鬥、採集製作（量大、另一台用不到）。和 ChatCode.IsBattle／IsCraftOrGather 同一份清單。</summary>
    internal static bool IsExcludedByDefault(ChatType type) => type is
        ChatType.Error or ChatType.Damage or ChatType.Miss or ChatType.Action or ChatType.Item or ChatType.Healing
        or ChatType.GainBuff or ChatType.LoseBuff or ChatType.GainDebuff or ChatType.LoseDebuff or ChatType.BattleSystem
        or ChatType.Crafting or ChatType.Gathering or ChatType.GatheringSystem;
}

/// <summary>權杖桶：每秒補 <c>perSecond</c> 個、最多存 <c>burst</c> 個。鎖內只碰欄位。</summary>
internal sealed class RateGate
{
    private readonly object gate = new();
    private readonly double perSecond;
    private readonly double burst;
    private double tokens;
    private long lastTicks = long.MinValue / 2;

    internal RateGate(double perSecond, double burst)
    {
        this.perSecond = perSecond;
        this.burst = burst;
        tokens = burst;
    }

    internal bool TryTake(long nowTicks)
    {
        lock (gate)
        {
            if (lastTicks != long.MinValue / 2)
                tokens = Math.Min(burst, tokens + (nowTicks - lastTicks) / (double) TimeSpan.TicksPerSecond * perSecond);
            lastTicks = nowTicks;
            if (tokens < 1)
                return false;
            tokens -= 1;
            return true;
        }
    }
}

/// <summary>送出端最近幾則（已編碼）：重連時補送。鎖內只碰欄位。</summary>
internal sealed class OutgoingRing(int capacity)
{
    private readonly object gate = new();
    private readonly Queue<byte[]> items = new();

    internal void Add(byte[] encoded)
    {
        lock (gate)
        {
            items.Enqueue(encoded);
            while (items.Count > capacity)
                items.Dequeue();
        }
    }

    internal List<byte[]> Latest(int n)
    {
        lock (gate)
            return items.Skip(Math.Max(0, items.Count - n)).ToList();
    }
}

/// <summary>收過的訊息 Id（補送去重）。容量滿了忘掉最舊的。鎖內只碰欄位。</summary>
internal sealed class IdWindow(int capacity)
{
    private readonly object gate = new();
    private readonly HashSet<Guid> seen = [];
    private readonly Queue<Guid> order = new();

    /// <summary>沒見過回 true 並記下。</summary>
    internal bool Add(Guid id)
    {
        lock (gate)
        {
            if (!seen.Add(id))
                return false;
            order.Enqueue(id);
            while (order.Count > capacity)
                seen.Remove(order.Dequeue());
            return true;
        }
    }
}

/// <summary>請另一台送出的一則聊天。<see cref="TellWorld"/> 只在密語時有值。</summary>
internal sealed record RemoteSendRequest(int Id, string Channel, string Text, string TellName, uint TellWorld);

/// <summary>
/// 替另一台送聊天的白名單。🔴 只組這裡列的頻道指令；內容不可以斜線開頭，任何形式的 <c>/li</c> 都拒絕。
/// 命令名對過台服 TextCommand 表（英文指令、縮寫、中文別名、中文縮寫）。
/// </summary>
internal static class RemoteSendRules
{
    internal sealed record Channel(string Wire, ChatType Type, string Prefix, string[] Aliases);

    /// <summary>整句（含指令）UTF-8 上限；和 ChatBox.SendMessage 的檢查一致。</summary>
    internal const int MaxCommandBytes = 500;

    // 跨界通訊貝 1 與 2～8 的值不連續，不能用加法推。
    private static readonly ChatType[] CrossLinkshells =
    [
        ChatType.CrossLinkshell1, ChatType.CrossLinkshell2, ChatType.CrossLinkshell3, ChatType.CrossLinkshell4,
        ChatType.CrossLinkshell5, ChatType.CrossLinkshell6, ChatType.CrossLinkshell7, ChatType.CrossLinkshell8,
    ];

    internal static readonly Channel[] All = BuildChannels();

    private static Channel[] BuildChannels()
    {
        var list = new List<Channel>
        {
            new("say", ChatType.Say, "/s", ["/s", "/say", "/說話頻道", "/說"]),
            new("shout", ChatType.Shout, "/sh", ["/sh", "/shout", "/喊話頻道", "/喊"]),
            new("yell", ChatType.Yell, "/y", ["/y", "/yell", "/呼喊頻道", "/呼"]),
            new("party", ChatType.Party, "/p", ["/p", "/party", "/小隊頻道", "/隊"]),
            new("alliance", ChatType.Alliance, "/a", ["/a", "/alliance", "/團隊頻道", "/團"]),
            new("fc", ChatType.FreeCompany, "/fc", ["/fc", "/freecompany", "/公會頻道", "/公"]),
        };
        for (var i = 1; i <= 8; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            list.Add(new Channel("ls" + n, ChatType.Linkshell1 + (ushort) (i - 1), "/l" + n,
                ["/l" + n, "/linkshell" + n, "/通訊貝頻道" + n, "/訊" + n]));
        }

        for (var i = 1; i <= 8; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            list.Add(new Channel("cwls" + n, CrossLinkshells[i - 1], "/cwl" + n,
                ["/cwl" + n, "/cwlinkshell" + n, "/跨界貝頻道" + n, "/跨" + n]));
        }

        list.Add(new Channel("novice", ChatType.NoviceNetwork, "/b", ["/b", "/beginner", "/新人頻道", "/新"]));
        list.Add(new Channel("tell", ChatType.TellOutgoing, "/tell", ["/t", "/tell", "/悄悄話頻道", "/悄"]));
        list.Add(new Channel("reply", ChatType.TellOutgoing, "/r", ["/r", "/reply", "/回答", "/回"]));
        list.Add(new Channel("echo", ChatType.Echo, "/e", ["/e", "/echo", "/默語", "/默"]));
        return list.ToArray();
    }

    internal static Channel? Find(string wire)
    {
        foreach (var c in All)
        {
            if (c.Wire == wire)
                return c;
        }

        return null;
    }

    private static Channel? FindAlias(string token)
    {
        foreach (var c in All)
        {
            foreach (var alias in c.Aliases)
            {
                if (string.Equals(alias, token, StringComparison.OrdinalIgnoreCase))
                    return c;
            }
        }

        return null;
    }

    internal static bool IsPlausibleName(string name)
    {
        if (name.Length is 0 or > ChatWire.MaxNameChars || name.Trim().Length != name.Length)
            return false;
        foreach (var c in name)
        {
            if (char.IsControl(c) || c is '/' or '@')
                return false;
        }

        return true;
    }

    private static bool HasLiToken(string text)
    {
        foreach (var token in text.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith("/li", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>聊天內容本身（頻道指令之後那段）：不可有控制字元、不可含 /li、不可以斜線開頭。回 null＝可以。</summary>
    private static string? CheckChatText(string text)
    {
        foreach (var c in text)
        {
            if (char.IsControl(c))
                return "control";
        }

        if (HasLiToken(text))
            return "li";
        return text.StartsWith('/') ? "command" : null;
    }

    /// <summary>
    /// 這台自己要送出的一整行（網頁介面 /send 用；和替另一台送出同一套規則）。不以斜線開頭＝一般聊天，
    /// 以斜線開頭只認白名單頻道指令（後面可以沒有內容＝只切頻道）。回 null＝可以送；否則是原因代碼（同 <see cref="Compose"/>）。
    /// </summary>
    internal static string? CheckTypedLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0)
            return "empty";
        if (!trimmed.StartsWith('/'))
            return CheckChatText(trimmed);

        var space = trimmed.IndexOf(' ');
        var token = space < 0 ? trimmed : trimmed[..space];
        if (FindAlias(token) == null)
            return token.StartsWith("/li", StringComparison.OrdinalIgnoreCase) ? "li" : "command";
        var rest = space < 0 ? string.Empty : trimmed[(space + 1)..].Trim();
        return rest.Length == 0 ? null : CheckChatText(rest);
    }

    /// <summary>
    /// 替另一台送出前的最後一道檢查（在要送的那一台上跑）。回 null＝可以送，<paramref name="command"/> 是要交給遊戲的整句；
    /// 否則是原因代碼。<paramref name="tellWorldName"/> 由呼叫端用自己的 World 表查（查不到給空字串）。
    /// </summary>
    internal static string? Compose(string wire, string text, string tellName, string tellWorldName, out string command)
    {
        command = string.Empty;
        var channel = Find(wire);
        if (channel == null)
            return "channel";
        text = text.Trim();
        if (text.Length == 0)
            return "empty";
        if (CheckChatText(text) is { } why)
            return why;

        if (channel.Wire == "tell")
        {
            if (!IsPlausibleName(tellName) || tellWorldName.Length == 0)
                return "no-target";
            command = $"/tell {tellName}@{tellWorldName} {text}";
        }
        else
        {
            command = $"{channel.Prefix} {text}";
        }

        if (Encoding.UTF8.GetByteCount(command) > MaxCommandBytes)
        {
            command = string.Empty;
            return "too-long";
        }

        return null;
    }

    /// <summary>
    /// 這台輸入框的內容 → 要請另一台送的請求。不以斜線開頭＝送到選好的頻道；以斜線開頭只認白名單頻道指令
    /// （<c>/t 名字@世界 內容</c> 指定密語對象）。回 null＝成功；否則是原因代碼（和 <see cref="Compose"/> 同一套）。
    /// </summary>
    internal static string? ParseInput(string input, string pickedWire, string pickedTellName, uint pickedTellWorld,
                                       Func<string, uint> worldByName, int id, out RemoteSendRequest request)
    {
        request = new RemoteSendRequest(id, string.Empty, string.Empty, string.Empty, 0);
        var trimmed = input.Trim();
        if (trimmed.Length == 0)
            return "empty";

        string wire;
        string text;
        var tellName = string.Empty;
        uint tellWorld = 0;
        if (trimmed.StartsWith('/'))
        {
            var space = trimmed.IndexOf(' ');
            var token = space < 0 ? trimmed : trimmed[..space];
            var rest = space < 0 ? string.Empty : trimmed[(space + 1)..].Trim();
            var channel = FindAlias(token);
            if (channel == null)
                return token.StartsWith("/li", StringComparison.OrdinalIgnoreCase) ? "li" : "command";
            wire = channel.Wire;
            text = rest;
            if (wire == "tell")
            {
                var at = rest.IndexOf('@');
                if (at <= 0)
                    return "no-target";
                tellName = rest[..at].Trim();
                var afterAt = rest[(at + 1)..];
                var worldEnd = afterAt.IndexOf(' ');
                var worldName = worldEnd < 0 ? afterAt : afterAt[..worldEnd];
                text = worldEnd < 0 ? string.Empty : afterAt[(worldEnd + 1)..];
                tellWorld = worldByName(worldName.Trim());
                if (tellWorld == 0)
                    return "no-target";
            }
        }
        else
        {
            wire = pickedWire;
            text = trimmed;
            if (wire == "tell")
            {
                tellName = pickedTellName;
                tellWorld = pickedTellWorld;
            }
        }

        var why = Compose(wire, text, tellName, tellWorld != 0 ? "?" : string.Empty, out _);
        if (why != null)
            return why;
        request = new RemoteSendRequest(id, wire, text.Trim(), tellName, tellWorld);
        return null;
    }
}

/// <summary>替另一台送出的佇列：容量固定、兩則之間至少隔 <c>interval</c>。鎖內只碰欄位。</summary>
internal sealed class SendQueue<T>(int capacity, TimeSpan interval)
{
    private readonly object gate = new();
    private readonly Queue<T> items = new();
    private long nextTicks = long.MinValue / 2;

    internal bool TryEnqueue(T item)
    {
        lock (gate)
        {
            if (items.Count >= capacity)
                return false;
            items.Enqueue(item);
            return true;
        }
    }

    internal bool TryDequeue(long nowTicks, out T item)
    {
        lock (gate)
        {
            item = default!;
            if (items.Count == 0 || nowTicks < nextTicks)
                return false;
            item = items.Dequeue();
            nextTicks = nowTicks + interval.Ticks;
            return true;
        }
    }

    internal List<T> Drain()
    {
        lock (gate)
        {
            var all = items.ToList();
            items.Clear();
            return all;
        }
    }
}

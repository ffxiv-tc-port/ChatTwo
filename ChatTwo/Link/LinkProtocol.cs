using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChatTwo.Link;

// 本檔契約：不引用 Dalamud（離線測試用 loopback 真 socket 直接編它）。
// 線上格式：4 位元組大端長度＋內容。認證前內容是 JSON；認證後是 AES-256-GCM（16 位元組標籤＋密文），
// nonce 與附加資料綁「方向＋這個方向的序號」，序號只能 +1（重放、重排、截斷都解不開而斷線）。
// JSON 只認明確的欄位與型別，不做多型反序列化；任何不認得的東西一律斷線。

internal sealed class LinkProtocolException(string code) : Exception(code)
{
    internal string Code { get; } = code;
}

internal static class LinkFrames
{
    /// <summary>握手階段帶的協定版本；兩邊不同就拒絕並把雙方版本講出來。2＝配對加了承諾步驟（pair 只送承諾、pair-reveal 才揭露）。</summary>
    internal const int ProtocolVersion = 2;

    internal const int MaxPreAuthFrame = 64 * 1024;

    /// <summary>單則上限。聊天分批送，所以總量不受這個限制。</summary>
    internal const int MaxFrame = 1024 * 1024;

    internal static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxFrame)
            throw new LinkProtocolException("too-large");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>讀一則。超過 <paramref name="max"/> 立刻擲（不讀內容）；讀到一半斷線擲 <c>truncated</c>。</summary>
    internal static async Task<byte[]> ReadAsync(Stream stream, int max, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var header = new byte[4];
            await ReadExactAsync(stream, header, cts.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length < 0 || length > max)
                throw new LinkProtocolException("too-large");
            var payload = new byte[length];
            await ReadExactAsync(stream, payload, cts.Token).ConfigureAwait(false);
            return payload;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LinkProtocolException("timeout");
        }
    }

    /// <summary>認證前的一則：讀一個訊框（上限 <see cref="MaxPreAuthFrame"/>）並拆成訊息。</summary>
    internal static async Task<LinkMessage> ReadPlainAsync(Stream stream, TimeSpan timeout, CancellationToken ct)
        => LinkMessage.Parse(await ReadAsync(stream, MaxPreAuthFrame, timeout, ct).ConfigureAwait(false));

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read <= 0)
                throw new LinkProtocolException(offset == 0 && buffer.Length == 4 ? "closed" : "truncated");
            offset += read;
        }
    }
}

internal static class LinkCrypto
{
    internal const int KeyBytes = 32;
    internal const int NonceBytes = 16;
    private static readonly byte[] KeyInfo = Encoding.ASCII.GetBytes("chattwo-pc-link-v1");

    internal static byte[] Random(int count) => RandomNumberGenerator.GetBytes(count);

    internal static byte[] Mac(byte[] key, string label, params byte[][] parts)
    {
        using var hmac = new HMACSHA256(key);
        var labelBytes = Encoding.ASCII.GetBytes(label);
        hmac.TransformBlock(labelBytes, 0, labelBytes.Length, null, 0);
        foreach (var part in parts)
            hmac.TransformBlock(part, 0, part.Length, null, 0);
        hmac.TransformFinalBlock([], 0, 0);
        return hmac.Hash!;
    }

    internal static bool Equal(byte[]? a, byte[]? b)
        => a != null && b != null && a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);

    /// <summary>
    /// 配對時兩邊畫面上對照的 6 位數（綁兩邊的公開金鑰與亂數）。它擋得住中間人，前提是連線端先送了
    /// <see cref="PairingCommit"/>：中間人得在看到連線端的值之前就定下自己的值，兩邊代碼相同的機率只剩約百萬分之一。
    /// </summary>
    internal static string PairingCode(byte[] clientPublic, byte[] hostPublic, byte[] clientNonce, byte[] hostNonce)
        => PairingCodeValue(clientPublic, hostPublic, clientNonce, hostNonce, 1_000_000u)
            .ToString("D6", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>代碼的數值（<paramref name="modulus"/> 只在測試裡改小，用來量中間人碰中的機率）。</summary>
    internal static uint PairingCodeValue(byte[] clientPublic, byte[] hostPublic, byte[] clientNonce, byte[] hostNonce, uint modulus)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.ASCII.GetBytes("c2-pair-code"));
        sha.AppendData(clientPublic);
        sha.AppendData(hostPublic);
        sha.AppendData(clientNonce);
        sha.AppendData(hostNonce);
        var hash = sha.GetHashAndReset();
        return BinaryPrimitives.ReadUInt32BigEndian(hash) % modulus;
    }

    /// <summary>連線端配對時第一則送的承諾：SHA-256("c2link-commit" ‖ 公開金鑰 ‖ 亂數)。亂數長度固定在最後，串接不會有歧義。</summary>
    internal static byte[] PairingCommit(byte[] clientPublic, byte[] clientNonce)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.ASCII.GetBytes("c2link-commit"));
        sha.AppendData(clientPublic);
        sha.AppendData(clientNonce);
        return sha.GetHashAndReset();
    }

    /// <summary>主機驗揭露：和先前的承諾不符＝中止配對。</summary>
    internal static bool CommitMatches(byte[] commit, byte[] clientPublic, byte[] clientNonce)
        => Equal(commit, PairingCommit(clientPublic, clientNonce));

    /// <summary>ECDH（P-256）共享祕密＋HKDF 導出長期金鑰；金鑰本身從來不上線。</summary>
    internal static byte[] DerivePairingKey(ECDiffieHellman mine, byte[] peerPublic, byte[] clientNonce, byte[] hostNonce)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerPublic, out _);
        var shared = mine.DeriveRawSecretAgreement(peer.PublicKey);
        try
        {
            var salt = new byte[clientNonce.Length + hostNonce.Length];
            clientNonce.CopyTo(salt, 0);
            hostNonce.CopyTo(salt, clientNonce.Length);
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, KeyBytes, salt, KeyInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    internal static ECDiffieHellman NewEphemeral() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
}

/// <summary>一則已解開的訊息。</summary>
internal sealed class LinkMessage
{
    private static readonly HashSet<string> KnownTypes = new(StringComparer.Ordinal)
    {
        "hello", "pair", "pair-reveal", "challenge", "auth", "reject", "pair-wait", "pair-ok", "pair-denied",
        "welcome", "ping", "state", "chat", "send-req", "send-result",
    };

    public required string Type;
    public required JsonElement Root;

    internal bool Has(string name) => Root.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    internal static LinkMessage Parse(byte[] json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (Exception)
        {
            throw new LinkProtocolException("bad-json");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("t", out var t) || !LinkJson.TryString(t, out var type) || !KnownTypes.Contains(type))
                throw new LinkProtocolException("bad-type");
            return new LinkMessage { Type = type, Root = root.Clone() };
        }
    }

    internal string Str(string name, int maxLength = 256)
    {
        if (!Root.TryGetProperty(name, out var v) || !LinkJson.TryString(v, out var s) || s.Length > maxLength)
            throw new LinkProtocolException("bad-field");
        return s;
    }

    internal long I64(string name) => Integer(name, long.MinValue, long.MaxValue);

    internal int I32(string name) => (int) Integer(name, int.MinValue, int.MaxValue);

    private long Integer(string name, long min, long max)
    {
        if (!Root.TryGetProperty(name, out var v) || !LinkJson.TryInteger(v, min, max, out var n))
            throw new LinkProtocolException("bad-field");
        return n;
    }

    internal bool Bool(string name)
    {
        if (!Root.TryGetProperty(name, out var v) || v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new LinkProtocolException("bad-field");
        return v.GetBoolean();
    }

    internal byte[] Bytes(string name, int minLength, int maxLength)
    {
        var s = Str(name, ((maxLength + 2) / 3 * 4) + 4);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(s);
        }
        catch (FormatException)
        {
            throw new LinkProtocolException("bad-field");
        }

        if (bytes.Length < minLength || bytes.Length > maxLength)
            throw new LinkProtocolException("bad-field");
        return bytes;
    }

    internal JsonElement Array(string name, int maxLength)
    {
        if (!Root.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > maxLength)
            throw new LinkProtocolException("bad-field");
        return v;
    }
}

internal static class LinkJson
{
    /// <summary>對方給的整數。型別不是數字也回 false（<c>JsonElement.TryGetInt64</c> 遇到那種情況會擲）。</summary>
    internal static bool TryInteger(JsonElement e, long min, long max, out long value)
    {
        value = 0;
        return e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out value) && value >= min && value <= max;
    }

    /// <summary>對方給的字串。型別不對、或跳脫解不成合法文字（<c>GetString</c> 會擲）都回 false。</summary>
    internal static bool TryString(JsonElement e, out string value)
    {
        value = string.Empty;
        if (e.ValueKind != JsonValueKind.String)
            return false;
        try
        {
            value = e.GetString()!;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal static byte[] Build(string type, Action<Utf8JsonWriter>? body = null)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", type);
            body?.Invoke(writer);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>
/// 認證後的一條連線：送與收各自帶序號，內容用 AES-256-GCM 加密並認證。
/// 送出端另有一道鎖保證同時只有一個寫入者；收只在讀迴圈上做。兩個方向各用一個 <see cref="AesGcm"/>（它不保證執行緒安全）。
/// </summary>
internal sealed class LinkSession : IDisposable
{
    private const byte HostToClient = (byte) 'H';
    private const byte ClientToHost = (byte) 'C';
    private const int TagBytes = 16;
    private const int GcmNonceBytes = 12;

    private readonly Stream stream;
    private readonly AesGcm sealer;
    private readonly AesGcm opener;
    private readonly byte sendDirection;
    private readonly byte receiveDirection;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private long sendSeq;
    private long receiveSeq;

    /// <summary><paramref name="sessionKey"/> 用完即清零。</summary>
    internal LinkSession(Stream stream, byte[] sessionKey, bool isHost)
    {
        this.stream = stream;
        sealer = new AesGcm(sessionKey, TagBytes);
        opener = new AesGcm(sessionKey, TagBytes);
        CryptographicOperations.ZeroMemory(sessionKey);
        sendDirection = isHost ? HostToClient : ClientToHost;
        receiveDirection = isHost ? ClientToHost : HostToClient;
    }

    internal static byte[] SessionKey(byte[] longTermKey, byte[] clientNonce, byte[] hostNonce)
        => LinkCrypto.Mac(longTermKey, "session", clientNonce, hostNonce);

    private static byte[] Nonce(byte direction, long seq)
    {
        var nonce = new byte[GcmNonceBytes];
        nonce[0] = direction;
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), seq);
        return nonce;
    }

    internal async Task SendAsync(byte[] json, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var nonce = Nonce(sendDirection, ++sendSeq);
            var payload = new byte[TagBytes + json.Length];
            sealer.Encrypt(nonce, json, payload.AsSpan(TagBytes), payload.AsSpan(0, TagBytes), nonce);
            await LinkFrames.WriteAsync(stream, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    internal async Task<LinkMessage> ReceiveAsync(TimeSpan timeout, CancellationToken ct)
    {
        var payload = await LinkFrames.ReadAsync(stream, LinkFrames.MaxFrame, timeout, ct).ConfigureAwait(false);
        return Open(payload);
    }

    /// <summary>解密並拆出訊息。解不開一律擲：呼叫端斷線。</summary>
    internal LinkMessage Open(byte[] payload)
    {
        if (payload.Length <= TagBytes)
            throw new LinkProtocolException("bad-mac");
        var nonce = Nonce(receiveDirection, receiveSeq + 1);
        var json = new byte[payload.Length - TagBytes];
        try
        {
            opener.Decrypt(nonce, payload.AsSpan(TagBytes), payload.AsSpan(0, TagBytes), json, nonce);
        }
        catch (CryptographicException)
        {
            throw new LinkProtocolException("bad-mac");
        }

        receiveSeq++;
        return LinkMessage.Parse(json);
    }

    public void Dispose()
    {
        stream.Dispose();
        sealer.Dispose();
        opener.Dispose();
    }
}

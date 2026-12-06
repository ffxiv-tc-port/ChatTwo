using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ChatTwo.Link;

// 本檔契約：不引用 Dalamud。socket I/O 全是執行緒池上的 async＋CancellationToken，不自建執行緒、沒有 async void；
// 每個背景 Task 整段 try/catch。碰遊戲的事一律交給端點（ILinkEndpoint）自己排回 framework 執行緒。
// 金鑰與位址不進任何 log 字串。主機與連線端連上之後完全對等：兩邊都用同一個 LinkConnection、同一套訊息。

internal interface ILinkEndpoint
{
    /// <summary>診斷輸出（Information）。任何執行緒都會呼叫。</summary>
    void Log(string message);

    /// <summary>配對過的金鑰；沒有就回 null。任何執行緒。</summary>
    (string KeyId, byte[] Key)? PairedKey();

    /// <summary>存下新配對的金鑰（取代舊的）。任何執行緒。</summary>
    void SavePairedKey(string keyId, byte[] key);

    /// <summary>撤銷時清掉金鑰。任何執行緒。</summary>
    void ClearPairedKey();

    /// <summary>認證完成、連線開始收發。可以在這裡 <see cref="LinkConnection.Post"/> 開場的訊息。執行緒池。</summary>
    void Connected(LinkConnection connection);

    void Disconnected(LinkConnection connection);

    /// <summary>讀迴圈收到的應用層訊息。回 false＝不認得（斷線）。執行緒池；不可阻塞。</summary>
    bool Handle(LinkConnection connection, LinkMessage message);
}

internal static class LinkTiming
{
    internal static TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    internal static TimeSpan PairingWait = TimeSpan.FromSeconds(120);
    internal static TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);
    internal static TimeSpan Heartbeat = TimeSpan.FromSeconds(15);
    internal static TimeSpan RetryMin = TimeSpan.FromSeconds(10);
    internal static TimeSpan RetryMax = TimeSpan.FromMinutes(5);
    internal static TimeSpan DisposeWait = TimeSpan.FromSeconds(2);
}

internal static class LinkAddress
{
    internal const int MaxIdLength = 48;

    /// <summary>
    /// 只收私有位址：RFC1918（10/8、172.16/12、192.168/16）與本機迴路（127/8、::1）。
    /// IPv4 對應的 IPv6 位址先還原再判。
    /// </summary>
    internal static bool IsPrivateAddress(IPAddress? address)
    {
        if (address == null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return true;
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = address.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>解析「IPv4[:埠]」。不接受主機名稱：插件不做名稱解析。</summary>
    internal static bool TryParseEndpoint(string? text, int defaultPort, out IPEndPoint endpoint)
    {
        endpoint = null!;
        var s = text?.Trim() ?? string.Empty;
        if (s.Length == 0)
            return false;
        var port = defaultPort;
        var colon = s.LastIndexOf(':');
        if (colon > 0)
        {
            if (!int.TryParse(s[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535)
                return false;
            s = s[..colon];
        }

        if (!IPAddress.TryParse(s, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        endpoint = new IPEndPoint(address, port);
        return true;
    }

    /// <summary>主機只綁的位址：空字串＝所有網卡（<paramref name="address"/> 為 null）；否則要是私有 IPv4。</summary>
    internal static bool TryParseBindAddress(string? text, out IPAddress? address)
    {
        address = null;
        var s = text?.Trim() ?? string.Empty;
        if (s.Length == 0)
            return true;
        if (!IPAddress.TryParse(s, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork || !IsPrivateAddress(parsed))
            return false;
        address = parsed;
        return true;
    }

    internal static bool IsSafeId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
            return false;
        foreach (var c in id)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-' or '_'))
                return false;
        }

        return true;
    }

    /// <summary>對方給的短代碼（拒絕原因等）：只留英數與 -_:，最多 32 字。</summary>
    internal static string CleanCode(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return string.Empty;
        var sb = new StringBuilder(Math.Min(s.Length, 32));
        foreach (var c in s)
        {
            if (sb.Length >= 32)
                break;
            if (c is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-' or '_' or ':')
                sb.Append(c);
        }

        return sb.ToString();
    }
}

/// <summary>認證後的一條連線：一個讀迴圈、一個寫迴圈。兩邊都會在閒置時送心跳。</summary>
internal sealed class LinkConnection : IDisposable
{
    private readonly LinkSession session;
    private readonly TcpClient client;
    private readonly ILinkEndpoint endpoint;
    private readonly CancellationTokenSource cts;
    private readonly ConcurrentQueue<byte[]> outgoing = new();
    private readonly SemaphoreSlim wake = new(0);
    private long lastSentTicks = DateTime.UtcNow.Ticks;
    private int queued;
    private int disposed;

    /// <summary>寫迴圈跟不上時最多排這麼多則；再多就丟（呼叫端看 <see cref="Post"/> 的回傳值計數）。</summary>
    internal const int MaxQueued = 512;

    internal LinkConnection(LinkSession session, TcpClient client, ILinkEndpoint endpoint, CancellationToken outer)
    {
        this.session = session;
        this.client = client;
        this.endpoint = endpoint;
        cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
    }

    internal bool IsOpen => Volatile.Read(ref disposed) == 0 && !cts.IsCancellationRequested;

    internal string CloseReason { get; private set; } = string.Empty;

    /// <summary>排一則出去（依序送）。任何執行緒。回 false＝沒排進去（已關或佇列滿）。</summary>
    internal bool Post(byte[] json)
    {
        if (!IsOpen)
            return false;
        if (Interlocked.Increment(ref queued) > MaxQueued)
        {
            Interlocked.Decrement(ref queued);
            return false;
        }

        outgoing.Enqueue(json);
        try
        {
            wake.Release();
        }
        catch (ObjectDisposedException)
        {
            // 已收掉。
        }

        return true;
    }

    internal async Task RunAsync()
    {
        var reader = ReadLoop();
        var writer = WriteLoop();
        await Task.WhenAny(reader, writer).ConfigureAwait(false);
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已經被 Dispose 收掉了。
        }

        try
        {
            await Task.WhenAll(reader, writer).ConfigureAwait(false);
        }
        catch
        {
            // 兩個迴圈各自記了原因。
        }

        Dispose();
    }

    private async Task ReadLoop()
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var message = await session.ReceiveAsync(LinkTiming.IdleTimeout, cts.Token).ConfigureAwait(false);
                if (message.Type is "ping" or "welcome")
                    continue;
                if (!endpoint.Handle(this, message))
                    throw new LinkProtocolException("unexpected-" + message.Type);
            }
        }
        catch (LinkProtocolException e)
        {
            CloseReason = e.Code;
        }
        catch (OperationCanceledException)
        {
            CloseReason = CloseReason.Length > 0 ? CloseReason : "closed";
        }
        catch (Exception e)
        {
            CloseReason = e.GetType().Name;
        }
    }

    private async Task WriteLoop()
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await wake.WaitAsync(TimeSpan.FromSeconds(1), cts.Token).ConfigureAwait(false);
                while (outgoing.TryDequeue(out var json))
                {
                    Interlocked.Decrement(ref queued);
                    await Send(json).ConfigureAwait(false);
                }

                if (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastSentTicks) > LinkTiming.Heartbeat.Ticks)
                    await Send(LinkJson.Build("ping")).ConfigureAwait(false);
            }
        }
        catch (LinkProtocolException e)
        {
            CloseReason = e.Code;
        }
        catch (OperationCanceledException)
        {
            // 讀迴圈或 Dispose 收的。
        }
        catch (Exception e)
        {
            CloseReason = CloseReason.Length > 0 ? CloseReason : e.GetType().Name;
        }
    }

    private async Task Send(byte[] json)
    {
        await session.SendAsync(json, cts.Token).ConfigureAwait(false);
        Interlocked.Exchange(ref lastSentTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>先送完已排的再開始讀寫（給開場訊息用，不必等寫迴圈醒來）。</summary>
    internal Task SendWelcome() => session.SendAsync(LinkJson.Build("welcome"), cts.Token);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已收。
        }

        session.Dispose();
        try
        {
            client.Dispose();
        }
        catch
        {
            // 關閉時的例外沒有後續動作可做。
        }
    }
}

/// <summary>配對請求：主機畫面顯示位址與代碼，等使用者按允許／拒絕。</summary>
internal sealed record PairingRequest(string Address, string Code, DateTime ExpiresUtc);

/// <summary>連線失敗時對使用者有意義的原因代碼（畫面與 log 共用）。</summary>
internal static class LinkReasons
{
    internal const string Version = "version";
    internal const string UnknownKey = "unknown-key";
    internal const string BadProof = "bad-proof";
    internal const string BadHostProof = "bad-host-proof";
    internal const string NotPrivate = "not-private";
    internal const string PairDenied = "pair-denied";
    internal const string PairMac = "pair-mac";
    internal const string PairCommit = "pair-commit";
    internal const string Busy = "busy";
    internal const string NoResponse = "no-response";
}

/// <summary>
/// 監聽的那一台：只收私有位址、同時最多一個已認證的連線（新的取代舊的）、認證前的握手最多 4 條。
/// 🔴 只在使用者打開時 listen。
/// </summary>
internal sealed class LinkHost : IDisposable
{
    private const int MaxHandshakes = 4;

    private readonly ILinkEndpoint endpoint;
    private readonly Func<IPAddress?, bool> isAllowed;
    private readonly CancellationTokenSource cts = new();
    private readonly ConcurrentDictionary<Task, byte> tasks = new();
    private readonly object gate = new();
    private TcpListener? listener;
    private LinkConnection? current;
    private TaskCompletionSource<bool>? pendingDecision;
    private PairingRequest? pending;
    private int handshakes;
    private int disposed;

    /// <param name="isAllowed">連進來的位址判斷式；正式環境是 <see cref="LinkAddress.IsPrivateAddress"/>，測試可換。</param>
    internal LinkHost(ILinkEndpoint endpoint, Func<IPAddress?, bool>? isAllowed = null)
    {
        this.endpoint = endpoint;
        this.isAllowed = isAllowed ?? LinkAddress.IsPrivateAddress;
    }

    internal int Port { get; private set; }
    internal PairingRequest? PendingPairing => pending;

    /// <summary>最近一次拒絕別人的原因代碼（畫面用）；連上後清空。</summary>
    internal string LastRefusal { get; private set; } = string.Empty;

    internal bool IsConnected
    {
        get
        {
            lock (gate)
            {
                return current is { IsOpen: true };
            }
        }
    }

    /// <summary>開始 listen（<paramref name="bind"/> 為 null＝所有網卡）。埠被占用等錯誤照常擲（呼叫端轉成畫面上的狀態）。</summary>
    internal void Start(int port, IPAddress? bind = null)
    {
        var l = new TcpListener(bind ?? IPAddress.Any, port);
        l.Start(4);
        listener = l;
        Port = ((IPEndPoint) l.LocalEndpoint).Port;
        Track(AcceptLoop(l));
        endpoint.Log($"開始等另一台連線，埠 {Port}。");
    }

    private void Track(Task task)
    {
        tasks[task] = 0;
        task.ContinueWith(t => tasks.TryRemove(t, out _), TaskScheduler.Default);
    }

    private async Task AcceptLoop(TcpListener l)
    {
        var failures = 0;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient socket;
                try
                {
                    socket = await l.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    failures = 0;
                }
                catch (SocketException e)
                {
                    // One failed accept (e.g. a connection reset before it was taken) must not end
                    // hosting; the pause keeps a listener that fails every time from spinning.
                    if (++failures == 1 || failures % 60 == 0)
                        endpoint.Log($"接受連線失敗（第 {failures} 次）：{e.SocketErrorCode}，繼續等待。");
                    await Task.Delay(1000, cts.Token).ConfigureAwait(false);
                    continue;
                }

                var remote = (socket.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (!isAllowed(remote))
                {
                    LastRefusal = LinkReasons.NotPrivate;
                    endpoint.Log("拒絕一條連線：來源不是私有位址。");
                    socket.Dispose();
                    continue;
                }

                if (Interlocked.Increment(ref handshakes) > MaxHandshakes)
                {
                    Interlocked.Decrement(ref handshakes);
                    socket.Dispose();
                    continue;
                }

                Track(HandleIncoming(socket, remote!.ToString()));
            }
        }
        catch (OperationCanceledException)
        {
            // 停止 listen。
        }
        catch (ObjectDisposedException)
        {
            // 停止 listen。
        }
        catch (Exception e)
        {
            endpoint.Log($"等待連線中斷：{e.GetType().Name}。");
        }
    }

    private async Task HandleIncoming(TcpClient socket, string address)
    {
        var handedOver = false;
        var counted = true;
        try
        {
            socket.NoDelay = true;
            var stream = socket.GetStream();
            var first = await LinkFrames.ReadPlainAsync(stream, LinkTiming.HandshakeTimeout, cts.Token).ConfigureAwait(false);
            if (first.Type is not ("pair" or "hello"))
                return;

            var theirVersion = first.Has("v") ? first.I32("v") : 0;
            if (theirVersion != LinkFrames.ProtocolVersion)
            {
                LastRefusal = $"{LinkReasons.Version}:{theirVersion}";
                endpoint.Log($"拒絕連線：另一台的協定版本是 {theirVersion}，這台是 {LinkFrames.ProtocolVersion}；請兩台都更新到同一版。");
                await Reject(stream, LinkReasons.Version).ConfigureAwait(false);
                return;
            }

            if (first.Type == "pair")
            {
                await HandlePairing(stream, first, address).ConfigureAwait(false);
                return;
            }

            var keyId = first.Str("keyId", LinkAddress.MaxIdLength);
            var clientNonce = first.Bytes("cn", LinkCrypto.NonceBytes, LinkCrypto.NonceBytes);
            var paired = endpoint.PairedKey();
            if (paired is not { } pk || !string.Equals(pk.KeyId, keyId, StringComparison.Ordinal))
            {
                LastRefusal = LinkReasons.UnknownKey;
                endpoint.Log("認證失敗：另一台用的金鑰代號不是目前配對的那一個（可能已撤銷）。");
                await Reject(stream, LinkReasons.UnknownKey).ConfigureAwait(false);
                return;
            }

            var hostNonce = LinkCrypto.Random(LinkCrypto.NonceBytes);
            var hostProof = LinkCrypto.Mac(pk.Key, "host-proof", clientNonce, hostNonce);
            await SendPlain(stream, LinkJson.Build("challenge", w =>
            {
                w.WriteBase64String("hn", hostNonce);
                w.WriteBase64String("hp", hostProof);
            })).ConfigureAwait(false);

            var auth = await LinkFrames.ReadPlainAsync(stream, LinkTiming.HandshakeTimeout, cts.Token).ConfigureAwait(false);
            if (auth.Type != "auth"
                || !LinkCrypto.Equal(auth.Bytes("cp", 32, 32), LinkCrypto.Mac(pk.Key, "client-proof", clientNonce, hostNonce)))
            {
                LastRefusal = LinkReasons.BadProof;
                endpoint.Log("認證失敗：另一台的證明不符。");
                await Reject(stream, LinkReasons.BadProof).ConfigureAwait(false);
                return;
            }

            var session = new LinkSession(stream, LinkSession.SessionKey(pk.Key, clientNonce, hostNonce), true);
            var connection = new LinkConnection(session, socket, endpoint, cts.Token);
            var replaced = SwapCurrent(connection);
            replaced?.Dispose();
            handedOver = true;
            Interlocked.Decrement(ref handshakes);
            counted = false;
            LastRefusal = string.Empty;
            try
            {
                await connection.SendWelcome().ConfigureAwait(false);
            }
            catch
            {
                // Never ran: take it back out of `current` and close its socket here, since the
                // finally below no longer owns the socket once it was handed over.
                lock (gate)
                {
                    if (current == connection)
                        current = null;
                }

                connection.Dispose();
                throw;
            }

            endpoint.Log($"另一台已連上{(replaced != null ? "（取代先前那條連線）" : string.Empty)}。");
            endpoint.Connected(connection);

            await connection.RunAsync().ConfigureAwait(false);
            lock (gate)
            {
                if (current == connection)
                    current = null;
            }

            endpoint.Log($"另一台斷線（{connection.CloseReason}）。");
            endpoint.Disconnected(connection);
        }
        catch (LinkProtocolException e)
        {
            endpoint.Log($"握手失敗（{e.Code}）。");
        }
        catch (OperationCanceledException)
        {
            // 主機收掉了。
        }
        catch (Exception e)
        {
            endpoint.Log($"連線處理失敗（{e.GetType().Name}）。");
        }
        finally
        {
            if (counted)
                Interlocked.Decrement(ref handshakes);
            if (!handedOver)
                socket.Dispose();
        }
    }

    /// <summary>
    /// 配對：連線端先只送承諾 → 主機回自己的公開金鑰與亂數 → 連線端才揭露 → 主機驗承諾，不符就中止。
    /// 代碼要等揭露驗過才算、才顯示：中間人在定下自己的值之前看不到任何一邊的完整輸入。
    /// </summary>
    private async Task HandlePairing(Stream stream, LinkMessage first, string address)
    {
        var commit = first.Bytes("c", 32, 32);
        TaskCompletionSource<bool>? decision = null;
        lock (gate)
        {
            if (pendingDecision == null)
                decision = pendingDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        if (decision == null)
        {
            await Reject(stream, LinkReasons.Busy).ConfigureAwait(false);
            return;
        }

        using var ecdh = LinkCrypto.NewEphemeral();
        try
        {
            var hostPublic = ecdh.ExportSubjectPublicKeyInfo();
            var hostNonce = LinkCrypto.Random(LinkCrypto.NonceBytes);
            await SendPlain(stream, LinkJson.Build("pair-wait", w =>
            {
                w.WriteBase64String("pub", hostPublic);
                w.WriteBase64String("hn", hostNonce);
            })).ConfigureAwait(false);

            var reveal = await LinkFrames.ReadPlainAsync(stream, LinkTiming.HandshakeTimeout, cts.Token).ConfigureAwait(false);
            if (reveal.Type != "pair-reveal")
                throw new LinkProtocolException("no-reveal");
            var clientPublic = reveal.Bytes("pub", 32, 256);
            var clientNonce = reveal.Bytes("cn", LinkCrypto.NonceBytes, LinkCrypto.NonceBytes);
            if (!LinkCrypto.CommitMatches(commit, clientPublic, clientNonce))
            {
                LastRefusal = LinkReasons.PairCommit;
                endpoint.Log("配對中止：另一台揭露的值和先前的承諾不符（可能有人在中間）。");
                await Reject(stream, LinkReasons.PairCommit).ConfigureAwait(false);
                return;
            }

            byte[] key;
            try
            {
                key = LinkCrypto.DerivePairingKey(ecdh, clientPublic, clientNonce, hostNonce);
            }
            catch (CryptographicException)
            {
                throw new LinkProtocolException("bad-key");
            }

            var code = LinkCrypto.PairingCode(clientPublic, hostPublic, clientNonce, hostNonce);
            lock (gate)
            {
                pending = new PairingRequest(address, code, DateTime.UtcNow + LinkTiming.PairingWait);
            }

            endpoint.Log("另一台要求配對，等這台按允許或拒絕。");

            bool allowed;
            try
            {
                allowed = await decision.Task.WaitAsync(LinkTiming.PairingWait, cts.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                allowed = false;
            }

            if (!allowed)
            {
                CryptographicOperations.ZeroMemory(key);
                await SendPlain(stream, LinkJson.Build("pair-denied")).ConfigureAwait(false);
                endpoint.Log("沒有允許另一台的配對（按了拒絕或逾時）。");
                return;
            }

            // Nothing is read while the user decides, so a client that gave up meanwhile is only
            // noticed here; allowing it anyway would void the existing pairing for nothing.
            if (PeerHasLeft(stream))
            {
                CryptographicOperations.ZeroMemory(key);
                endpoint.Log("另一台在等待允許時已經離開，這次配對取消（原本的配對保留）。");
                return;
            }

            // Saved before pair-ok is sent: the client reconnects with the new key right away. The old
            // pairing is only dropped once pair-ok went out, and restored if sending it failed.
            var previous = endpoint.PairedKey();
            var keyId = Convert.ToHexString(LinkCrypto.Random(8)).ToLowerInvariant();
            endpoint.SavePairedKey(keyId, key);
            var mac = LinkCrypto.Mac(key, "pair-ok", Encoding.ASCII.GetBytes(keyId), clientNonce, hostNonce);
            CryptographicOperations.ZeroMemory(key);
            try
            {
                await SendPlain(stream, LinkJson.Build("pair-ok", w =>
                {
                    w.WriteString("keyId", keyId);
                    w.WriteBase64String("mac", mac);
                })).ConfigureAwait(false);
            }
            catch
            {
                if (previous is { } old)
                    endpoint.SavePairedKey(old.KeyId, old.Key);
                else
                    endpoint.ClearPairedKey();
                endpoint.Log("送不出配對確認，這次配對取消（原本的配對保留）。");
                throw;
            }

            SwapCurrent(null)?.Dispose();
            endpoint.Log("已和另一台配對完成（舊的配對同時作廢）。");
        }
        finally
        {
            lock (gate)
            {
                pending = null;
                pendingDecision = null;
            }
        }
    }

    // FIN received and nothing left to read＝the other side closed. Any error counts as gone too.
    private static bool PeerHasLeft(Stream stream)
    {
        if (stream is not NetworkStream ns)
            return false;

        try
        {
            return ns.Socket.Poll(0, SelectMode.SelectRead) && ns.Socket.Available == 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>按「允許」或「拒絕」。任何執行緒。</summary>
    internal void ResolvePairing(bool allow)
    {
        TaskCompletionSource<bool>? decision;
        lock (gate)
        {
            decision = pendingDecision;
        }

        decision?.TrySetResult(allow);
    }

    /// <summary>撤銷配對：清掉金鑰並斷開目前連線；對方下次連線會被拒。</summary>
    internal void Revoke()
    {
        endpoint.ClearPairedKey();
        SwapCurrent(null)?.Dispose();
        endpoint.Log("已撤銷配對並斷開連線。");
    }

    /// <summary>換上 <paramref name="next"/>，回傳換下來的那條（呼叫端在鎖外收掉它）。</summary>
    private LinkConnection? SwapCurrent(LinkConnection? next)
    {
        lock (gate)
        {
            var old = current;
            current = next;
            return old;
        }
    }

    private static Task SendPlain(Stream stream, byte[] json)
        => LinkFrames.WriteAsync(stream, json, CancellationToken.None);

    private static async Task Reject(Stream stream, string why)
    {
        try
        {
            await SendPlain(stream, LinkJson.Build("reject", w =>
            {
                w.WriteString("why", why);
                w.WriteNumber("v", LinkFrames.ProtocolVersion);
            })).ConfigureAwait(false);
        }
        catch
        {
            // 對方已經斷了。
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        cts.Cancel();
        try
        {
            listener?.Stop();
        }
        catch
        {
            // 停 listen 失敗沒有後續動作。
        }

        ResolvePairing(false);
        SwapCurrent(null)?.Dispose();
        try
        {
            Task.WaitAll([.. tasks.Keys], LinkTiming.DisposeWait);
        }
        catch
        {
            // 收尾中的例外各自已記。
        }

        endpoint.Log($"停止等待連線，埠 {Port}。");
    }
}

internal enum ClientLinkState
{
    Idle = 0,
    Connecting = 1,
    Connected = 2,
    WaitingRetry = 3,
    NeedsPairing = 4,
    Pairing = 5,
    Rejected = 6,
}

/// <summary>
/// 主動連過去的那一台。連不上就退避重試（10 秒起、上限 5 分鐘）；被拒絕（撤銷配對、證明不符、版本不同）就停下等使用者。
/// </summary>
internal sealed class LinkClient : IDisposable
{
    private readonly ILinkEndpoint endpoint;
    private readonly IPEndPoint hostEndpoint;
    private readonly Func<IPAddress?, bool> isAllowed;
    private readonly CancellationTokenSource cts = new();
    private readonly SemaphoreSlim wake = new(0);
    private readonly object gate = new();
    private Task? loop;
    private LinkConnection? current;
    private volatile bool pairRequested;
    private int disposed;

    internal LinkClient(ILinkEndpoint endpoint, IPEndPoint hostEndpoint, Func<IPAddress?, bool>? isAllowed = null)
    {
        this.endpoint = endpoint;
        this.hostEndpoint = hostEndpoint;
        this.isAllowed = isAllowed ?? LinkAddress.IsPrivateAddress;
    }

    internal ClientLinkState State { get; private set; }
    internal string Detail { get; private set; } = string.Empty;
    internal string PairCode { get; private set; } = string.Empty;
    internal DateTime NextRetryUtc { get; private set; } = DateTime.MinValue;
    internal IPEndPoint Host => hostEndpoint;

    internal void Start()
    {
        if (!isAllowed(hostEndpoint.Address))
        {
            SetState(ClientLinkState.Rejected, LinkReasons.NotPrivate);
            return;
        }

        loop = Task.Run(RunLoop);
    }

    /// <summary>下一次連線改做配對。任何執行緒。</summary>
    internal void RequestPairing()
    {
        pairRequested = true;
        Wake();
    }

    /// <summary>被拒或等待中時立刻再試一次。</summary>
    internal void Wake()
    {
        try
        {
            wake.Release();
        }
        catch (ObjectDisposedException)
        {
            // 已收掉。
        }
    }

    // 「連線中」不寫；重試時同一個狀態與原因只寫第一次，免得退避重試每輪一行。
    private (ClientLinkState, string) lastLogged = (ClientLinkState.Idle, string.Empty);

    private void SetState(ClientLinkState state, string detail)
    {
        State = state;
        Detail = detail;
        if (state == ClientLinkState.Connecting || lastLogged == (state, detail))
            return;
        lastLogged = (state, detail);
        endpoint.Log($"連線狀態：{state}{(detail.Length > 0 ? "（" + detail + "）" : string.Empty)}。");
    }

    private async Task RunLoop()
    {
        var backoff = LinkTiming.RetryMin;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                if (pairRequested)
                {
                    // 吃掉這次請求自己的喚醒：否則配對被拒後的等待會立刻醒來，把「被拒」蓋成「尚未配對」。
                    pairRequested = false;
                    while (wake.CurrentCount > 0)
                        await wake.WaitAsync(0).ConfigureAwait(false);
                    if (await PairOnce().ConfigureAwait(false))
                    {
                        backoff = LinkTiming.RetryMin;
                        continue;
                    }

                    await WaitForWake(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
                    continue;
                }

                if (endpoint.PairedKey() is not { } key)
                {
                    SetState(ClientLinkState.NeedsPairing, string.Empty);
                    await WaitForWake(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
                    continue;
                }

                var outcome = await ConnectOnce(key).ConfigureAwait(false);
                switch (outcome)
                {
                    case ConnectOutcome.Ran:
                        backoff = LinkTiming.RetryMin;
                        continue;
                    case ConnectOutcome.Rejected:
                        await WaitForWake(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
                        continue;
                    default:
                        NextRetryUtc = DateTime.UtcNow + backoff;
                        SetState(ClientLinkState.WaitingRetry, LinkReasons.NoResponse);
                        await WaitForWake(backoff).ConfigureAwait(false);
                        backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, LinkTiming.RetryMax.Ticks));
                        continue;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 收掉了。
        }
        catch (Exception e)
        {
            endpoint.Log($"連線迴圈意外結束：{e.GetType().Name}。");
        }
    }

    private async Task WaitForWake(TimeSpan timeout)
    {
        await wake.WaitAsync(timeout, cts.Token).ConfigureAwait(false);
        while (wake.CurrentCount > 0)
            await wake.WaitAsync(0).ConfigureAwait(false);
    }

    private enum ConnectOutcome
    {
        Unreachable,
        Ran,
        Rejected,
    }

    private async Task<TcpClient?> Open()
    {
        var socket = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeout.CancelAfter(LinkTiming.HandshakeTimeout);
            await socket.ConnectAsync(hostEndpoint, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch (Exception) when (!cts.IsCancellationRequested)
        {
            socket.Dispose();
            return null;
        }
    }

    private void LogVersionRefusal(string detail)
    {
        if (detail.StartsWith(LinkReasons.Version + ":", StringComparison.Ordinal))
            endpoint.Log($"另一台拒絕連線：協定版本不同（另一台 {detail[(LinkReasons.Version.Length + 1)..]}，這台 {LinkFrames.ProtocolVersion}）；請兩台都更新到同一版。");
    }

    /// <summary>主機拒絕時的原因；版本不同時把主機的版本附上（<c>version:主機版本</c>）。</summary>
    private static string RejectDetail(LinkMessage reject)
    {
        var why = LinkAddress.CleanCode(reject.Has("why") ? reject.Str("why", 32) : string.Empty);
        if (why == LinkReasons.Version && reject.Has("v"))
            why += ":" + reject.I32("v").ToString(CultureInfo.InvariantCulture);
        return why;
    }

    private async Task<ConnectOutcome> ConnectOnce((string KeyId, byte[] Key) key)
    {
        SetState(ClientLinkState.Connecting, string.Empty);
        var socket = await Open().ConfigureAwait(false);
        if (socket == null)
            return ConnectOutcome.Unreachable;

        var handedOver = false;
        try
        {
            var stream = socket.GetStream();
            var clientNonce = LinkCrypto.Random(LinkCrypto.NonceBytes);
            await LinkFrames.WriteAsync(stream, LinkJson.Build("hello", w =>
            {
                w.WriteNumber("v", LinkFrames.ProtocolVersion);
                w.WriteString("keyId", key.KeyId);
                w.WriteBase64String("cn", clientNonce);
            }), cts.Token).ConfigureAwait(false);

            var reply = await LinkFrames.ReadPlainAsync(stream, LinkTiming.HandshakeTimeout, cts.Token).ConfigureAwait(false);
            if (reply.Type == "reject")
            {
                var detail = RejectDetail(reply);
                LogVersionRefusal(detail);
                SetState(ClientLinkState.Rejected, detail);
                return ConnectOutcome.Rejected;
            }

            if (reply.Type != "challenge")
                return ConnectOutcome.Unreachable;
            var hostNonce = reply.Bytes("hn", LinkCrypto.NonceBytes, LinkCrypto.NonceBytes);
            if (!LinkCrypto.Equal(reply.Bytes("hp", 32, 32), LinkCrypto.Mac(key.Key, "host-proof", clientNonce, hostNonce)))
            {
                endpoint.Log("認證失敗：另一台的證明不符（可能不是原本配對的那一台）。");
                SetState(ClientLinkState.Rejected, LinkReasons.BadHostProof);
                return ConnectOutcome.Rejected;
            }

            await LinkFrames.WriteAsync(stream, LinkJson.Build("auth",
                    w => w.WriteBase64String("cp", LinkCrypto.Mac(key.Key, "client-proof", clientNonce, hostNonce))),
                cts.Token).ConfigureAwait(false);

            var firstFrame = await LinkFrames.ReadAsync(stream, LinkFrames.MaxFrame, LinkTiming.HandshakeTimeout,
                cts.Token).ConfigureAwait(false);
            if (TryPlainReject(firstFrame, out var rejectWhy))
            {
                SetState(ClientLinkState.Rejected, rejectWhy);
                return ConnectOutcome.Rejected;
            }

            var session = new LinkSession(stream, LinkSession.SessionKey(key.Key, clientNonce, hostNonce), false);
            var connection = new LinkConnection(session, socket, endpoint, cts.Token);
            handedOver = true;
            string firstType;
            try
            {
                firstType = session.Open(firstFrame).Type;
            }
            catch
            {
                connection.Dispose();
                throw;
            }

            if (firstType != "welcome")
            {
                connection.Dispose();
                throw new LinkProtocolException("no-welcome");
            }

            lock (gate)
            {
                current = connection;
            }

            SetState(ClientLinkState.Connected, string.Empty);
            endpoint.Connected(connection);
            await connection.RunAsync().ConfigureAwait(false);
            lock (gate)
            {
                if (current == connection)
                    current = null;
            }

            SetState(ClientLinkState.WaitingRetry, "disconnected:" + connection.CloseReason);
            endpoint.Disconnected(connection);
            return ConnectOutcome.Ran;
        }
        catch (LinkProtocolException e)
        {
            endpoint.Log($"握手失敗（{e.Code}）。");
            return ConnectOutcome.Unreachable;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return ConnectOutcome.Unreachable;
        }
        finally
        {
            if (!handedOver)
                socket.Dispose();
        }
    }

    /// <summary>認證後若改送一則未加密的拒絕。密文的第一個位元組也可能剛好是 '{'，所以解析失敗就當不是。</summary>
    private static bool TryPlainReject(byte[] frame, out string why)
    {
        why = string.Empty;
        if (frame.Length == 0 || frame[0] != (byte) '{')
            return false;
        try
        {
            var plain = LinkMessage.Parse(frame);
            if (plain.Type != "reject")
                return false;
            why = RejectDetail(plain);
            return true;
        }
        catch (LinkProtocolException)
        {
            return false;
        }
    }

    private async Task<bool> PairOnce()
    {
        SetState(ClientLinkState.Connecting, "pairing");
        var socket = await Open().ConfigureAwait(false);
        if (socket == null)
        {
            SetState(ClientLinkState.WaitingRetry, LinkReasons.NoResponse);
            return false;
        }

        try
        {
            using var ecdh = LinkCrypto.NewEphemeral();
            var stream = socket.GetStream();
            var clientPublic = ecdh.ExportSubjectPublicKeyInfo();
            var clientNonce = LinkCrypto.Random(LinkCrypto.NonceBytes);
            await LinkFrames.WriteAsync(stream, LinkJson.Build("pair", w =>
            {
                w.WriteNumber("v", LinkFrames.ProtocolVersion);
                w.WriteBase64String("c", LinkCrypto.PairingCommit(clientPublic, clientNonce));
            }), cts.Token).ConfigureAwait(false);

            var wait = await LinkFrames.ReadPlainAsync(stream, LinkTiming.HandshakeTimeout, cts.Token).ConfigureAwait(false);
            if (wait.Type != "pair-wait")
            {
                var detail = wait.Type == "reject" ? RejectDetail(wait) : LinkAddress.CleanCode(wait.Type);
                LogVersionRefusal(detail);
                SetState(ClientLinkState.Rejected, detail);
                return false;
            }

            var hostPublic = wait.Bytes("pub", 32, 256);
            var hostNonce = wait.Bytes("hn", LinkCrypto.NonceBytes, LinkCrypto.NonceBytes);
            await LinkFrames.WriteAsync(stream, LinkJson.Build("pair-reveal", w =>
            {
                w.WriteBase64String("pub", clientPublic);
                w.WriteBase64String("cn", clientNonce);
            }), cts.Token).ConfigureAwait(false);

            byte[] key;
            try
            {
                key = LinkCrypto.DerivePairingKey(ecdh, hostPublic, clientNonce, hostNonce);
            }
            catch (CryptographicException)
            {
                throw new LinkProtocolException("bad-key");
            }

            PairCode = LinkCrypto.PairingCode(clientPublic, hostPublic, clientNonce, hostNonce);
            SetState(ClientLinkState.Pairing, string.Empty);

            var answer = await LinkFrames.ReadPlainAsync(stream, LinkTiming.PairingWait + LinkTiming.HandshakeTimeout, cts.Token)
                .ConfigureAwait(false);
            PairCode = string.Empty;
            if (answer.Type != "pair-ok")
            {
                CryptographicOperations.ZeroMemory(key);
                var detail = answer.Type == "reject" ? RejectDetail(answer) : LinkReasons.PairDenied;
                if (detail == LinkReasons.PairCommit)
                    endpoint.Log("配對中止：主機說揭露的值和承諾不符（可能有人在中間）。");
                SetState(ClientLinkState.Rejected, detail);
                return false;
            }

            var keyId = answer.Str("keyId", LinkAddress.MaxIdLength);
            if (!LinkAddress.IsSafeId(keyId)
                || !LinkCrypto.Equal(answer.Bytes("mac", 32, 32),
                    LinkCrypto.Mac(key, "pair-ok", Encoding.ASCII.GetBytes(keyId), clientNonce, hostNonce)))
            {
                CryptographicOperations.ZeroMemory(key);
                endpoint.Log("配對失敗：另一台的確認不符（可能有人在中間）。");
                SetState(ClientLinkState.Rejected, LinkReasons.PairMac);
                return false;
            }

            endpoint.SavePairedKey(keyId, key);
            CryptographicOperations.ZeroMemory(key);
            endpoint.Log("配對完成，接著用新金鑰連線。");
            return true;
        }
        catch (LinkProtocolException e)
        {
            PairCode = string.Empty;
            SetState(ClientLinkState.Rejected, "pair-" + e.Code);
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            PairCode = string.Empty;
            SetState(ClientLinkState.WaitingRetry, e.GetType().Name);
            return false;
        }
        finally
        {
            socket.Dispose();
        }
    }

    internal bool IsConnected
    {
        get
        {
            lock (gate)
            {
                return current is { IsOpen: true };
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        cts.Cancel();
        LinkConnection? old;
        lock (gate)
        {
            old = current;
            current = null;
        }

        old?.Dispose();
        try
        {
            loop?.Wait(LinkTiming.DisposeWait);
        }
        catch
        {
            // 收尾中的例外各自已記。
        }
    }
}

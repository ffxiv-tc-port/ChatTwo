using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using ChatTwo.Code;
using ChatTwo.GameFunctions;
using ChatTwo.Resources;
using ChatTwo.Util;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace ChatTwo.Link;

public enum LinkRole
{
    Host = 0,
    Client = 1,
}

/// <summary>
/// 兩台串接的插件側：照設定開關主機／連線端、把這台處理後的訊息送給另一台、把另一台的訊息放進「來源＝另一台」的分頁、
/// 替另一台送出白名單內的聊天。
/// <para>🔴 另一台的訊息只在記憶體（<see cref="store"/>），不寫進聊天紀錄庫、不進本機分頁；連結一律不帶。</para>
/// <para>🔴 網路執行緒只做純受控資料的解析與排隊；分頁、設定、遊戲的事只在 <see cref="Pump"/>（framework 執行緒）做，每幀有上限。</para>
/// <para>🔴 log 不寫訊息內容、金鑰、角色名與位址。</para>
/// </summary>
internal sealed partial class ChatLink : ILinkEndpoint, IDisposable
{
    private const string LogTag = "[兩台串接]";
    internal const int DefaultPort = 47836;
    private const int BackfillCount = 100;
    private const int RingCapacity = 200;
    private const int StoreCapacity = 5000;
    private const int MaxInbox = 2000;
    private const int MaxPerFrame = 50;
    private const int MaxRecentTells = 8;
    private static readonly TimeSpan DigestInterval = TimeSpan.FromMinutes(5);

    private readonly Plugin plugin;
    private readonly ConcurrentQueue<Action> frameworkQueue = new();
    // 聊天欄錯誤提示等到登入後才印：插件常在標題畫面就載入，那時印的會看不到。
    private readonly ConcurrentQueue<string> errorNotices = new();
    private readonly ConcurrentQueue<Message> inbox = new();
    private readonly OutgoingRing ring = new(RingCapacity);
    private readonly RateGate sendRate = new(20, 40);
    private readonly RateGate receiveRate = new(30, 300);
    private readonly IdWindow seen = new(StoreCapacity * 2);
    private readonly SendQueue<RemoteSendRequest> toSend = new(5, TimeSpan.FromSeconds(1));
    private readonly object storeGate = new();
    private readonly List<Message> store = [];
    private readonly object keyGate = new();
    private (string KeyId, byte[] Key)? key;
    private int inboxCount;
    private int disposed;

    private readonly string keyPath;

    private LinkHost? host;
    private LinkClient? client;
    private (int Port, string Bind) hostInUse = (-1, string.Empty);
    private bool clientOn;
    private string clientAddressInUse = string.Empty;
    private int clientPortInUse = -1;
    private bool restartClient;

    private volatile LinkConnection? connection;
    private volatile PeerState? peer;
    private volatile bool shareOn;
    private volatile bool allowSendOn;
    private (bool Share, bool Allow)? announced;

    // 診斷彙總（Interlocked）。
    private long sent, droppedRate, droppedSize, droppedQueue, received, droppedIn, badIn, sendOk, sendRefused;
    private DateTime nextDigestUtc = DateTime.UtcNow + DigestInterval;

    private sealed record PeerState(bool Share, bool AllowSend);

    internal ChatLink(Plugin plugin)
    {
        this.plugin = plugin;
        keyPath = Path.Combine(Plugin.Interface.ConfigDirectory.FullName, LinkKeyStore.FileName);
        key = LoadKey();
    }

    private static Configuration Config => Plugin.Config;

    internal string HostStartError { get; private set; } = string.Empty;
    internal string ClientConfigError { get; private set; } = string.Empty;
    internal IReadOnlyList<string> LocalAddresses { get; private set; } = [];
    internal bool HasKey
    {
        get
        {
            lock (keyGate)
                return key != null;
        }
    }

    internal bool IsConnected => connection is { IsOpen: true };

    // =====================================================================
    //  訊息執行緒：這台處理後的訊息
    // =====================================================================

    /// <summary>
    /// MessageManager 的訊息執行緒在全域文字規則之後呼叫。只讀受控的 Message 欄位、編碼、入佇列；不碰原生記憶體。
    /// 分享關著時連補送用的環形緩衝都不放：之後打開也不會補出關著那段時間的訊息。
    /// </summary>
    internal void Offer(Message message)
    {
        if (!shareOn || Volatile.Read(ref disposed) != 0 || ChatWire.IsExcludedByDefault(message.Code.Type))
            return;

        var encoded = ChatWire.Encode(ToWire(message));
        if (encoded == null)
        {
            Interlocked.Increment(ref droppedSize);
            return;
        }

        if (!sendRate.TryTake(DateTime.UtcNow.Ticks))
        {
            Interlocked.Increment(ref droppedRate);
            return;
        }

        ring.Add(encoded);
        if (connection is not { IsOpen: true } conn)
            return;
        if (conn.Post(ChatWire.BuildFrame([encoded])))
            Interlocked.Increment(ref sent);
        else
            Interlocked.Increment(ref droppedQueue);
    }

    private static WireMessage ToWire(Message message)
    {
        var tellName = string.Empty;
        uint tellWorld = 0;
        if (message.Code.Type is ChatType.TellIncoming or ChatType.TellOutgoing)
        {
            foreach (var chunk in message.Sender)
            {
                if (chunk.Link is not PlayerPayload player)
                    continue;
                tellName = player.PlayerName;
                tellWorld = player.World.RowId;
                break;
            }
        }

        return new WireMessage(message.Id, message.Date.ToUnixTimeMilliseconds(), (ushort) message.Code.Type,
            ToWireChunks(message.Sender), ToWireChunks(message.Content), tellName, tellWorld);
    }

    private static List<WireChunk> ToWireChunks(List<Chunk> chunks)
    {
        var result = new List<WireChunk>(chunks.Count);
        foreach (var chunk in chunks)
        {
            switch (chunk)
            {
                case TextChunk text:
                    result.Add(WireChunk.OfText((byte) chunk.Source, text.Content, (ushort?) text.FallbackColor, text.Foreground, text.Glow, text.Italic));
                    break;
                case IconChunk icon:
                    result.Add(WireChunk.OfIcon((byte) chunk.Source, (uint) icon.Icon));
                    break;
            }
        }

        return result;
    }

    private static Message ToMessage(WireMessage w)
    {
        var message = new Message(w.Id, 0, 0, DateTimeOffset.FromUnixTimeMilliseconds(w.UnixMs), new ChatCode((byte) w.Type, 0, 0),
            ToChunks(w.Sender), ToChunks(w.Content), new SeString(), new SeString(), Guid.Empty)
        {
            FromOtherComputer = true,
            RemoteTellName = w.TellName,
            RemoteTellWorld = w.TellWorld,
        };
        return message;
    }

    private static List<Chunk> ToChunks(IReadOnlyList<WireChunk> chunks)
    {
        var result = new List<Chunk>(chunks.Count);
        foreach (var c in chunks)
        {
            var source = (ChunkSource) c.Source;
            if (c.IsIcon)
                result.Add(new IconChunk(source, null, (BitmapFontIcon) c.Icon));
            else
                result.Add(new TextChunk(source, null, c.Fallback is { } f ? (ChatType) f : null, c.Foreground, c.Glow, c.Italic, c.Text));
        }

        return result;
    }

    // =====================================================================
    //  framework 執行緒
    // =====================================================================

    private long lastPumpErrorMs = long.MinValue / 2;

    /// <summary>每幀由 Plugin 的 Framework.Update 呼叫。不往外擲：同插件的 Update 處理器共用一個 try/catch。</summary>
    internal void Pump()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        try
        {
            PumpCore();
        }
        catch (Exception e)
        {
            var now = Environment.TickCount64;
            if (now - lastPumpErrorMs < 60_000)
                return;
            lastPumpErrorMs = now;
            Plugin.Log.Error(e, $"{LogTag} 每幀處理擲例外（60 秒內只記一次）。");
        }
    }

    private void PumpCore()
    {
        var c = Config;
        shareOn = c.LinkEnabled && c.LinkShareChat;
        allowSendOn = c.LinkEnabled && c.LinkAllowRemoteSend;
        ReconcileRoles(c);

        while (frameworkQueue.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Plugin.Log.Information(e, $"{LogTag} 排回 framework 執行緒的工作擲例外。");
            }
        }

        if (Plugin.ClientState.IsLoggedIn)
        {
            while (errorNotices.TryDequeue(out var text))
                Plugin.ChatGui.PrintError(text);
        }

        AnnounceIfChanged();
        AnnouncePairingRequest();
        AnnounceLoudProblem();
        DeliverInbox();
        RunOneSend();

        var now = DateTime.UtcNow;
        if (now >= nextDigestUtc)
        {
            nextDigestUtc = now + DigestInterval;
            WriteDigest();
        }
    }

    private void ReconcileRoles(Configuration c)
    {
        var wantHost = c.LinkEnabled && c.LinkRole == LinkRole.Host ? (c.LinkPort, c.LinkBindAddress) : (-1, string.Empty);
        if (wantHost != hostInUse)
        {
            hostInUse = wantHost;
            host?.Dispose();
            host = null;
            HostStartError = string.Empty;
            if (wantHost.Item1 > 0)
                StartHost(wantHost.Item1, wantHost.Item2);
        }

        var wantClient = c.LinkEnabled && c.LinkRole == LinkRole.Client;
        if (restartClient || wantClient != clientOn
            || (wantClient && (c.LinkPort != clientPortInUse || !string.Equals(c.LinkPeerAddress, clientAddressInUse, StringComparison.Ordinal))))
        {
            restartClient = false;
            clientOn = wantClient;
            clientPortInUse = c.LinkPort;
            clientAddressInUse = c.LinkPeerAddress;
            client?.Dispose();
            client = null;
            ClientConfigError = string.Empty;
            if (wantClient)
                StartClient(c);
        }
    }

    private void StartHost(int port, string bindText)
    {
        // 指定的位址不合格就不開（不退回所有網卡）：使用者選了只綁一張網卡，悄悄改綁全部＝違背他的選擇。
        if (!LinkAddress.TryParseBindAddress(bindText, out var bind))
        {
            HostStartError = Language.Link_Why_BadBind;
            Plugin.Log.Information($"{LogTag} 指定的等候位址不是區網 IPv4，不開始等待連線。");
            return;
        }

        var h = new LinkHost(this);
        // 先掛上再 listen：第一條連線可能在 Start 回來之前就進來。
        host = h;
        try
        {
            h.Start(port, bind);
            RefreshLocalAddresses(true);
        }
        catch (Exception e)
        {
            host = null;
            h.Dispose();
            HostStartError = e switch
            {
                SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } => Language.Link_Why_PortInUse,
                SocketException { SocketErrorCode: SocketError.AddressNotAvailable } => Language.Link_Why_BadBind,
                _ => e.GetType().Name,
            };
            Plugin.Log.Information($"{LogTag} 無法在埠 {port} 等待連線：{e.GetType().Name}。");
        }
    }

    private long localAddressesAt = long.MinValue / 2;
    private int localAddressesBusy;

    /// <summary>背景重查這台的區網位址（給設定頁與提示用）；10 秒內重複呼叫不重查，除非 <paramref name="force"/>。</summary>
    internal void RefreshLocalAddresses(bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force && now - localAddressesAt < 10_000)
            return;
        if (Interlocked.Exchange(ref localAddressesBusy, 1) != 0)
            return;
        localAddressesAt = now;
        Task.Run(() =>
        {
            try
            {
                LocalAddresses = FindLocalAddresses();
            }
            catch
            {
                LocalAddresses = [];
            }
            finally
            {
                Volatile.Write(ref localAddressesBusy, 0);
            }
        });
    }

    private void StartClient(Configuration c)
    {
        if (!LinkAddress.TryParseEndpoint(c.LinkPeerAddress, c.LinkPort, out var endpoint))
        {
            ClientConfigError = Language.Link_Why_BadAddress;
            return;
        }

        if (!LinkAddress.IsPrivateAddress(endpoint.Address))
        {
            ClientConfigError = Language.Link_Why_NotPrivate;
            return;
        }

        client = new LinkClient(this, endpoint);
        client.Start();
    }

    /// <summary>這台的區網 IPv4（只列私有位址），給使用者抄到另一台。執行緒池上呼叫。</summary>
    private static List<string> FindLocalAddresses()
    {
        var result = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                var ip = address.Address;
                if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) && LinkAddress.IsPrivateAddress(ip))
                    result.Add(ip.ToString());
            }
        }

        return result;
    }

    /// <summary>
    /// 金鑰只存在 DPAPI 加密的金鑰檔。設定檔裡還有舊版的明文金鑰＝搬過去（讀回驗過）才從設定移除；
    /// 搬不過去就照舊用設定裡的值並在聊天欄說一次，下次載入再試。
    /// </summary>
    private (string, byte[])? LoadKey()
    {
        var legacyText = Config.LinkKeyId.Length > 0 || Config.LinkKey.Length > 0;
        var legacy = DecodeKey(Config.LinkKeyId, Config.LinkKey);
        KeyFileState state;
        (string KeyId, byte[] Key)? stored;
        try
        {
            state = LinkKeyStore.Read(keyPath, out stored);
        }
        catch (Exception e)
        {
            Plugin.Log.Information($"{LogTag} 讀配對金鑰檔失敗：{e.GetType().Name}。");
            state = KeyFileState.Unreadable;
            stored = null;
        }

        if (state == KeyFileState.Ok)
        {
            if (legacyText)
                frameworkQueue.Enqueue(ClearLegacyKey);
            return stored;
        }

        if (legacy is not { } old)
        {
            if (state == KeyFileState.Unreadable)
            {
                Plugin.Log.Information($"{LogTag} 配對金鑰檔在這個 Windows 帳號下解不開，要重新配對。");
                errorNotices.Enqueue(Language.Link_Key_Unreadable);
            }

            return null;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            LinkKeyStore.Write(keyPath, old.Item1, old.Item2);
            Plugin.Log.Information($"{LogTag} 配對金鑰已從設定檔搬到加密的金鑰檔。");
            frameworkQueue.Enqueue(ClearLegacyKey);
        }
        catch (Exception e)
        {
            var why = e.GetType().Name;
            Plugin.Log.Information($"{LogTag} 配對金鑰搬不出設定檔（{why}），這次照舊用設定檔裡的值。");
            errorNotices.Enqueue(string.Format(Language.Link_Key_MigrateFailed, why));
        }

        return legacy;
    }

    /// <summary>framework 執行緒。</summary>
    private void ClearLegacyKey()
    {
        if (Config.LinkKeyId.Length == 0 && Config.LinkKey.Length == 0)
            return;
        Config.LinkKeyId = string.Empty;
        Config.LinkKey = string.Empty;
        plugin.SaveConfig();
    }

    /// <summary>framework 執行緒。失敗只提示：這次執行期間記憶體裡的金鑰照用。</summary>
    private void PersistKey(string keyId, byte[] newKey)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            LinkKeyStore.Write(keyPath, keyId, newKey);
            ClearLegacyKey();
        }
        catch (Exception e)
        {
            Plugin.Log.Information($"{LogTag} 配對金鑰存不下來：{e.GetType().Name}。");
            errorNotices.Enqueue(string.Format(Language.Link_Key_SaveFailed, e.GetType().Name));
        }
    }

    private static (string, byte[])? DecodeKey(string keyId, string encoded)
    {
        if (!LinkAddress.IsSafeId(keyId) || string.IsNullOrEmpty(encoded))
            return null;
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            return bytes.Length == LinkCrypto.KeyBytes ? (keyId, bytes) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void AnnounceIfChanged()
    {
        if (connection is not { IsOpen: true } conn)
        {
            announced = null;
            return;
        }

        var now = (shareOn, allowSendOn);
        if (announced == now)
            return;
        announced = now;
        conn.Post(StateFrame(now.shareOn, now.allowSendOn));
    }

    private PairingRequest? announcedPairing;

    /// <summary>主機收到配對請求時在聊天欄說一次：允許的按鈕在設定頁，使用者不一定開著。</summary>
    private void AnnouncePairingRequest()
    {
        var pending = host?.PendingPairing;
        if (pending == null || ReferenceEquals(pending, announcedPairing))
            return;
        announcedPairing = pending;
        Plugin.ChatGui.Print(string.Format(Language.Link_Pair_Notice, pending.Code));
    }

    private string announcedProblem = string.Empty;

    /// <summary>版本不同、配對揭露不符：在聊天欄說一次（同一個原因不重複，問題消失後再出現會再說）。</summary>
    private void AnnounceLoudProblem()
    {
        var problem = Config.LinkEnabled && !IsConnected ? LoudProblem() : string.Empty;
        if (problem == announcedProblem)
            return;
        announcedProblem = problem;
        if (problem.Length > 0)
            errorNotices.Enqueue(string.Format(Language.Link_Problem_Notice, ReasonText(problem)));
    }

    private static byte[] StateFrame(bool share, bool allow)
        => LinkJson.Build("state", w =>
        {
            w.WriteBoolean("share", share);
            w.WriteBoolean("send", allow);
        });

    /// <summary>另一台的訊息進記憶體與「來源＝另一台」的分頁。每幀最多 <see cref="MaxPerFrame"/> 則。</summary>
    private void DeliverInbox()
    {
        for (var n = 0; n < MaxPerFrame && inbox.TryDequeue(out var message); n++)
        {
            Interlocked.Decrement(ref inboxCount);
            lock (storeGate)
            {
                store.Add(message);
                if (store.Count > StoreCapacity)
                    store.RemoveRange(0, store.Count - StoreCapacity);
            }

            NoteTell(message);
            var current = plugin.CurrentTab;
            var currentMatches = current.Matches(message);
            foreach (var tab in Config.Tabs)
            {
                if (!tab.FromOtherComputer || !tab.Matches(message))
                    continue;
                var unread = !(tab.UnreadMode == UnreadMode.Unseen && current != tab && currentMatches);
                tab.AddMessage(message, unread);
            }
        }
    }

    /// <summary>重新篩選時用：另一台的訊息（記憶體裡的全部）。任何執行緒。</summary>
    internal List<Message> RemoteSnapshot()
    {
        lock (storeGate)
            return [.. store];
    }

    // 最近的悄悄話對象（給頻道選擇器）。framework 執行緒（Pump 與繪製）專用。
    private readonly List<(string Name, uint World)> recentTells = [];

    private void NoteTell(Message message)
    {
        if (message.RemoteTellName.Length == 0 || message.RemoteTellWorld == 0)
            return;
        var entry = (message.RemoteTellName, message.RemoteTellWorld);
        recentTells.Remove(entry);
        recentTells.Insert(0, entry);
        if (recentTells.Count > MaxRecentTells)
            recentTells.RemoveAt(recentTells.Count - 1);
    }

    /// <summary>替另一台送一則（節流後）。🔴 只送 <see cref="RemoteSendRules.Compose"/> 組出的白名單頻道指令。</summary>
    private void RunOneSend()
    {
        if (!toSend.TryDequeue(DateTime.UtcNow.Ticks, out var request))
            return;

        string? why;
        if (!allowSendOn)
            why = "off";
        else if (Plugin.Framework.IsFrameworkUnloading || !Plugin.ClientState.IsLoggedIn)
            why = "not-ready";
        else
        {
            var worldName = request.Channel == "tell" ? WorldName(request.TellWorld) : string.Empty;
            why = RemoteSendRules.Compose(request.Channel, request.Text, request.TellName, worldName, out var command);
            if (why == null)
            {
                try
                {
                    ChatBox.SendMessage(command);
                }
                catch (Exception e)
                {
                    why = "failed";
                    Plugin.Log.Information($"{LogTag} 替另一台送出時遊戲沒有接受：{e.GetType().Name}。");
                }
            }
        }

        if (why == null)
            Interlocked.Increment(ref sendOk);
        else
            Interlocked.Increment(ref sendRefused);
        Plugin.Log.Information(why == null
            ? $"{LogTag} 替另一台送出聊天 #{request.Id}（頻道 {request.Channel}）。"
            : $"{LogTag} 拒絕替另一台送出聊天 #{request.Id}（頻道 {request.Channel}）：{why}。");
        PostResult(request.Id, why);
    }

    private void PostResult(int id, string? why) => connection?.Post(SendResultFrame(id, why));

    /// <summary>代送結果：<paramref name="why"/> 為 null＝已送出，否則是拒絕原因代碼。</summary>
    private static byte[] SendResultFrame(int id, string? why)
        => LinkJson.Build("send-result", w =>
        {
            w.WriteNumber("id", id);
            w.WriteBoolean("ok", why == null);
            w.WriteString("why", why ?? string.Empty);
        });

    private static string WorldName(uint world)
        => world != 0 && Sheets.WorldSheet.TryGetRow(world, out var row) ? row.Name.ToString() : string.Empty;

    private static uint WorldByName(string name)
    {
        if (name.Length == 0)
            return 0;
        foreach (var row in Sheets.WorldSheet)
        {
            if (string.Equals(row.Name.ToString(), name, StringComparison.OrdinalIgnoreCase))
                return row.RowId;
        }

        return 0;
    }

    private void WriteDigest()
    {
        var s = Interlocked.Exchange(ref sent, 0);
        var dr = Interlocked.Exchange(ref droppedRate, 0);
        var ds = Interlocked.Exchange(ref droppedSize, 0);
        var dq = Interlocked.Exchange(ref droppedQueue, 0);
        var r = Interlocked.Exchange(ref received, 0);
        var di = Interlocked.Exchange(ref droppedIn, 0);
        var bi = Interlocked.Exchange(ref badIn, 0);
        var ok = Interlocked.Exchange(ref sendOk, 0);
        var no = Interlocked.Exchange(ref sendRefused, 0);
        if (s + dr + ds + dq + r + di + bi + ok + no == 0 && !IsConnected)
            return;
        Plugin.Log.Information($"{LogTag} 近 5 分鐘：送出 {s} 則（丟棄：超過頻率 {dr}、太大 {ds}、佇列滿 {dq}），收到 {r} 則（丟棄：超過頻率或佇列滿 {di}、格式不符 {bi}），替另一台送出 {ok} 則、拒絕 {no} 則；目前{(IsConnected ? "已連線" : "未連線")}。");
    }

    // =====================================================================
    //  端點（網路那側呼叫；任何執行緒）
    // =====================================================================

    void ILinkEndpoint.Log(string message) => Plugin.Log.Information($"{LogTag} {message}");

    (string KeyId, byte[] Key)? ILinkEndpoint.PairedKey()
    {
        lock (keyGate)
            return key;
    }

    void ILinkEndpoint.SavePairedKey(string keyId, byte[] newKey)
    {
        var copy = (byte[]) newKey.Clone();
        lock (keyGate)
            key = (keyId, copy);

        var persisted = (byte[]) copy.Clone();
        frameworkQueue.Enqueue(() =>
        {
            PersistKey(keyId, persisted);
            CryptographicOperations.ZeroMemory(persisted);
            CreateTabAfterFirstPairing();
            plugin.SaveConfig();
        });
    }

    void ILinkEndpoint.ClearPairedKey()
    {
        lock (keyGate)
            key = null;
        frameworkQueue.Enqueue(() =>
        {
            try
            {
                LinkKeyStore.Delete(keyPath);
            }
            catch (Exception e)
            {
                // 刪不掉＝下次載入舊配對會回來：一定要讓使用者知道。
                Plugin.Log.Information($"{LogTag} 配對金鑰檔刪不掉：{e.GetType().Name}。");
                errorNotices.Enqueue(string.Format(Language.Link_Key_DeleteFailed, e.GetType().Name));
            }

            ClearLegacyKey();
        });
    }

    void ILinkEndpoint.Connected(LinkConnection conn)
    {
        connection = conn;
        peer = null;
        // 開場：先說這台的狀態，再補送最近幾則（對方以 Id 去重）。
        var share = shareOn;
        conn.Post(StateFrame(share, allowSendOn));
        if (!share)
            return;
        var latest = ring.Latest(BackfillCount);
        for (var i = 0; i < latest.Count; i += ChatWire.MaxBatch)
            conn.Post(ChatWire.BuildFrame(latest.GetRange(i, Math.Min(ChatWire.MaxBatch, latest.Count - i))));
    }

    void ILinkEndpoint.Disconnected(LinkConnection conn)
    {
        if (connection != conn)
            return;
        connection = null;
        peer = null;
    }

    bool ILinkEndpoint.Handle(LinkConnection conn, LinkMessage message)
    {
        switch (message.Type)
        {
            case "state":
                peer = new PeerState(message.Bool("share"), message.Bool("send"));
                return true;
            case "chat":
                ReceiveChat(message);
                return true;
            case "send-req":
                ReceiveSendRequest(conn, message);
                return true;
            case "send-result":
            {
                var id = message.I32("id");
                var ok = message.Bool("ok");
                var why = LinkAddress.CleanCode(message.Str("why", 32));
                frameworkQueue.Enqueue(() => ShowSendResult(id, ok, why));
                return true;
            }
            default:
                return false;
        }
    }

    private void ReceiveChat(LinkMessage message)
    {
        var now = DateTime.UtcNow.Ticks;
        foreach (var element in message.Array("m", ChatWire.MaxBatch).EnumerateArray())
        {
            var wire = ChatWire.TryRead(element, out _);
            if (wire == null)
            {
                Interlocked.Increment(ref badIn);
                continue;
            }

            if (!receiveRate.TryTake(now))
            {
                Interlocked.Increment(ref droppedIn);
                continue;
            }

            if (Interlocked.Increment(ref inboxCount) > MaxInbox)
            {
                Interlocked.Decrement(ref inboxCount);
                Interlocked.Increment(ref droppedIn);
                continue;
            }

            // 補送去重；全域文字規則在收的這台也算（它的意思是「這種訊息不要出現」）。純受控資料。
            var m = seen.Add(wire.Id) ? ToMessage(wire) : null;
            if (m == null || MessageFilterSet.Blocks(Config.DatabaseMessageFilters, m))
            {
                Interlocked.Decrement(ref inboxCount);
                continue;
            }

            Interlocked.Increment(ref received);
            inbox.Enqueue(m);
        }
    }

    private void ReceiveSendRequest(LinkConnection conn, LinkMessage message)
    {
        var id = message.I32("id");
        var channel = message.Str("ch", 16);
        var text = message.Str("x", RemoteSendRules.MaxCommandBytes);
        var tellName = message.Has("tn") ? message.Str("tn", ChatWire.MaxNameChars) : string.Empty;
        var tellWorld = message.Has("tw") ? (uint) Math.Clamp(message.I64("tw"), 0, uint.MaxValue) : 0u;
        string? why = null;
        if (!allowSendOn)
            why = "off";
        else if (!toSend.TryEnqueue(new RemoteSendRequest(id, channel, text, tellName, tellWorld)))
            why = "busy";
        if (why == null)
            return;
        Interlocked.Increment(ref sendRefused);
        Plugin.Log.Information($"{LogTag} 拒絕替另一台送出聊天 #{id}：{why}。");
        conn.Post(SendResultFrame(id, why));
    }

    // =====================================================================
    //  分頁
    // =====================================================================

    /// <summary>新的「另一台」分頁：非戰鬥、非採集製作的頻道全收。</summary>
    internal static Tab NewRemoteTab()
    {
        var channels = TabsUtil.AllChannels();
        foreach (var type in channels.Keys.ToList())
        {
            if (ChatWire.IsExcludedByDefault(type))
                channels.Remove(type);
        }

        return new Tab
        {
            Name = Language.Link_TabName,
            FromOtherComputer = true,
            SelectedChannels = channels,
            ExtraChatAll = true,
        };
    }

    /// <summary>首次配對成功：沒有「另一台」分頁就建一個並在聊天欄說一次。之後就算使用者刪掉也不再自動建。</summary>
    private void CreateTabAfterFirstPairing()
    {
        if (Config.LinkAutoTabDone)
            return;
        Config.LinkAutoTabDone = true;
        if (Config.Tabs.Any(tab => tab.FromOtherComputer))
            return;

        var tab = NewRemoteTab();
        Config.EditTabs(list => list.Add(tab));
        plugin.SettingsWindow.MirrorTabAdd(tab);
        Config.RecalculateMaxUnhideEligibleTabActivity();
        plugin.MessageManager.FilterAllTabsAsync();
        Plugin.ChatGui.Print(string.Format(Language.Link_AutoTabNotice, tab.Name));
        Plugin.Log.Information($"{LogTag} 首次配對完成，已新增另一台的分頁。");
    }

    /// <summary>撤銷配對（主機與連線端都可以）。framework 執行緒。</summary>
    internal void Revoke()
    {
        if (host != null)
        {
            host.Revoke();
            return;
        }

        ((ILinkEndpoint) this).ClearPairedKey();
        restartClient = true;
        Plugin.Log.Information($"{LogTag} 已撤銷配對並斷開連線。");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            WriteDigest();
        }
        catch
        {
            // 只是診斷。
        }

        try
        {
            host?.Dispose();
        }
        catch
        {
            // 收尾失敗不擋卸載。
        }

        try
        {
            client?.Dispose();
        }
        catch
        {
            // 收尾失敗不擋卸載。
        }

        host = null;
        client = null;
        connection = null;
        while (frameworkQueue.TryDequeue(out _))
        {
        }

        toSend.Drain();
    }
}

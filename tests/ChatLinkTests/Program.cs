using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ChatTwo.Code;
using ChatTwo.Link;

// 情境測試：兩台串接，全部走 loopback 真 socket。
// 執行：dotnet run -c Release --project tests/ChatLinkTests/ChatLinkTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。

internal static class Program
{
    private static int failures;
    private static int passes;

    private static int Main()
    {
        LinkTiming.HandshakeTimeout = TimeSpan.FromSeconds(2);
        LinkTiming.RetryMin = TimeSpan.FromMilliseconds(200);
        LinkTiming.RetryMax = TimeSpan.FromMilliseconds(400);
        LinkTiming.PairingWait = TimeSpan.FromSeconds(5);

        Run(nameof(PairingCodesMatchAndKeysAgree), PairingCodesMatchAndKeysAgree);
        Run(nameof(DeniedPairingStoresNoKey), DeniedPairingStoresNoKey);
        Run(nameof(AbandonedPairingKeepsOldPairing), AbandonedPairingKeepsOldPairing);
        Run(nameof(WrongKeyIsRefused), WrongKeyIsRefused);
        Run(nameof(ReconnectNeedsNoPairing), ReconnectNeedsNoPairing);
        Run(nameof(NonPrivateAddressIsRefused), NonPrivateAddressIsRefused);
        Run(nameof(PrivateAddressRanges), PrivateAddressRanges);
        Run(nameof(VersionMismatchIsExplained), VersionMismatchIsExplained);
        Run(nameof(SessionRejectsReplayAndTamper), SessionRejectsReplayAndTamper);
        Run(nameof(ChatRoundTripsOverTheLink), ChatRoundTripsOverTheLink);
        Run(nameof(WireLimits), WireLimits);
        Run(nameof(ReconnectBackfillIsDeduplicated), ReconnectBackfillIsDeduplicated);
        Run(nameof(RevokeDisconnectsAndRefuses), RevokeDisconnectsAndRefuses);
        Run(nameof(ComposeWhitelist), ComposeWhitelist);
        Run(nameof(ParseInputFromThisComputer), ParseInputFromThisComputer);
        Run(nameof(SendQueueAndRateGateThrottle), SendQueueAndRateGateThrottle);
        Run(nameof(DisposeLeavesNothingListening), DisposeLeavesNothingListening);
        Run(nameof(KeyFileRoundTripsAndRejectsTamper), KeyFileRoundTripsAndRejectsTamper);
        Run(nameof(BindAddressOption), BindAddressOption);

        Console.WriteLine($"passed {passes}, failed {failures}");
        return failures == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
        }
        catch (Exception e)
        {
            Check(name + " threw", false, e.ToString());
        }
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok)
        {
            passes++;
            return;
        }

        failures++;
        Console.WriteLine($"FAIL {name} {detail}");
    }

    private static bool WaitFor(Func<bool> condition, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (condition())
                return true;
            Thread.Sleep(20);
        }

        return condition();
    }

    /// <summary>仿 ChatLink 的端點：連上時補送環形緩衝、收到的聊天以 Id 去重。</summary>
    private sealed class FakeEndpoint : ILinkEndpoint
    {
        public readonly object Gate = new();
        public readonly List<string> Lines = [];
        public (string KeyId, byte[] Key)? Key;
        public volatile LinkConnection? Conn;
        public int ConnectedCount;
        public readonly OutgoingRing Ring = new(200);
        public readonly IdWindow Seen = new(1000);
        public readonly ConcurrentQueue<WireMessage> Got = new();
        public readonly ConcurrentQueue<LinkMessage> Other = new();

        public void Log(string message)
        {
            lock (Gate)
                Lines.Add(message);
        }

        public (string KeyId, byte[] Key)? PairedKey()
        {
            lock (Gate)
                return Key;
        }

        public void SavePairedKey(string keyId, byte[] key)
        {
            lock (Gate)
                Key = (keyId, (byte[]) key.Clone());
        }

        public void ClearPairedKey()
        {
            lock (Gate)
                Key = null;
        }

        public void Connected(LinkConnection connection)
        {
            Conn = connection;
            Interlocked.Increment(ref ConnectedCount);
            var latest = Ring.Latest(100);
            for (var i = 0; i < latest.Count; i += ChatWire.MaxBatch)
                connection.Post(ChatWire.BuildFrame(latest.GetRange(i, Math.Min(ChatWire.MaxBatch, latest.Count - i))));
        }

        public void Disconnected(LinkConnection connection)
        {
            if (Conn == connection)
                Conn = null;
        }

        public bool Handle(LinkConnection connection, LinkMessage message)
        {
            switch (message.Type)
            {
                case "chat":
                    foreach (var e in message.Array("m", ChatWire.MaxBatch).EnumerateArray())
                    {
                        var w = ChatWire.TryRead(e, out _);
                        if (w != null && Seen.Add(w.Id))
                            Got.Enqueue(w);
                    }

                    return true;
                case "state":
                case "send-req":
                case "send-result":
                    Other.Enqueue(message);
                    return true;
                default:
                    return false;
            }
        }

        public string AllLines()
        {
            lock (Gate)
                return string.Join("\n", Lines);
        }
    }

    // 金鑰檔：DPAPI 封存後讀得回同一把；檔裡看不到明文；改一個位元組、換掉額外熵或格式都讀不出來（不擲）。
    private static void KeyFileRoundTripsAndRejectsTamper()
    {
        var dir = Path.Combine(Path.GetTempPath(), "c2-keyfile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, LinkKeyStore.FileName);
        try
        {
            Check("keyfile: missing", LinkKeyStore.Read(path, out var none) == KeyFileState.Missing && none == null);
            var key = LinkCrypto.Random(LinkCrypto.KeyBytes);
            LinkKeyStore.Write(path, "abc123", key);
            Check("keyfile: reads back", LinkKeyStore.Read(path, out var back) == KeyFileState.Ok
                                         && back?.KeyId == "abc123" && back.Value.Key.AsSpan().SequenceEqual(key));
            var raw = File.ReadAllBytes(path);
            Check("keyfile: no plaintext key on disk", raw.AsSpan().IndexOf(key) < 0 && !Encoding.ASCII.GetString(raw).Contains(Convert.ToBase64String(key)));
            Check("keyfile: no temp left", !File.Exists(path + ".tmp"));

            var tampered = (byte[]) raw.Clone();
            tampered[tampered.Length / 2] ^= 1;
            File.WriteAllBytes(path, tampered);
            Check("keyfile: tampered is unreadable", LinkKeyStore.Read(path, out var bad) == KeyFileState.Unreadable && bad == null);

            var foreign = Dpapi.Protect(new byte[34], Encoding.ASCII.GetBytes("other-entropy"));
            File.WriteAllBytes(path, foreign);
            Check("keyfile: other entropy is unreadable", LinkKeyStore.Read(path, out _) == KeyFileState.Unreadable);

            var second = LinkCrypto.Random(LinkCrypto.KeyBytes);
            LinkKeyStore.Write(path, "def456", second);
            Check("keyfile: overwrite replaces", LinkKeyStore.Read(path, out var replaced) == KeyFileState.Ok && replaced?.KeyId == "def456");
            LinkKeyStore.Delete(path);
            Check("keyfile: delete", LinkKeyStore.Read(path, out _) == KeyFileState.Missing);
            Check("keyfile: refuses an unsafe id", Throws<ArgumentException>(() => LinkKeyStore.Write(path, "a b", key)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }

    // 只綁指定網卡：空＝所有網卡（原行為）；只收私有 IPv4；綁 loopback 時只在那個位址上聽、照樣配對連線。
    private static void BindAddressOption()
    {
        Check("bind: empty means all", LinkAddress.TryParseBindAddress("", out var any) && any == null);
        Check("bind: private ok", LinkAddress.TryParseBindAddress(" 192.168.1.20 ", out var lan) && lan!.ToString() == "192.168.1.20");
        Check("bind: public refused", !LinkAddress.TryParseBindAddress("8.8.8.8", out _));
        Check("bind: ipv6 refused", !LinkAddress.TryParseBindAddress("::1", out _));
        Check("bind: junk refused", !LinkAddress.TryParseBindAddress("my-pc", out _));

        var hostEp = new FakeEndpoint();
        var host = new LinkHost(hostEp);
        host.Start(0, IPAddress.Loopback);
        var (client, _) = StartClient(host.Port);
        try
        {
            Pair(host, client);
            Check("bind: pairs and connects on the chosen address", WaitFor(() => host.IsConnected && client.IsConnected));
        }
        finally
        {
            client.Dispose();
            host.Dispose();
        }
    }

    private static (LinkHost Host, FakeEndpoint HostEp, int Port) StartHost(Func<IPAddress?, bool>? allowed = null)
    {
        var ep = new FakeEndpoint();
        var host = new LinkHost(ep, allowed);
        host.Start(0);
        return (host, ep, host.Port);
    }

    private static (LinkClient Client, FakeEndpoint ClientEp) StartClient(int port, FakeEndpoint? reuse = null, Func<IPAddress?, bool>? allowed = null)
    {
        var ep = reuse ?? new FakeEndpoint();
        var client = new LinkClient(ep, new IPEndPoint(IPAddress.Loopback, port), allowed);
        client.Start();
        return (client, ep);
    }

    private static void Pair(LinkHost host, LinkClient client)
    {
        client.RequestPairing();
        if (!WaitFor(() => host.PendingPairing != null && client.PairCode.Length > 0))
            throw new Exception("pairing request did not arrive");
        host.ResolvePairing(true);
    }

    private static void PairingCodesMatchAndKeysAgree()
    {
        var (host, hostEp, port) = StartHost();
        var (client, clientEp) = StartClient(port);
        try
        {
            Check("client starts needing pairing", WaitFor(() => client.State == ClientLinkState.NeedsPairing));
            client.RequestPairing();
            Check("pairing request reaches the host", WaitFor(() => host.PendingPairing != null && client.PairCode.Length > 0));
            Check("both screens show the same code", host.PendingPairing?.Code == client.PairCode && client.PairCode.Length == 6,
                $"{host.PendingPairing?.Code} vs {client.PairCode}");
            host.ResolvePairing(true);
            Check("both keep a key", WaitFor(() => hostEp.PairedKey() != null && clientEp.PairedKey() != null));
            var hk = hostEp.PairedKey();
            var ck = clientEp.PairedKey();
            Check("same key id", hk?.KeyId == ck?.KeyId);
            Check("same key bytes", hk != null && ck != null && hk.Value.Key.AsSpan().SequenceEqual(ck.Value.Key));
            Check("connects after pairing", WaitFor(() => host.IsConnected && client.IsConnected));
            Check("both sides saw Connected", WaitFor(() => hostEp.ConnectedCount == 1 && clientEp.ConnectedCount == 1));
            var keyText = Convert.ToBase64String(ck!.Value.Key);
            var logs = hostEp.AllLines() + "\n" + clientEp.AllLines();
            Check("logs carry no key", !logs.Contains(keyText));
            Check("logs carry no address", !logs.Contains("127.0.0.1"), logs);
        }
        finally
        {
            client.Dispose();
            host.Dispose();
        }
    }

    private static void DeniedPairingStoresNoKey()
    {
        var (host, hostEp, port) = StartHost();
        var (client, clientEp) = StartClient(port);
        try
        {
            client.RequestPairing();
            Check("denied: request arrives", WaitFor(() => host.PendingPairing != null));
            host.ResolvePairing(false);
            Check("denied: client told", WaitFor(() => client.State == ClientLinkState.Rejected && client.Detail == LinkReasons.PairDenied), $"{client.State} [{client.Detail}] {clientEp.AllLines()} / {hostEp.AllLines()}");
            Check("denied: host keeps no key", hostEp.PairedKey() == null);
            Check("denied: client keeps no key", clientEp.PairedKey() == null);
            Check("denied: not connected", !host.IsConnected);
        }
        finally
        {
            client.Dispose();
            host.Dispose();
        }
    }

    // 第二台要求配對後、這台按允許前就離開：允許時不可作廢原本的配對、不可斷掉原本那條連線。
    private static void AbandonedPairingKeepsOldPairing()
    {
        var (host, hostEp, port) = StartHost();
        var (client, _) = StartClient(port);
        try
        {
            Pair(host, client);
            Check("abandoned: first pairing connects", WaitFor(() => host.IsConnected && client.IsConnected));
            var before = hostEp.PairedKey();

            var (second, _) = StartClient(port);
            second.RequestPairing();
            Check("abandoned: second request arrives", WaitFor(() => host.PendingPairing != null && second.PairCode.Length > 0));
            second.Dispose();
            Thread.Sleep(300);
            host.ResolvePairing(true);
            Thread.Sleep(500);

            var after = hostEp.PairedKey();
            Check("abandoned: host keeps the old key", after?.KeyId == before?.KeyId, $"{before?.KeyId} -> {after?.KeyId} {hostEp.AllLines()}");
            Check("abandoned: old connection still up", host.IsConnected && client.IsConnected);
        }
        finally
        {
            client.Dispose();
            host.Dispose();
        }
    }

    private static void WrongKeyIsRefused()
    {
        var (host, hostEp, port) = StartHost();
        hostEp.SavePairedKey("abc123", LinkCrypto.Random(LinkCrypto.KeyBytes));
        try
        {
            var stranger = new FakeEndpoint();
            stranger.SavePairedKey("zzz999", LinkCrypto.Random(LinkCrypto.KeyBytes));
            var (c1, _) = StartClient(port, stranger);
            Check("unknown key id refused", WaitFor(() => c1.State == ClientLinkState.Rejected && c1.Detail == LinkReasons.UnknownKey), c1.Detail);
            c1.Dispose();

            var impostor = new FakeEndpoint();
            impostor.SavePairedKey("abc123", LinkCrypto.Random(LinkCrypto.KeyBytes));
            var (c2, _) = StartClient(port, impostor);
            Check("same id, wrong key refused", WaitFor(() => c2.State == ClientLinkState.Rejected && c2.Detail == LinkReasons.BadHostProof), c2.Detail);
            Check("wrong key never connects", !host.IsConnected && !c2.IsConnected);
            c2.Dispose();
        }
        finally
        {
            host.Dispose();
        }
    }

    private static void ReconnectNeedsNoPairing()
    {
        var (host, _, port) = StartHost();
        var (client, clientEp) = StartClient(port);
        try
        {
            Pair(host, client);
            Check("reconnect: first connection", WaitFor(() => host.IsConnected));
            client.Dispose();
            Check("reconnect: host sees the drop", WaitFor(() => !host.IsConnected));
            var (again, _) = StartClient(port, clientEp);
            Check("reconnect: connects with the saved key", WaitFor(() => host.IsConnected && again.IsConnected));
            Check("reconnect: no pairing asked", host.PendingPairing == null);
            again.Dispose();
        }
        finally
        {
            host.Dispose();
        }
    }

    private static void NonPrivateAddressIsRefused()
    {
        var (host, hostEp, port) = StartHost(_ => false);
        try
        {
            var (client, _) = StartClient(port);
            client.RequestPairing();
            Check("host refuses a non-private source", WaitFor(() => host.LastRefusal == LinkReasons.NotPrivate), host.LastRefusal);
            Check("no pairing request from a refused source", host.PendingPairing == null && hostEp.PairedKey() == null);
            client.Dispose();

            var (blocked, _) = StartClient(port, allowed: _ => false);
            Check("client refuses a non-private target", blocked.State == ClientLinkState.Rejected && blocked.Detail == LinkReasons.NotPrivate, blocked.Detail);
            blocked.Dispose();
        }
        finally
        {
            host.Dispose();
        }
    }

    private static void PrivateAddressRanges()
    {
        foreach (var (text, expected) in new[]
                 {
                     ("10.1.2.3", true), ("172.16.0.1", true), ("172.31.255.255", true), ("172.32.0.1", false),
                     ("172.15.0.1", false), ("192.168.0.5", true), ("192.169.0.5", false), ("8.8.8.8", false),
                     ("127.0.0.1", true), ("::1", true), ("::ffff:192.168.1.2", true), ("2001:db8::1", false),
                 })
            Check($"private {text}", LinkAddress.IsPrivateAddress(IPAddress.Parse(text)) == expected);
        Check("endpoint needs an IPv4", !LinkAddress.TryParseEndpoint("example.com", 1, out _));
        Check("endpoint with port", LinkAddress.TryParseEndpoint("192.168.1.5:5000", 1, out var ep) && ep.Port == 5000);
    }

    private static async Task<byte[]> RawRead(NetworkStream stream)
        => await LinkFrames.ReadAsync(stream, LinkFrames.MaxPreAuthFrame, TimeSpan.FromSeconds(3), CancellationToken.None);

    private static void VersionMismatchIsExplained()
    {
        var (host, _, port) = StartHost();
        try
        {
            using var raw = new TcpClient();
            raw.Connect(IPAddress.Loopback, port);
            var stream = raw.GetStream();
            LinkFrames.WriteAsync(stream, LinkJson.Build("hello", w =>
            {
                w.WriteNumber("v", 99);
                w.WriteString("keyId", "abc");
                w.WriteBase64String("cn", new byte[16]);
            }), CancellationToken.None).GetAwaiter().GetResult();
            var reply = LinkMessage.Parse(RawRead(stream).GetAwaiter().GetResult());
            Check("version: reject", reply.Type == "reject" && reply.Str("why") == LinkReasons.Version);
            Check("version: host says its own version", reply.I32("v") == LinkFrames.ProtocolVersion);
            Check("version: host remembers theirs", WaitFor(() => host.LastRefusal == "version:99"), host.LastRefusal);
        }
        finally
        {
            host.Dispose();
        }
    }

    private static void SessionRejectsReplayAndTamper()
    {
        var longTerm = LinkCrypto.Random(LinkCrypto.KeyBytes);
        var cn = LinkCrypto.Random(16);
        var hn = LinkCrypto.Random(16);
        var wire = new MemoryStream();
        var sender = new LinkSession(wire, LinkSession.SessionKey(longTerm, cn, hn), true);
        var receiver = new LinkSession(new MemoryStream(), LinkSession.SessionKey(longTerm, cn, hn), false);
        sender.SendAsync(LinkJson.Build("ping"), CancellationToken.None).GetAwaiter().GetResult();
        sender.SendAsync(LinkJson.Build("state", w => { w.WriteBoolean("share", true); w.WriteBoolean("send", false); }), CancellationToken.None).GetAwaiter().GetResult();
        var frames = SplitFrames(wire.ToArray());
        Check("session: two frames", frames.Count == 2);
        Check("session: plaintext not on the wire", !Encoding.UTF8.GetString(frames[1]).Contains("share"));
        Check("session: first opens", receiver.Open(frames[0]).Type == "ping");
        Check("session: replay refused", Throws(() => receiver.Open(frames[0]), "bad-mac"));
        var tampered = (byte[]) frames[1].Clone();
        tampered[^1] ^= 1;
        Check("session: tamper refused", Throws(() => receiver.Open(tampered), "bad-mac"));
        Check("session: genuine next one still opens", receiver.Open(frames[1]).Type == "state");

        var mirror = new LinkSession(new MemoryStream(), LinkSession.SessionKey(longTerm, cn, hn), true);
        Check("session: own direction refused (reflection)", Throws(() => mirror.Open(frames[0]), "bad-mac"));
    }

    private static List<byte[]> SplitFrames(byte[] all)
    {
        var result = new List<byte[]>();
        var i = 0;
        while (i + 4 <= all.Length)
        {
            var n = BinaryPrimitives.ReadInt32BigEndian(all.AsSpan(i));
            result.Add(all.AsSpan(i + 4, n).ToArray());
            i += 4 + n;
        }

        return result;
    }

    private static bool Throws(Action action, string code)
    {
        try
        {
            action();
            return false;
        }
        catch (LinkProtocolException e)
        {
            return e.Code == code;
        }
    }

    private static WireMessage Sample(int i, ushort type = (ushort) ChatType.Party, string tellName = "", uint tellWorld = 0)
        => new(Guid.NewGuid(), 1_764_000_000_000 + i, type,
            [WireChunk.OfText(1, "隊友甲", (ushort) ChatType.Party, 0xFF8800FF, null), WireChunk.OfIcon(1, 88)],
            [WireChunk.OfText(2, $"第 {i} 則 hello", null, null, 0x00FF00FF, true), WireChunk.OfText(2, "行一\n行二")],
            tellName, tellWorld);

    private static bool SameMessage(WireMessage a, WireMessage b)
        => a.Id == b.Id && a.UnixMs == b.UnixMs && a.Type == b.Type && a.TellName == b.TellName && a.TellWorld == b.TellWorld
           && a.Sender.SequenceEqual(b.Sender) && a.Content.SequenceEqual(b.Content);

    private static void ChatRoundTripsOverTheLink()
    {
        var (host, hostEp, port) = StartHost();
        var (client, clientEp) = StartClient(port);
        try
        {
            Pair(host, client);
            Check("chat: connected", WaitFor(() => hostEp.Conn != null && clientEp.Conn != null));
            var party = Sample(1);
            var tell = Sample(2, (ushort) ChatType.TellIncoming, "隊友乙", 4028);
            clientEp.Conn!.Post(ChatWire.BuildFrame([ChatWire.Encode(party)!, ChatWire.Encode(tell)!]));
            Check("chat: client to host arrives", WaitFor(() => hostEp.Got.Count == 2));
            var got = hostEp.Got.ToArray();
            Check("chat: text, colours, italic, icon survive", got.Length == 2 && SameMessage(got[0], party));
            Check("chat: tell keeps name and world", got.Length == 2 && SameMessage(got[1], tell) && got[1].TellName == "隊友乙" && got[1].TellWorld == 4028);

            var back = Sample(3, (ushort) ChatType.System);
            hostEp.Conn!.Post(ChatWire.BuildFrame([ChatWire.Encode(back)!]));
            Check("chat: host to client arrives", WaitFor(() => clientEp.Got.Count == 1) && SameMessage(clientEp.Got.ToArray()[0], back));
        }
        finally
        {
            client.Dispose();
            host.Dispose();
        }
    }

    private static WireMessage? ReadBack(byte[] encoded)
    {
        var m = LinkMessage.Parse(ChatWire.BuildFrame([encoded]));
        foreach (var e in m.Array("m", ChatWire.MaxBatch).EnumerateArray())
            return ChatWire.TryRead(e, out _);
        return null;
    }

    private static WireMessage? ReadBackRaw(string json, out string why)
    {
        var m = LinkMessage.Parse(Encoding.UTF8.GetBytes("{\"t\":\"chat\",\"m\":[" + json + "]}"));
        why = string.Empty;
        foreach (var e in m.Array("m", ChatWire.MaxBatch).EnumerateArray())
            return ChatWire.TryRead(e, out why);
        return null;
    }

    private static void WireLimits()
    {
        var ok = Sample(1);
        Check("limits: sample round-trips", ReadBack(ChatWire.Encode(ok)!) is { } r && SameMessage(r, ok));

        var longChunk = ok with { Content = [WireChunk.OfText(2, new string('x', ChatWire.MaxChunkChars + 1))] };
        Check("limits: chunk over the cap dropped", ChatWire.Encode(longChunk) is { } lc && ReadBack(lc) == null);

        var many = Enumerable.Range(0, 5).Select(_ => WireChunk.OfText(2, new string('y', 1900))).ToList();
        var tooMuch = ok with { Content = many };
        var tooMuchEncoded = ChatWire.Encode(tooMuch);
        Check("limits: message over the total cap dropped", tooMuchEncoded == null || ReadBack(tooMuchEncoded) == null);

        var huge = ok with { Content = Enumerable.Range(0, 100).Select(_ => WireChunk.OfText(2, new string('z', 400))).ToList() };
        Check("limits: encode refuses over the byte cap", ChatWire.Encode(huge) == null);

        var id = Guid.NewGuid().ToString("N");
        Check("limits: unknown type", ReadBackRaw($"{{\"id\":\"{id}\",\"at\":1764000000000,\"ty\":200,\"s\":[],\"c\":[]}}", out var why) == null && why == "bad-type");
        Check("limits: icon id cap", ReadBackRaw($"{{\"id\":\"{id}\",\"at\":1764000000000,\"ty\":10,\"s\":[],\"c\":[[1,2,99999]]}}", out _) == null);
        Check("limits: source must be 0..2", ReadBackRaw($"{{\"id\":\"{id}\",\"at\":1764000000000,\"ty\":10,\"s\":[],\"c\":[[0,7,\"a\",null,null,null,0]]}}", out _) == null);
        Check("limits: bad timestamp", ReadBackRaw($"{{\"id\":\"{id}\",\"at\":5,\"ty\":10,\"s\":[],\"c\":[]}}", out _) == null);
        var control = ReadBackRaw($"{{\"id\":\"{id}\",\"at\":1764000000000,\"ty\":10,\"s\":[],\"c\":[[0,2,\"a\\u0007b\\nc\",null,null,null,0]]}}", out _);
        Check("limits: control chars blanked, newline kept", control != null && control.Content[0].Text == "a b\nc", control?.Content[0].Text ?? "null");
        var badName = ReadBackRaw($"{{\"id\":\"{id}\",\"at\":1764000000000,\"ty\":13,\"s\":[],\"c\":[],\"tn\":\"a/li\",\"tw\":4028}}", out _);
        Check("limits: implausible tell name dropped, message kept", badName != null && badName.TellName.Length == 0 && badName.TellWorld == 0);
        Check("limits: battle and craft are not sent by default",
            ChatWire.IsExcludedByDefault(ChatType.Damage) && ChatWire.IsExcludedByDefault(ChatType.Crafting)
            && !ChatWire.IsExcludedByDefault(ChatType.TellIncoming) && !ChatWire.IsExcludedByDefault(ChatType.System));
    }

    private static void ReconnectBackfillIsDeduplicated()
    {
        var (host, hostEp, port) = StartHost();
        var (client, clientEp) = StartClient(port);
        try
        {
            for (var i = 0; i < 3; i++)
                clientEp.Ring.Add(ChatWire.Encode(Sample(i))!);
            Pair(host, client);
            Check("backfill: first connection delivers the ring", WaitFor(() => hostEp.Got.Count == 3));
            client.Dispose();
            Check("backfill: dropped", WaitFor(() => !host.IsConnected));
            clientEp.Ring.Add(ChatWire.Encode(Sample(3))!);
            var (again, _) = StartClient(port, clientEp);
            Check("backfill: reconnected", WaitFor(() => host.IsConnected && hostEp.ConnectedCount == 2));
            Check("backfill: only the new one is added", WaitFor(() => hostEp.Got.Count == 4) && !WaitFor(() => hostEp.Got.Count > 4, 500));
            again.Dispose();
        }
        finally
        {
            host.Dispose();
        }
    }

    private static void RevokeDisconnectsAndRefuses()
    {
        var (host, hostEp, port) = StartHost();
        var (client, _) = StartClient(port);
        try
        {
            Pair(host, client);
            Check("revoke: connected", WaitFor(() => host.IsConnected));
            host.Revoke();
            Check("revoke: host forgot the key", hostEp.PairedKey() == null);
            Check("revoke: client refused next time", WaitFor(() => client.State == ClientLinkState.Rejected && client.Detail == LinkReasons.UnknownKey, 8000), client.Detail);
        }
        finally
        {
            client.Dispose();
            host.Dispose();
        }
    }

    private static void ComposeWhitelist()
    {
        Check("compose: say", RemoteSendRules.Compose("say", " hello ", "", "", out var c1) == null && c1 == "/s hello", c1);
        Check("compose: party", RemoteSendRules.Compose("party", "hi", "", "", out var c2) == null && c2 == "/p hi");
        Check("compose: fc", RemoteSendRules.Compose("fc", "hi", "", "", out var c3) == null && c3 == "/fc hi");
        Check("compose: ls3", RemoteSendRules.Compose("ls3", "hi", "", "", out var c4) == null && c4 == "/l3 hi");
        Check("compose: cwls8", RemoteSendRules.Compose("cwls8", "hi", "", "", out var c5) == null && c5 == "/cwl8 hi");
        Check("compose: novice", RemoteSendRules.Compose("novice", "hi", "", "", out var c6) == null && c6 == "/b hi");
        Check("compose: echo", RemoteSendRules.Compose("echo", "hi", "", "", out var c7) == null && c7 == "/e hi");
        Check("compose: reply", RemoteSendRules.Compose("reply", "hi", "", "", out var c8) == null && c8 == "/r hi");
        Check("compose: tell", RemoteSendRules.Compose("tell", "hi", "隊友乙", "伊弗利特", out var c9) == null && c9 == "/tell 隊友乙@伊弗利特 hi", c9);

        Check("compose: /li as text refused", RemoteSendRules.Compose("party", "/li Limsa", "", "", out _) == "li");
        Check("compose: /li inside text refused", RemoteSendRules.Compose("party", "go /li now", "", "", out _) == "li");
        Check("compose: /LI any case refused", RemoteSendRules.Compose("say", "x /LIfestream", "", "", out _) == "li");
        Check("compose: other command refused", RemoteSendRules.Compose("party", "/teleport", "", "", out _) == "command");
        Check("compose: slash after spaces refused", RemoteSendRules.Compose("party", "   /gearset change 1", "", "", out _) == "command");
        Check("compose: unknown channel refused", RemoteSendRules.Compose("teleport", "hi", "", "", out _) == "channel");
        Check("compose: raw prefix as channel refused", RemoteSendRules.Compose("/p", "hi", "", "", out _) == "channel");
        Check("compose: empty refused", RemoteSendRules.Compose("say", "   ", "", "", out _) == "empty");
        Check("compose: control refused", RemoteSendRules.Compose("say", "a\nb", "", "", out _) == "control");
        Check("compose: too long refused", RemoteSendRules.Compose("say", new string('字', 200), "", "", out _) == "too-long");
        Check("compose: tell without target refused", RemoteSendRules.Compose("tell", "hi", "", "", out _) == "no-target");
        Check("compose: tell with unknown world refused", RemoteSendRules.Compose("tell", "hi", "隊友乙", "", out _) == "no-target");
        Check("compose: tell name with @ refused", RemoteSendRules.Compose("tell", "hi", "a@b", "伊弗利特", out _) == "no-target");
        Check("compose: plain text without slash allowed", RemoteSendRules.Compose("say", "1/2 price", "", "", out var c10) == null && c10 == "/s 1/2 price");
    }

    private static void ParseInputFromThisComputer()
    {
        uint World(string name) => name == "伊弗利特" ? 4028u : 0u;
        Check("parse: picked channel", RemoteSendRules.ParseInput("hello", "party", "", 0, World, 1, out var r1) == null && r1.Channel == "party" && r1.Text == "hello");
        Check("parse: /p switches channel", RemoteSendRules.ParseInput("/p hi there", "say", "", 0, World, 2, out var r2) == null && r2.Channel == "party" && r2.Text == "hi there");
        Check("parse: TC alias /隊", RemoteSendRules.ParseInput("/隊 hi", "say", "", 0, World, 3, out var r3) == null && r3.Channel == "party");
        Check("parse: /cwl2", RemoteSendRules.ParseInput("/CWL2 hi", "say", "", 0, World, 4, out var r4) == null && r4.Channel == "cwls2");
        Check("parse: /t Name@World", RemoteSendRules.ParseInput("/t 隊友乙@伊弗利特 hi", "say", "", 0, World, 5, out var r5) == null
                                         && r5.Channel == "tell" && r5.TellName == "隊友乙" && r5.TellWorld == 4028 && r5.Text == "hi");
        Check("parse: /t unknown world", RemoteSendRules.ParseInput("/t 隊友乙@不存在 hi", "say", "", 0, World, 6, out _) == "no-target");
        Check("parse: picked tell target", RemoteSendRules.ParseInput("hi", "tell", "隊友乙", 4028, World, 7, out var r7) == null && r7.TellName == "隊友乙");
        Check("parse: /r", RemoteSendRules.ParseInput("/r ok", "say", "", 0, World, 8, out var r8) == null && r8.Channel == "reply");
        Check("parse: /li refused", RemoteSendRules.ParseInput("/li limsa", "say", "", 0, World, 9, out _) == "li");
        Check("parse: /lifestream refused", RemoteSendRules.ParseInput("/lifestream", "say", "", 0, World, 10, out _) == "li");
        Check("parse: /p /li refused", RemoteSendRules.ParseInput("/p /li limsa", "say", "", 0, World, 11, out _) == "li");
        Check("parse: other command refused", RemoteSendRules.ParseInput("/tp limsa", "say", "", 0, World, 12, out _) == "command");
        Check("parse: /l (no number) refused", RemoteSendRules.ParseInput("/l hi", "say", "", 0, World, 13, out _) == "command");
        Check("parse: no pick, plain text", RemoteSendRules.ParseInput("hi", "", "", 0, World, 14, out _) == "channel");
        Check("parse: keeps the id", RemoteSendRules.ParseInput("hi", "say", "", 0, World, 42, out var r15) == null && r15.Id == 42);
    }

    private static void SendQueueAndRateGateThrottle()
    {
        var q = new SendQueue<int>(5, TimeSpan.FromSeconds(1));
        for (var i = 0; i < 5; i++)
            Check($"queue: slot {i}", q.TryEnqueue(i));
        Check("queue: sixth refused", !q.TryEnqueue(5));
        var t0 = TimeSpan.FromSeconds(100).Ticks;
        Check("queue: first goes now", q.TryDequeue(t0, out var a) && a == 0);
        Check("queue: not twice within a second", !q.TryDequeue(t0 + TimeSpan.FromMilliseconds(500).Ticks, out _));
        Check("queue: next after a second", q.TryDequeue(t0 + TimeSpan.FromSeconds(1).Ticks, out var b) && b == 1);

        var gate = new RateGate(20, 40);
        var taken = 0;
        for (var i = 0; i < 100; i++)
            taken += gate.TryTake(t0) ? 1 : 0;
        Check("rate: burst is the cap", taken == 40, taken.ToString());
        var later = 0;
        for (var i = 0; i < 100; i++)
            later += gate.TryTake(t0 + TimeSpan.FromMilliseconds(500).Ticks) ? 1 : 0;
        Check("rate: refills per second", later == 10, later.ToString());
    }

    private static void DisposeLeavesNothingListening()
    {
        var (host, _, port) = StartHost();
        host.Dispose();
        using var probe = new TcpClient();
        var refused = false;
        try
        {
            probe.Connect(IPAddress.Loopback, port);
        }
        catch (SocketException)
        {
            refused = true;
        }

        Check("dispose: port closed", refused);
    }
}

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
        Run(nameof(CommitmentDefeatsCodeGrinding), CommitmentDefeatsCodeGrinding);
        Run(nameof(CodeOnlyAfterRevealAndMismatchAborts), CodeOnlyAfterRevealAndMismatchAborts);
        Run(nameof(OldPairRequestGetsVersionError), OldPairRequestGetsVersionError);
        Run(nameof(NewClientAgainstOldHostIsExplained), NewClientAgainstOldHostIsExplained);
        Run(nameof(TypedLineWhitelist), TypedLineWhitelist);
        Run(nameof(WrongJsonTypesAreRefusedNotThrown), WrongJsonTypesAreRefusedNotThrown);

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

    // 欄位型別不對、字串解不開：單則訊息回 null（不斷線）；握手與控制訊息擲 bad-field，不漏成別種例外。
    private static void WrongJsonTypesAreRefusedNotThrown()
    {
        const string Good = """{"id":"0123456789abcdef0123456789abcdef","at":1767225600000,"ty":10,"s":[],"c":[[0,0,"hi",null,null,null,0]],"tn":"Alpha Beta","tw":4030}""";
        Check("types: baseline is accepted", TryReadJson(Good) == "read", TryReadJson(Good));
        foreach (var (name, from, to) in new[]
                 {
                     ("at text", "1767225600000", "\"x\""),
                     ("ty text", "\"ty\":10", "\"ty\":\"10\""),
                     ("tw null", "4030", "null"),
                     ("kind text", "[0,0,", "[\"0\",0,"),
                     ("source null", "[0,0,", "[0,null,"),
                     ("fallback text", "\"hi\",null", "\"hi\",\"1\""),
                     ("colour object", "null,null,0]", "null,{},0]"),
                     ("italic bool", "null,0]", "null,true]"),
                     ("icon text", "[0,0,\"hi\",null,null,null,0]", "[1,0,\"5\"]"),
                     ("text with half a surrogate", "\"hi\"", "\"@ud800\""),
                     ("name with half a surrogate", "Alpha Beta", "@ud800"),
                     ("id with half a surrogate", "0123456789abcdef0123456789abcdef", "@ud800"),
                 })
        {
            var json = Good.Replace(from, to.Replace('@', (char) 92));
            Check("types: " + name, json != Good && TryReadJson(json) == "null", TryReadJson(json));
        }

        var message = LinkMessage.Parse(Encoding.ASCII.GetBytes("{\"t\":\"send-req\",\"id\":\"1\",\"tw\":true,\"ch\":\"@ud800\"}".Replace('@', (char) 92)));
        Check("types: I32 on text", Throws<LinkProtocolException>(() => message.I32("id")));
        Check("types: I64 on bool", Throws<LinkProtocolException>(() => message.I64("tw")));
        Check("types: Str with half a surrogate", Throws<LinkProtocolException>(() => message.Str("ch")));
        Check("types: frame type with half a surrogate",
            Throws<LinkProtocolException>(() => LinkMessage.Parse(Encoding.ASCII.GetBytes("{\"t\":\"@ud800\"}".Replace('@', (char) 92)))));
    }

    private static string TryReadJson(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return ChatWire.TryRead(doc.RootElement, out _) == null ? "null" : "read";
        }
        catch (Exception e)
        {
            return e.GetType().Name;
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

    // 小位數版本（代碼只取 2 位數，碰中機率 1/100）模擬主動中間人 M，夾在連線端 I 與主機 H 中間：
    // 沒有承諾時 M 先看到 I 的值，再磨自己給 I 的亂數讓兩邊代碼一樣＝幾乎必中；
    // 有承諾時 M 對兩邊的值都得在看到對方的值之前定下，事後改揭露會被 CommitMatches 擋，只剩瞎猜的 1/100。
    private static void CommitmentDefeatsCodeGrinding()
    {
        const uint Mod = 100;
        const int Trials = 3000;
        const int Grind = 500;
        static byte[] Pub() => LinkCrypto.Random(65);
        static byte[] Nonce() => LinkCrypto.Random(LinkCrypto.NonceBytes);

        var oldWins = 0;
        for (var t = 0; t < Trials; t++)
        {
            var (pubI, nI, pubH, nH, pubM, nMh) = (Pub(), Nonce(), Pub(), Nonce(), Pub(), Nonce());
            var codeH = LinkCrypto.PairingCodeValue(pubM, pubH, nMh, nH, Mod);
            for (var g = 0; g < Grind; g++)
            {
                if (LinkCrypto.PairingCodeValue(pubI, pubM, nI, Nonce(), Mod) == codeH)
                {
                    oldWins++;
                    break;
                }
            }
        }

        var newWins = 0;
        for (var t = 0; t < Trials; t++)
        {
            var (pubI, nI) = (Pub(), Nonce());
            _ = LinkCrypto.PairingCommit(pubI, nI);
            var (pubM1, nM1) = (Pub(), Nonce());
            var commitM = LinkCrypto.PairingCommit(pubM1, nM1);
            var (pubH, nH) = (Pub(), Nonce());
            var (pubM2, nM2) = (Pub(), Nonce());
            var codeI = LinkCrypto.PairingCodeValue(pubI, pubM2, nI, nM2, Mod);
            for (var g = 0; g < Grind; g++)
            {
                var (pub, n) = g == 0 ? (pubM1, nM1) : (Pub(), Nonce());
                if (!LinkCrypto.CommitMatches(commitM, pub, n))
                    continue;
                if (LinkCrypto.PairingCodeValue(pub, pubH, n, nH, Mod) == codeI)
                {
                    newWins++;
                    break;
                }
            }
        }

        Console.WriteLine($"mitm (2-digit code): no commitment {oldWins}/{Trials}, with commitment {newWins}/{Trials}");
        Check("mitm: without a commitment grinding nearly always wins", oldWins >= Trials * 95 / 100, $"{oldWins}");
        Check("mitm: with a commitment only a blind guess is left", newWins <= Trials * 3 / 100, $"{newWins}");
    }

    private static Task SendRaw(NetworkStream stream, string type, Action<System.Text.Json.Utf8JsonWriter> body)
        => LinkFrames.WriteAsync(stream, LinkJson.Build(type, body), CancellationToken.None);

    // 主機收到承諾後不顯示代碼；揭露驗過才顯示。揭露和承諾不符＝回 pair-commit 拒絕、不出現配對請求、不存金鑰。
    private static void CodeOnlyAfterRevealAndMismatchAborts()
    {
        var (host, hostEp, port) = StartHost();
        try
        {
            using var ecdh = LinkCrypto.NewEphemeral();
            var pub = ecdh.ExportSubjectPublicKeyInfo();
            var cn = LinkCrypto.Random(LinkCrypto.NonceBytes);

            using (var honest = new TcpClient())
            {
                honest.Connect(IPAddress.Loopback, port);
                var stream = honest.GetStream();
                SendRaw(stream, "pair", w =>
                {
                    w.WriteNumber("v", LinkFrames.ProtocolVersion);
                    w.WriteBase64String("c", LinkCrypto.PairingCommit(pub, cn));
                }).GetAwaiter().GetResult();
                var wait = LinkMessage.Parse(RawRead(stream).GetAwaiter().GetResult());
                Check("commit: host answers with pair-wait", wait.Type == "pair-wait");
                Thread.Sleep(300);
                Check("commit: no code shown before the reveal", host.PendingPairing == null);
                SendRaw(stream, "pair-reveal", w =>
                {
                    w.WriteBase64String("pub", pub);
                    w.WriteBase64String("cn", cn);
                }).GetAwaiter().GetResult();
                Check("commit: matching reveal shows the code", WaitFor(() => host.PendingPairing != null));
                var expected = LinkCrypto.PairingCode(pub, wait.Bytes("pub", 32, 256), cn, wait.Bytes("hn", 16, 16));
                Check("commit: host code is computed from the revealed values", host.PendingPairing?.Code == expected);
                host.ResolvePairing(false);
                Check("commit: cleared after deny", WaitFor(() => host.PendingPairing == null));
            }

            using (var cheat = new TcpClient())
            {
                cheat.Connect(IPAddress.Loopback, port);
                var stream = cheat.GetStream();
                SendRaw(stream, "pair", w =>
                {
                    w.WriteNumber("v", LinkFrames.ProtocolVersion);
                    w.WriteBase64String("c", LinkCrypto.PairingCommit(pub, cn));
                }).GetAwaiter().GetResult();
                _ = RawRead(stream).GetAwaiter().GetResult();
                var other = LinkCrypto.Random(LinkCrypto.NonceBytes);
                SendRaw(stream, "pair-reveal", w =>
                {
                    w.WriteBase64String("pub", pub);
                    w.WriteBase64String("cn", other);
                }).GetAwaiter().GetResult();
                var reply = LinkMessage.Parse(RawRead(stream).GetAwaiter().GetResult());
                Check("commit: mismatch is rejected", reply.Type == "reject" && reply.Str("why") == LinkReasons.PairCommit, reply.Type);
                Check("commit: host remembers why", WaitFor(() => host.LastRefusal == LinkReasons.PairCommit), host.LastRefusal);
                Check("commit: no pairing request, no key", host.PendingPairing == null && hostEp.PairedKey() == null);
                Check("commit: host log says so", hostEp.AllLines().Contains("承諾不符"));
            }
        }
        finally
        {
            host.Dispose();
        }
    }

    // 舊版連線端（協定 1：第一則就送 pub／cn）對新主機：拒絕並說出兩邊版本，主機記下對方的版本。
    private static void OldPairRequestGetsVersionError()
    {
        var (host, hostEp, port) = StartHost();
        try
        {
            using var raw = new TcpClient();
            raw.Connect(IPAddress.Loopback, port);
            var stream = raw.GetStream();
            SendRaw(stream, "pair", w =>
            {
                w.WriteNumber("v", 1);
                w.WriteBase64String("pub", LinkCrypto.Random(91));
                w.WriteBase64String("cn", LinkCrypto.Random(16));
            }).GetAwaiter().GetResult();
            var reply = LinkMessage.Parse(RawRead(stream).GetAwaiter().GetResult());
            Check("old client: rejected for version", reply.Type == "reject" && reply.Str("why") == LinkReasons.Version);
            Check("old client: told the host's version", reply.I32("v") == LinkFrames.ProtocolVersion && LinkFrames.ProtocolVersion == 2);
            Check("old client: host shows version:1", WaitFor(() => host.LastRefusal == "version:1"), host.LastRefusal);
            Check("old client: host log asks to update both", hostEp.AllLines().Contains("請兩台都更新"));
            Check("old client: no pairing request", host.PendingPairing == null);
        }
        finally
        {
            host.Dispose();
        }
    }

    // 新版連線端對舊主機（協定 1 只會回「版本不同」）：配對與一般連線兩條路都停在 Rejected「version:1」並寫明要兩台都更新。
    private static void NewClientAgainstOldHostIsExplained()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint) listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var oldHost = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var socket = await listener.AcceptTcpClientAsync(stop.Token);
                var stream = socket.GetStream();
                _ = await LinkFrames.ReadAsync(stream, LinkFrames.MaxPreAuthFrame, TimeSpan.FromSeconds(3), CancellationToken.None);
                await LinkFrames.WriteAsync(stream, LinkJson.Build("reject", w =>
                {
                    w.WriteString("why", LinkReasons.Version);
                    w.WriteNumber("v", 1);
                }), CancellationToken.None);
            }
        });
        try
        {
            var (pairing, pairingEp) = StartClient(port);
            pairing.RequestPairing();
            Check("old host: pairing stops on version", WaitFor(() => pairing.State == ClientLinkState.Rejected && pairing.Detail == "version:1"), $"{pairing.State} {pairing.Detail}");
            Check("old host: pairing log asks to update both", pairingEp.AllLines().Contains("請兩台都更新"));
            pairing.Dispose();

            var paired = new FakeEndpoint();
            paired.SavePairedKey("abc123", LinkCrypto.Random(LinkCrypto.KeyBytes));
            var (hello, helloEp) = StartClient(port, paired);
            Check("old host: hello stops on version", WaitFor(() => hello.State == ClientLinkState.Rejected && hello.Detail == "version:1"), $"{hello.State} {hello.Detail}");
            Check("old host: hello log asks to update both", helloEp.AllLines().Contains("請兩台都更新"));
            hello.Dispose();
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try
            {
                oldHost.Wait(2000);
            }
            catch
            {
                // 收掉假主機。
            }
        }
    }

    // 網頁介面 /send 用的整行檢查：和代送同一套（一般聊天、白名單頻道指令可以；其他斜線指令、/li、控制字元不行）。
    private static void TypedLineWhitelist()
    {
        foreach (var (line, expected) in new (string, string?)[]
                 {
                     ("hello", null), ("  大家好  ", null), ("/p 打完了", null), ("/fc 公會集合", null), ("/l3 hi", null),
                     ("/cwl2 hi", null), ("/t 隊友甲@伊弗利特 你好", null), ("/r ok", null), ("/p", null), ("/小隊頻道 hi", null),
                     ("/E echo", null),
                     ("/li", "li"), ("/li 伊弗利特", "li"), ("/LI", "li"), ("/lifestream", "li"),
                     ("/p go /li", "li"), ("hello /li", "li"),
                     ("/logout", "command"), ("/shutdown", "command"), ("/xllog", "command"), ("/gaction 衝刺", "command"),
                     ("/p /dance", "command"), ("/ac 衝刺", "command"),
                     ("", "empty"), ("   ", "empty"), ("hi" + (char) 7, "control"), ("/p a" + (char) 0 + "b", "control"),
                 })
        {
            var actual = RemoteSendRules.CheckTypedLine(line);
            Check($"typed line [{line.Replace((char) 7, '?').Replace((char) 0, '?')}]", actual == expected, actual ?? "null");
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

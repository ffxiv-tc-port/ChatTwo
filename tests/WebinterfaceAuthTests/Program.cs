using ChatTwo.Util;

// 離線測試：網頁介面密碼（WebinterfaceUtil.IsUsablePassword／EnsureUsablePassword／VerifyAuthCode）與 30 天登入（SessionKey／AddSession／IsSessionValid／SessionCookie）。
// 執行：dotnet run -c Release --project tests/WebinterfaceAuthTests/WebinterfaceAuthTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。
// 校準：改前的比對（authcode == null || authcode != password 就拒絕）在「空密碼＋空登入碼」上必須被判為放行。

internal static class Program
{
    private static int failures;
    private static int passes;

    private static int Main()
    {
        Run(nameof(EmptyPasswordNeverAuthenticates), EmptyPasswordNeverAuthenticates);
        Run(nameof(EmptyAuthCodeAlwaysRejected), EmptyAuthCodeAlwaysRejected);
        Run(nameof(EmptyPasswordIsRegenerated), EmptyPasswordIsRegenerated);
        Run(nameof(RegeneratedPasswordWorks), RegeneratedPasswordWorks);
        Run(nameof(NormalPasswordUnchanged), NormalPasswordUnchanged);
        Run(nameof(ComparisonIsStillExact), ComparisonIsStillExact);
        Run(nameof(CalibrationOldCheckLetEmptyIn), CalibrationOldCheckLetEmptyIn);
        Run(nameof(SessionValidWithinLifetime), SessionValidWithinLifetime);
        Run(nameof(SessionExpiresAfterLifetime), SessionExpiresAfterLifetime);
        Run(nameof(NewPasswordInvalidatesSessions), NewPasswordInvalidatesSessions);
        Run(nameof(StoredKeyIsNotTheToken), StoredKeyIsNotTheToken);
        Run(nameof(AddSessionPrunesExpiredAndCopies), AddSessionPrunesExpiredAndCopies);
        Run(nameof(SessionCookieAttributes), SessionCookieAttributes);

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
        catch (Exception e)
        {
            failures++;
            Console.WriteLine($"FAIL {name}: {e.Message}");
        }
    }

    private static void Assert(bool condition, string what)
    {
        if (!condition)
            throw new Exception(what);
    }

    private static readonly string?[] Blank = [null, "", " ", "\t", "  \r\n "];

    private static void EmptyPasswordNeverAuthenticates()
    {
        foreach (var password in Blank)
        foreach (var code in Blank.Append("0000000000"))
            Assert(!WebinterfaceUtil.VerifyAuthCode(code, password), $"password '{password}' let code '{code}' in");
    }

    private static void EmptyAuthCodeAlwaysRejected()
    {
        foreach (var code in Blank)
            Assert(!WebinterfaceUtil.VerifyAuthCode(code, "1234567890"), $"code '{code}' accepted");
    }

    private static void EmptyPasswordIsRegenerated()
    {
        foreach (var password in Blank)
        {
            var next = WebinterfaceUtil.EnsureUsablePassword(password, out var regenerated);
            Assert(regenerated, $"'{password}' not regenerated");
            Assert(next.Length == 10 && next.All(char.IsAsciiDigit), $"regenerated '{next}' is not 10 digits");
        }
    }

    private static void RegeneratedPasswordWorks()
    {
        var next = WebinterfaceUtil.EnsureUsablePassword("", out _);
        Assert(WebinterfaceUtil.VerifyAuthCode(next, next), "new password rejected");
        Assert(!WebinterfaceUtil.VerifyAuthCode("", next), "empty code accepted against new password");
    }

    private static void NormalPasswordUnchanged()
    {
        var kept = WebinterfaceUtil.EnsureUsablePassword("1234567890", out var regenerated);
        Assert(!regenerated && kept == "1234567890", "usable password was replaced");
        Assert(WebinterfaceUtil.VerifyAuthCode("1234567890", "1234567890"), "correct code rejected");
        Assert(!WebinterfaceUtil.VerifyAuthCode("1234567891", "1234567890"), "wrong code accepted");
        Assert(!WebinterfaceUtil.VerifyAuthCode("12345", "1234567890"), "prefix accepted");
    }

    private static void ComparisonIsStillExact()
    {
        Assert(!WebinterfaceUtil.VerifyAuthCode(" 1234567890", "1234567890"), "leading space accepted");
        Assert(!WebinterfaceUtil.VerifyAuthCode("abc", "ABC"), "case-insensitive match");
        Assert(WebinterfaceUtil.VerifyAuthCode("密碼abc", "密碼abc"), "non-ASCII password rejected");
    }

    private static void CalibrationOldCheckLetEmptyIn()
    {
        static bool OldAccepts(string? code, string password) => !(code == null || code != password);
        Assert(OldAccepts("", ""), "calibration: old check should have accepted an empty code for an empty password");
        Assert(!WebinterfaceUtil.VerifyAuthCode("", ""), "new check accepted it");
    }

    private const long Now = 1_800_000_000_000;
    private static readonly long Lifetime = (long) WebinterfaceUtil.SessionLifetime.TotalMilliseconds;

    private static Dictionary<string, long> Login(string token, string password, long now)
        => WebinterfaceUtil.AddSession(new Dictionary<string, long>(), WebinterfaceUtil.SessionKey(token, password), now + Lifetime, now);

    private static void SessionValidWithinLifetime()
    {
        var sessions = Login("ABCDEF0123", "1234567890", Now);
        Assert(WebinterfaceUtil.IsSessionValid(sessions, "ABCDEF0123", "1234567890", Now), "fresh login rejected");
        Assert(WebinterfaceUtil.IsSessionValid(sessions, "ABCDEF0123", "1234567890", Now + Lifetime - 1), "rejected one ms before 30 days");
        Assert(Lifetime == 30L * 24 * 3600 * 1000, "lifetime is not 30 days");
        Assert(!WebinterfaceUtil.IsSessionValid(sessions, "ABCDEF0124", "1234567890", Now), "other token accepted");
        Assert(!WebinterfaceUtil.IsSessionValid(sessions, "", "1234567890", Now), "empty token accepted");
        Assert(!WebinterfaceUtil.IsSessionValid(sessions, null, "1234567890", Now), "null token accepted");
    }

    private static void SessionExpiresAfterLifetime()
    {
        var sessions = Login("ABCDEF0123", "1234567890", Now);
        Assert(!WebinterfaceUtil.IsSessionValid(sessions, "ABCDEF0123", "1234567890", Now + Lifetime), "accepted at 30 days");
    }

    private static void NewPasswordInvalidatesSessions()
    {
        var sessions = Login("ABCDEF0123", "1234567890", Now);
        Assert(!WebinterfaceUtil.IsSessionValid(sessions, "ABCDEF0123", "1234567891", Now), "old login survived a new password");
        foreach (var blank in Blank)
            Assert(!WebinterfaceUtil.IsSessionValid(sessions, "ABCDEF0123", blank, Now), "blank password accepted a login");
    }

    private static void StoredKeyIsNotTheToken()
    {
        var key = WebinterfaceUtil.SessionKey("ABCDEF0123", "1234567890");
        Assert(!key.Contains("ABCDEF0123"), "token stored in the clear");
        Assert(key.Length == 64, "not an HMAC-SHA256 hex string");
        Assert(key == WebinterfaceUtil.SessionKey("ABCDEF0123", "1234567890"), "key is not stable");
    }

    private static void AddSessionPrunesExpiredAndCopies()
    {
        var first = Login("OLD", "1234567890", Now);
        var second = WebinterfaceUtil.AddSession(first, WebinterfaceUtil.SessionKey("NEW", "1234567890"), Now + Lifetime + Lifetime, Now + Lifetime);
        Assert(first.Count == 1, "input changed in place");
        Assert(second.Count == 1, "expired login kept");
        Assert(WebinterfaceUtil.IsSessionValid(second, "NEW", "1234567890", Now + Lifetime), "new login missing");
    }

    private static void SessionCookieAttributes()
    {
        var cookie = WebinterfaceUtil.SessionCookie("ABCDEF0123");
        Assert(cookie.StartsWith("ChatTwo-token=ABCDEF0123;"), "cookie name or value changed");
        Assert(cookie.Contains("; Max-Age=2592000"), "not 30 days");
        Assert(cookie.Contains("; HttpOnly"), "no HttpOnly");
        Assert(cookie.Contains("; SameSite=Lax"), "no SameSite");
        Assert(cookie.Contains("; Path=/"), "no Path");
    }
}

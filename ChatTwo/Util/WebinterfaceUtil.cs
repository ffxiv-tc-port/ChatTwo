using System.Security.Cryptography;
using System.Text;

namespace ChatTwo.Util;

// Both values guard the web interface, which can send chat commands, so they come from the
// cryptographic generator. Only newly generated values change: a stored password or token stays.
public static class WebinterfaceUtil
{
    // Digits only so it stays easy to type on a phone; 10 of them instead of 5, against online guessing.
    private const int AuthCodeDigits = 10;

    public static string GenerateSimpleAuthCode()
    {
        return string.Create(AuthCodeDigits, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = (char) ('0' + RandomNumberGenerator.GetInt32(10));
        });
    }

    public static string GenerateSimpleToken()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(15));
    }

    /// <summary>null、空字串、只有空白字元的密碼等於沒設：啟動前一律重產，登入時一律不放行。</summary>
    public static bool IsUsablePassword(string? password) => !string.IsNullOrWhiteSpace(password);

    /// <summary>密碼不能用時換一組新的（<paramref name="regenerated"/>＝true）；能用就原樣回傳。</summary>
    public static string EnsureUsablePassword(string? current, out bool regenerated)
    {
        regenerated = !IsUsablePassword(current);
        return regenerated ? GenerateSimpleAuthCode() : current!;
    }

    /// <summary>
    /// 登入碼比對：任一邊不能用就拒絕；兩邊先各自雜湊再固定時間比較，比對時間不隨內容或長度變化。
    /// 其餘照舊逐字比（不修剪空白、不忽略大小寫）。
    /// </summary>
    public static bool VerifyAuthCode(string? supplied, string? expected)
    {
        if (!IsUsablePassword(supplied) || !IsUsablePassword(expected))
            return false;

        Span<byte> a = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> b = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(supplied!), a);
        SHA256.HashData(Encoding.UTF8.GetBytes(expected!), b);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public const string SessionCookieName = "ChatTwo-token";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// 存進設定檔的是這個值，不是登入權杖本身。以密碼為金鑰：換了密碼，所有舊權杖就算還在也對不上。
    /// </summary>
    public static string SessionKey(string token, string password)
        => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(token)));

    /// <summary>回傳新的一份（呼叫端換參考）：去掉已過期的、加上這一筆。</summary>
    public static Dictionary<string, long> AddSession(IReadOnlyDictionary<string, long> sessions, string key, long expiresAtMs, long nowMs)
    {
        var next = new Dictionary<string, long>();
        foreach (var (k, expires) in sessions)
        {
            if (expires > nowMs)
                next[k] = expires;
        }

        next[key] = expiresAtMs;
        return next;
    }

    public static bool IsSessionValid(IReadOnlyDictionary<string, long> sessions, string? token, string? password, long nowMs)
    {
        if (string.IsNullOrEmpty(token) || !IsUsablePassword(password))
            return false;

        return sessions.TryGetValue(SessionKey(token, password!), out var expires) && expires > nowMs;
    }

    // Lax, not Strict: the page is usually opened from a QR code, bookmark or another app, and a Strict cookie can be
    // withheld on that first load. Everything that acts is a POST, which Lax never sends cross-site. No Secure: plain http.
    public static string SessionCookie(string token)
        => $"{SessionCookieName}={token}; Max-Age={(long) SessionLifetime.TotalSeconds}; Path=/; HttpOnly; SameSite=Lax";
}
using ChatTwo.Util;

// 離線測試：網頁介面密碼（WebinterfaceUtil.IsUsablePassword／EnsureUsablePassword／VerifyAuthCode）。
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
}

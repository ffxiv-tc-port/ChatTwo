using System.Security.Cryptography;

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
}
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ChatTwo.Link;

// 本檔契約：不引用 Dalamud（離線測試直接編它）。配對金鑰另存一個檔，內容用 Windows DPAPI（目前使用者範圍）加密：
// 同一個 Windows 帳號才解得開，檔案被拷到別台或別的帳號＝讀不出來（要重新配對）。
// 寫入一律先寫暫存檔、讀回解開比對無誤才換上，失敗就擲：呼叫端決定要不要保留舊值。

internal enum KeyFileState
{
    Missing,
    Ok,
    Unreadable,
}

internal static class LinkKeyStore
{
    internal const string FileName = "link-key.dat";
    private const byte FormatVersion = 1;
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("ChatTwo.LinkKey.v1");

    internal static byte[] Seal(string keyId, byte[] key)
    {
        if (!LinkAddress.IsSafeId(keyId) || key.Length != LinkCrypto.KeyBytes)
            throw new ArgumentException("bad key");
        var id = Encoding.ASCII.GetBytes(keyId);
        var plain = new byte[2 + id.Length + key.Length];
        try
        {
            plain[0] = FormatVersion;
            plain[1] = (byte) id.Length;
            id.CopyTo(plain, 2);
            key.CopyTo(plain, 2 + id.Length);
            return Dpapi.Protect(plain, Entropy);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>解不開或格式不對回 null（不擲）。</summary>
    internal static (string KeyId, byte[] Key)? Open(byte[] sealedBytes)
    {
        byte[] plain;
        try
        {
            plain = Dpapi.Unprotect(sealedBytes, Entropy);
        }
        catch (Win32Exception)
        {
            return null;
        }

        try
        {
            if (plain.Length < 2 || plain[0] != FormatVersion || plain.Length != 2 + plain[1] + LinkCrypto.KeyBytes)
                return null;
            var keyId = Encoding.ASCII.GetString(plain, 2, plain[1]);
            if (!LinkAddress.IsSafeId(keyId))
                return null;
            return (keyId, plain.AsSpan(2 + plain[1], LinkCrypto.KeyBytes).ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static KeyFileState Read(string path, out (string KeyId, byte[] Key)? key)
    {
        key = null;
        if (!File.Exists(path))
            return KeyFileState.Missing;
        try
        {
            key = Open(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return KeyFileState.Unreadable;
        }

        return key == null ? KeyFileState.Unreadable : KeyFileState.Ok;
    }

    /// <summary>寫入並讀回驗證；任何一步失敗就擲，原本的檔不動。</summary>
    internal static void Write(string path, string keyId, byte[] key)
    {
        var blob = Seal(keyId, key);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, blob);
        var back = Open(File.ReadAllBytes(temp));
        if (back is not { } k || k.KeyId != keyId || !CryptographicOperations.FixedTimeEquals(k.Key, key))
        {
            TryDelete(temp);
            throw new IOException("key file did not read back");
        }

        CryptographicOperations.ZeroMemory(k.Key);
        File.Move(temp, path, true);
    }

    internal static void Delete(string path)
    {
        File.Delete(path);
        TryDelete(path + ".tmp");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // 暫存檔留著不影響讀取：讀的永遠是正式檔名。
        }
    }
}

/// <summary>crypt32 的 CryptProtectData／CryptUnprotectData（目前使用者範圍、不跳任何視窗）。</summary>
internal static class Dpapi
{
    private const int UiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    internal static byte[] Protect(byte[] plain, byte[] entropy) => Run(plain, entropy, true);

    internal static byte[] Unprotect(byte[] sealedBytes, byte[] entropy) => Run(sealedBytes, entropy, false);

    private static byte[] Run(byte[] input, byte[] entropy, bool protect)
    {
        var inBlob = Alloc(input);
        var entropyBlob = Alloc(entropy);
        var outBlob = default(DataBlob);
        try
        {
            var ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out outBlob);
            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var result = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, result, 0, outBlob.Size);
            return result;
        }
        finally
        {
            Free(inBlob, input.Length);
            Free(entropyBlob, entropy.Length);
            if (outBlob.Data != IntPtr.Zero)
            {
                if (!protect)
                    Marshal.Copy(new byte[outBlob.Size], 0, outBlob.Data, outBlob.Size);
                LocalFree(outBlob.Data);
            }
        }
    }

    private static DataBlob Alloc(byte[] bytes)
    {
        var blob = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(Math.Max(1, bytes.Length)) };
        Marshal.Copy(bytes, 0, blob.Data, bytes.Length);
        return blob;
    }

    private static void Free(DataBlob blob, int length)
    {
        Marshal.Copy(new byte[length], 0, blob.Data, length);
        Marshal.FreeHGlobal(blob.Data);
    }
}

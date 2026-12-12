using System.Security.Cryptography;
using System.Text;

namespace Sts2LanConnect.Scripts;

// The passphrase and derived key are never persisted. The random salt, nonce,
// tag and ciphertext are the only fields stored in ModStorage.
internal sealed class RoomCodeEnvelope : IDisposable
{
    internal const int MaxText = 64 * 1024;
    private static readonly byte[] Context = "sts2-lan-connect/room-vault/v1"u8.ToArray();
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly byte[] salt;
    private readonly byte[] key;
    private RoomCodeEnvelope(string password, byte[] salt)
    {
        if (password.Length is <12 or >160) throw new InvalidOperationException("房间码口令需为 12–160 个字符。");
        this.salt = salt;
        key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);
    }

    internal static RoomCodeEnvelope Create(string password) => new(password, RandomNumberGenerator.GetBytes(16));

    internal string Seal(string text)
    {
        byte[] clear = Utf8.GetBytes(text);
        try
        {
            if (clear.Length > MaxText) throw new InvalidDataException("Room data too large.");
            byte[] blob = new byte[45 + clear.Length];
            blob[0] = 1;
            salt.CopyTo(blob, 1);
            RandomNumberGenerator.Fill(blob.AsSpan(17, 12));
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(blob.AsSpan(17, 12), clear, blob.AsSpan(45), blob.AsSpan(29, 16), Context);
            return Convert.ToBase64String(blob);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    internal static (RoomCodeEnvelope Vault,string Text) Unlock(string blobText, string password)
    {
        if (blobText.Length > ((MaxText + 47) / 3) * 4) throw new InvalidDataException("Room vault too large.");
        byte[] blob = Convert.FromBase64String(blobText);
        if (blob.Length < 45 || blob.Length > 45 + MaxText || blob[0] != 1)
            throw new InvalidDataException("Invalid room vault.");
        var vault = new RoomCodeEnvelope(password, blob[1..17]);
        byte[] clear = new byte[blob.Length - 45];
        try
        {
            using var cipher = new AesGcm(vault.key, 16);
            cipher.Decrypt(blob.AsSpan(17, 12), blob.AsSpan(45), blob.AsSpan(29, 16), clear, Context);
            return (vault, Utf8.GetString(clear));
        }
        catch { vault.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}

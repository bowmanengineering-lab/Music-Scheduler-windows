using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MusicDirector.Core.Security;

/// <summary>
/// Fernet (https://github.com/fernet/spec) token encryption, compatible with Python's
/// cryptography.fernet. The web app stores API keys this way with a key in ".secret_key" next
/// to the database; using the same scheme means a database and key file copied from the
/// server decrypt here unchanged.
/// </summary>
public sealed class Fernet
{
    private readonly byte[] _signingKey;
    private readonly byte[] _encryptionKey;

    public Fernet(string urlSafeBase64Key)
    {
        var key = FromUrlSafeBase64(urlSafeBase64Key.Trim());
        if (key.Length != 32) throw new ArgumentException("Fernet key must be 32 url-safe base64-encoded bytes.");
        _signingKey = key[..16];
        _encryptionKey = key[16..];
    }

    public static string GenerateKey() => ToUrlSafeBase64(RandomNumberGenerator.GetBytes(32));

    public string Encrypt(string plaintext) => Encrypt(Encoding.UTF8.GetBytes(plaintext), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), RandomNumberGenerator.GetBytes(16));

    public string Encrypt(byte[] plaintext, long timestamp, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = _encryptionKey;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        var cipher = aes.EncryptCbc(plaintext, iv, PaddingMode.PKCS7);
        var token = new byte[1 + 8 + 16 + cipher.Length + 32];
        token[0] = 0x80;
        BinaryPrimitives.WriteInt64BigEndian(token.AsSpan(1, 8), timestamp);
        iv.CopyTo(token, 9);
        cipher.CopyTo(token, 25);
        var hmac = HMACSHA256.HashData(_signingKey, token.AsSpan(0, 25 + cipher.Length));
        hmac.CopyTo(token, 25 + cipher.Length);
        return ToUrlSafeBase64(token);
    }

    /// <summary>Plaintext, or null when the token is malformed or the key is wrong.</summary>
    public string? Decrypt(string token)
    {
        try
        {
            var data = FromUrlSafeBase64(token.Trim());
            if (data.Length < 1 + 8 + 16 + 32 || data[0] != 0x80) return null;
            var body = data.AsSpan(0, data.Length - 32);
            var mac = data.AsSpan(data.Length - 32);
            var expected = HMACSHA256.HashData(_signingKey, body);
            if (!CryptographicOperations.FixedTimeEquals(expected, mac)) return null;
            var iv = data.AsSpan(9, 16).ToArray();
            var cipher = data.AsSpan(25, data.Length - 32 - 25).ToArray();
            using var aes = Aes.Create();
            aes.Key = _encryptionKey;
            var plain = aes.DecryptCbc(cipher, iv, PaddingMode.PKCS7);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    public static string ToUrlSafeBase64(byte[] data) => Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_');

    public static byte[] FromUrlSafeBase64(string s)
    {
        var b64 = s.Replace('-', '+').Replace('_', '/');
        switch (b64.Length % 4) { case 2: b64 += "=="; break; case 3: b64 += "="; break; }
        return Convert.FromBase64String(b64);
    }
}

/// <summary>Reads or creates the ".secret_key" file next to the database and encrypts the
/// stored API keys with it. Mirrors the web app's app/crypto.py.</summary>
public sealed class SecretStore
{
    private readonly string _keyFile;
    private Fernet? _fernet;
    private readonly object _lock = new();
    public bool WarnedBadKey { get; private set; }

    public SecretStore(string dbPath)
    {
        _keyFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? ".", ".secret_key");
    }

    public string KeyFilePath => _keyFile;

    private Fernet Load()
    {
        if (_fernet is not null) return _fernet;
        lock (_lock)
        {
            if (_fernet is not null) return _fernet;
            if (!File.Exists(_keyFile))
            {
                var key = Fernet.GenerateKey();
                try
                {
                    using var fs = new FileStream(_keyFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    var bytes = Encoding.ASCII.GetBytes(key);
                    fs.Write(bytes, 0, bytes.Length);
                }
                catch (IOException) { /* another process made it at the same moment */ }
                try { File.SetAttributes(_keyFile, File.GetAttributes(_keyFile) | FileAttributes.Hidden); } catch { }
            }
            var text = File.ReadAllText(_keyFile).Trim();
            _fernet = new Fernet(text);
            return _fernet;
        }
    }

    /// <summary>Replace this database's key file with a copy of another .secret_key (for example
    /// the web server's), so stored API keys written by either program decrypt on both sides.</summary>
    public void ImportKeyFile(string sourcePath)
    {
        var text = File.ReadAllText(sourcePath).Trim();
        _ = new Fernet(text);   // throws if it is not a 32-byte url-safe base64 key
        lock (_lock)
        {
            File.WriteAllText(_keyFile, text + "\n");
            try { File.SetAttributes(_keyFile, File.GetAttributes(_keyFile) | FileAttributes.Hidden); } catch { }
            _fernet = new Fernet(text);
            WarnedBadKey = false;
        }
    }

    /// <summary>Forget the bad-key warning after the user has knowingly re-entered a secret.</summary>
    public void ClearWarning() => WarnedBadKey = false;

    public string Encrypt(string plaintext) => string.IsNullOrEmpty(plaintext) ? "" : Load().Encrypt(plaintext);

    public string Decrypt(string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return "";
        var v = Load().Decrypt(ciphertext);
        if (v is null) WarnedBadKey = true;
        return v ?? "";
    }

    public static string Mask(string plaintext) => string.IsNullOrEmpty(plaintext) ? "" : plaintext[..Math.Min(10, plaintext.Length)] + "****";
}

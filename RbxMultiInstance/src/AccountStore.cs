using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RbxMultiInstance;

internal sealed class Account
{
    public long UserId { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Alias { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>The .ROBLOSECURITY login cookie. Only ever stored inside the encrypted file.</summary>
    public string Cookie { get; set; } = "";
}

internal sealed class AppData
{
    public List<Account> Accounts { get; set; } = new();
    public string PlaceId { get; set; } = "";
    public string JobId { get; set; } = "";
    public bool MultiInstance { get; set; } = true;
}

/// <summary>Key derived from the app password, plus the salt it was derived with.</summary>
internal sealed record PasswordKey(byte[] Key, byte[] Salt);

/// <summary>
/// Saves everything to %APPDATA%\RbxMultiInstance\accounts.dat.
///
/// Layer 1 (always): Windows DPAPI, CurrentUser scope. Only your Windows account on this PC
///   can decrypt it - a copy on another PC or Windows user is unreadable.
/// Layer 2 (if you set an app password): AES-256-GCM with a key derived from your password
///   (PBKDF2-SHA256, 600,000 rounds). Without the password the file can't be opened, even
///   from your own Windows account. The password itself is never stored.
///
/// File format with a password:  "DRLOCK1\0" | salt(16) | nonce(12) | tag(16) | ciphertext
/// File format without:          DPAPI blob
/// </summary>
internal static class AccountStore
{
    public static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RbxMultiInstance");

    private static readonly string FilePath = Path.Combine(Folder, "accounts.dat");
    private static readonly byte[] Entropy = "RbxMultiInstance.accounts.v1"u8.ToArray();
    private static readonly byte[] Magic = "DRLOCK1\0"u8.ToArray();
    private const int SaltLen = 16, NonceLen = 12, TagLen = 16, KeyLen = 32, Iterations = 600_000;

    public static bool IsPasswordProtected
    {
        get
        {
            if (!File.Exists(FilePath)) return false;
            using var f = File.OpenRead(FilePath);
            var head = new byte[Magic.Length];
            return f.Read(head, 0, head.Length) == head.Length && head.SequenceEqual(Magic);
        }
    }

    // ---------- password ----------

    public static PasswordKey NewKey(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltLen);
        return new PasswordKey(Derive(password, salt), salt);
    }

    private static byte[] Derive(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, KeyLen);

    /// <summary>
    /// Tries the password. Returns false if it's wrong. Slow on purpose (~0.5 s) to make guessing hard.
    /// </summary>
    public static bool TryUnlock(string password, out PasswordKey? key, out AppData? data, out string? warning)
    {
        key = null; data = null; warning = null;
        byte[] file = File.ReadAllBytes(FilePath);
        int min = Magic.Length + SaltLen + NonceLen + TagLen;
        if (file.Length < min) { data = SetAside(out warning); return true; }

        var span = file.AsSpan();
        byte[] salt = span.Slice(Magic.Length, SaltLen).ToArray();
        var nonce = span.Slice(Magic.Length + SaltLen, NonceLen);
        var tag = span.Slice(Magic.Length + SaltLen + NonceLen, TagLen);
        var cipher = span[min..];

        byte[] k = Derive(password, salt);
        byte[] dpapiBlob = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(k, TagLen);
            aes.Decrypt(nonce, cipher, tag, dpapiBlob);
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(k);
            return false; // wrong password
        }

        key = new PasswordKey(k, salt);
        data = FromDpapi(dpapiBlob, out warning);
        return true;
    }

    // ---------- load / save ----------

    /// <summary>Loads a file that has no app password.</summary>
    public static AppData Load(out string? warning)
    {
        warning = null;
        if (!File.Exists(FilePath)) return new AppData();
        return FromDpapi(File.ReadAllBytes(FilePath), out warning);
    }

    private static AppData FromDpapi(byte[] blob, out string? warning)
    {
        warning = null;
        try
        {
            byte[] plain = ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<AppData>(plain) ?? new AppData(); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return SetAside(out warning);
        }
    }

    private static AppData SetAside(out string? warning)
    {
        string aside = MoveAside();
        warning = "Your saved accounts couldn't be decrypted (was the file copied from another PC or Windows user?). " +
                  "It was kept as:\n" + aside + "\n\nYou'll need to add your accounts again.";
        return new AppData();
    }

    /// <summary>Renames the saved file out of the way (used for "forgot password"). Returns the new path.</summary>
    public static string MoveAside()
    {
        string aside = FilePath + ".old-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        if (File.Exists(FilePath)) File.Move(FilePath, aside);
        return aside;
    }

    public static void Save(AppData data, PasswordKey? password)
    {
        Directory.CreateDirectory(Folder);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(data);
        try
        {
            byte[] output = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);

            if (password != null)
            {
                byte[] nonce = RandomNumberGenerator.GetBytes(NonceLen);
                byte[] tag = new byte[TagLen];
                byte[] cipher = new byte[output.Length];
                using (var aes = new AesGcm(password.Key, TagLen))
                    aes.Encrypt(nonce, output, cipher, tag);
                output = [.. Magic, .. password.Salt, .. nonce, .. tag, .. cipher];
            }

            string tmp = FilePath + ".tmp";
            File.WriteAllBytes(tmp, output);
            File.Move(tmp, FilePath, overwrite: true); // atomic replace: a crash never leaves a half-written file
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}

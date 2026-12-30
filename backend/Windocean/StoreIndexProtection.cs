using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Windocean;

internal static class StoreIndexProtection
{
    private const int KeyLength = 32;
    private static ReadOnlySpan<byte> KeyHeader => "WOK2"u8;
    private static readonly byte[] KeyPurpose = "WindOcean Clean Store index key"u8.ToArray();

    internal static void Configure(SqliteConnectionStringBuilder settings)
    {
        var filename = Path.GetFullPath(settings.DataSource);
        var keyFile = filename + ".key";
        var (hasExistingIndex, isPlaintext) = ReadIndexHeader(filename);

        settings.DataSource = new Uri(filename).AbsoluteUri + "?cipher=sqlcipher&legacy=4";
        using (var provider = new SqliteConnection("Data Source=:memory:;Pooling=False"))
        {
            provider.Open();
            if (string.IsNullOrEmpty(provider.ExecuteScalar<string>("PRAGMA cipher;")))
                throw new InvalidOperationException("The SQLite encryption provider is unavailable.");
        }

        // Keep a durably written key across migration retries. An interruption after rekeying
        // must never leave an encrypted index without the key required to reopen it.
        var key = LoadOrCreateKey(keyFile, allowCreate: !hasExistingIndex || isPlaintext);
        try
        {
            var password = Convert.ToHexString(key);
            if (isPlaintext) EncryptExistingIndex(settings, filename, password);
            settings.Password = password;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static void RequireCipher(SqliteConnection connection)
    {
        if (!string.Equals(connection.ExecuteScalar<string>("PRAGMA cipher;"), "sqlcipher", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The storage index could not enable its SQLCipher encryption provider.");
    }

    private static byte[] LoadOrCreateKey(string keyFile, bool allowCreate)
    {
        byte[] payload;
        try { payload = File.ReadAllBytes(keyFile); }
        catch (FileNotFoundException ex)
        {
            if (!allowCreate)
                throw new IOException("The Windows key for this storage index is missing. Restore it before opening the index.", ex);
            WriteNewKey(keyFile);
            payload = File.ReadAllBytes(keyFile);
        }

        var versioned = payload.AsSpan().StartsWith(KeyHeader);
        var restored = ProtectedData.Unprotect(versioned ? payload[KeyHeader.Length..] : payload,
            versioned ? KeyPurpose : null, DataProtectionScope.CurrentUser);
        if (restored.Length == KeyLength) return restored;
        CryptographicOperations.ZeroMemory(restored);
        throw new CryptographicException("The Windows key for this storage index is invalid.");
    }

    private static void WriteNewKey(string keyFile)
    {
        var key = RandomNumberGenerator.GetBytes(KeyLength);
        var temporary = keyFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var protectedKey = ProtectedData.Protect(key, KeyPurpose, DataProtectionScope.CurrentUser);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(KeyHeader);
                file.Write(protectedKey);
                file.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, keyFile); }
            catch (IOException) when (File.Exists(keyFile)) { }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            File.Delete(temporary);
        }
    }

    private static void EncryptExistingIndex(SqliteConnectionStringBuilder settings, string filename, string password)
    {
        var migrationSettings = new SqliteConnectionStringBuilder(settings.ToString()) { Pooling = false };
        using var db = new SqliteConnection(migrationSettings.ToString());
        db.Open();
        db.Execute("PRAGMA temp_store = MEMORY;");
        RequireCipher(db);
        if (!string.Equals(db.ExecuteScalar<string>("PRAGMA journal_mode = DELETE;"), "delete", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Close other copies of WindOcean Clean before protecting the storage index.");

        // The password consists solely of hex digits generated from a Windows-protected random key.
        db.Execute($"PRAGMA rekey = '{password}';");
        if (ReadIndexHeader(filename) != (true, false))
            throw new IOException("The existing storage index could not be encrypted.");
    }

    private static (bool Present, bool Plaintext) ReadIndexHeader(string filename)
    {
        try
        {
            using var file = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[16];
            var length = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            return (length > 0, length == header.Length && header.SequenceEqual("SQLite format 3\0"u8));
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }
}

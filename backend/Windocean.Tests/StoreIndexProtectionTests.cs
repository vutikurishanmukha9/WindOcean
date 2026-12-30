using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Windocean.Tests;

// These tests clear SQLite's process-wide connection pools before reopening an index.
[CollectionDefinition("Store index protection", DisableParallelization = true)]
public sealed class StoreIndexProtectionCollection { }

[Collection("Store index protection")]
public sealed class StoreIndexProtectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EncryptedIndexRetainsItsDataWhenKeyIsMissingOrInvalid(bool replaceWithInvalidKey)
    {
        var temporary = Directory.CreateTempSubdirectory("windocean-store-key-unavailable-");
        try
        {
            var filename = Path.Combine(temporary.FullName, "storage.sqlite");
            var keyFile = filename + ".key";
            var marker = Path.Combine(temporary.FullName, "Existing project");
            new ScanStore(filename, protectIndex: true).SetProjectFolder(marker, true);
            SqliteConnection.ClearAllPools();
            var index = File.ReadAllBytes(filename);
            var key = File.ReadAllBytes(keyFile);

            if (replaceWithInvalidKey)
            {
                var invalidKey = "WOK2invalid"u8.ToArray();
                File.WriteAllBytes(keyFile, invalidKey);
                Assert.Throws<CryptographicException>(() => new ScanStore(filename, protectIndex: true));
                Assert.Equal(invalidKey, File.ReadAllBytes(keyFile));
            }
            else
            {
                File.Delete(keyFile);
                Assert.Throws<IOException>(() => new ScanStore(filename, protectIndex: true));
                Assert.False(File.Exists(keyFile));
            }

            Assert.Equal(index, File.ReadAllBytes(filename));
            File.WriteAllBytes(keyFile, key);
            Assert.Equal(marker, Assert.Single(new ScanStore(filename, protectIndex: true).ProjectFolders()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temporary.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExistingStoreIndexReopensWithItsLegacyKeyEnvelope()
    {
        var temporary = Directory.CreateTempSubdirectory("windocean-store-legacy-key-");
        try
        {
            var filename = Path.Combine(temporary.FullName, "storage.sqlite");
            var keyFile = filename + ".key";
            var marker = Path.Combine(temporary.FullName, "Existing project");
            new ScanStore(filename, protectIndex: true).SetProjectFolder(marker, true);
            SqliteConnection.ClearAllPools();
            var envelope = File.ReadAllBytes(keyFile);
            Assert.True(envelope.AsSpan().StartsWith("WOK2"u8));
            var key = ProtectedData.Unprotect(envelope[4..], "WindOcean Clean Store index key"u8.ToArray(), DataProtectionScope.CurrentUser);
            try { File.WriteAllBytes(keyFile, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(key); }

            Assert.Equal(marker, Assert.Single(new ScanStore(filename, protectIndex: true).ProjectFolders()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temporary.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ProtectedSessionScansComparesAndExportsAcrossReopen()
    {
        var temporary = Directory.CreateTempSubdirectory("windocean-store-scan-");
        try
        {
            var sampleFolder = temporary.CreateSubdirectory("sample").FullName;
            var indexFolder = temporary.CreateSubdirectory("index").FullName;
            File.WriteAllBytes(Path.Combine(sampleFolder, "baseline.bin"), new byte[65536]);

            var firstSession = new StorageSession(indexFolder, protectIndex: true);
            var scope = WindowsStorage.GetScope(sampleFolder, indexFolder);
            var first = await firstSession.ScanAsync(scope, null, CancellationToken.None);
            Assert.Equal("completed", first.Status);
            Assert.Equal(1, first.Files);

            SqliteConnection.ClearAllPools();
            File.WriteAllBytes(Path.Combine(sampleFolder, "added.bin"), new byte[131072]);
            var reopened = new StorageSession(indexFolder, protectIndex: true);
            var second = await reopened.ScanAsync(scope, null, CancellationToken.None);
            Assert.Equal("completed", second.Status);
            Assert.Equal(2, second.Files);

            var reportPath = Path.Combine(temporary.FullName, "report.json");
            reopened.WriteReport(reportPath, scope.Root, includePaths: false);
            using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            Assert.Equal(2, report.RootElement.GetProperty("files").GetInt32());
            Assert.Equal(1, report.RootElement.GetProperty("comparison").GetProperty("added").GetInt32());
            Assert.DoesNotContain("added.bin", report.RootElement.GetRawText());

            File.Delete(Path.Combine(sampleFolder, "added.bin"));
            File.WriteAllBytes(Path.Combine(sampleFolder, "baseline.bin"), new byte[131072]);
            var third = await reopened.ScanAsync(scope, null, CancellationToken.None);
            Assert.Equal("completed", third.Status);
            SqliteConnection.ClearAllPools();
            reopened = new StorageSession(indexFolder, protectIndex: true);
            var range = reopened.Store.CompareSnapshots(first.Id, third.Id);
            Assert.Null(range.Comparison.Limitation);
            Assert.Equal("Resized", Assert.Single(range.Paths).Kind);
            Assert.Equal(second.Id, reopened.Store.Comparison(third.Id)?.PreviousId);

            SqliteConnection.ClearAllPools();
            Assert.False(File.ReadAllBytes(Path.Combine(indexFolder, "storage.sqlite")).AsSpan()
                .StartsWith("SQLite format 3\0"u8));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temporary.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoreIndexProtectsPathsAndPreservesThemOnReopen(bool migrateExisting)
    {
        var temporary = Directory.CreateTempSubdirectory("windocean-protected-");
        try
        {
            var filename = Path.Combine(temporary.FullName, "storage.sqlite");
            var marker = Path.Combine(temporary.FullName, "Synthetic-Private-Path");
            if (migrateExisting)
            {
                var existing = new ScanStore(filename);
                existing.SetProjectFolder(marker, true);
                SqliteConnection.ClearAllPools();
                Assert.True(File.ReadAllBytes(filename).AsSpan().StartsWith("SQLite format 3\0"u8));
            }

            var store = new ScanStore(filename, protectIndex: true);
            if (!migrateExisting) store.SetProjectFolder(marker, true);
            SqliteConnection.ClearAllPools();

            Assert.True(File.Exists(filename + ".key"));
            Assert.False(File.ReadAllBytes(filename).AsSpan().StartsWith("SQLite format 3\0"u8));
            Assert.Contains(marker, new ScanStore(filename, protectIndex: true).ProjectFolders());

            using var unkeyed = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = filename,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            unkeyed.Open();
            using var command = unkeyed.CreateCommand();
            command.CommandText = "SELECT count(*) FROM sqlite_schema;";
            Assert.Throws<SqliteException>(() => command.ExecuteScalar());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temporary.Delete(recursive: true);
        }
    }
}

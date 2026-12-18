using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Windocean;
using Xunit;

namespace Windocean.Tests;

public sealed class RecoveryTests : IDisposable
{
    private readonly string temporary = Directory.CreateTempSubdirectory("windocean-recovery-").FullName;

    [Fact]
    public async Task NuGetRemovesOnlyUnchangedReviewedFiles()
    {
        var cache = Directory.CreateDirectory(Path.Join(temporary, "v3-cache")).FullName;
        var feed = Directory.CreateDirectory(Path.Join(cache, "fixture-feed")).FullName;
        var original = Path.Join(feed, "nupkg_original.dat");
        var changed = Path.Join(feed, "nupkg_changed.dat");
        var extra = Path.Join(feed, "nupkg_extra.dat");
        var keep = Path.Join(feed, "keep.txt");
        File.WriteAllBytes(original, new byte[8192]);
        File.WriteAllBytes(changed, new byte[8192]);
        File.WriteAllBytes(keep, new byte[8192]);
        var provider = new NuGetRecovery(cache);
        var preview = await provider.InspectAsync(CancellationToken.None);
        Assert.Equal(2, preview.Items.Count);
        Assert.Equal(1, preview.Excluded);

        File.Delete(changed);
        File.WriteAllBytes(changed, new byte[16384]);
        File.WriteAllBytes(extra, new byte[8192]);
        var current = await provider.InspectAsync(CancellationToken.None);
        Assert.False(RecoveryService.MatchesPreview(preview, current));

        // Simulate the same change happening after service-level revalidation.
        Assert.Equal(1, await provider.RecoverAsync(preview, CancellationToken.None));
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(changed));
        Assert.True(File.Exists(extra));
        Assert.True(File.Exists(keep));
    }

    [Fact]
    public async Task RecoveryPersistsVerifiedResultAndRecoversInterruptedHistory()
    {
        var index = Directory.CreateDirectory(Path.Join(temporary, "index")).FullName;
        var cache = Directory.CreateDirectory(Path.Join(temporary, "v3-cache")).FullName;
        File.WriteAllBytes(Path.Join(cache, "nupkg_original.dat"), new byte[8192]);
        var session = new StorageSession(index);
        var service = new RecoveryService(session, _ => new NuGetRecovery(cache));
        var scope = WindowsStorage.GetScope(temporary, index);
        var preview = await service.PreviewAsync(RecoveryTool.NuGet, scope, CancellationToken.None);
        var result = await service.ApplyAsync(preview, CancellationToken.None);

        Assert.Equal("Verified", result.State);
        Assert.Equal(preview.EstimatedBytes, result.TargetChange);
        Assert.NotNull(result.WindowsFreeChange);
        Assert.Equal(0, result.RemainingItems);
        Assert.Equal(result, Assert.Single(session.Store.Recoveries(scope.Root)));

        session.Store.StartRecovery(result with { Id = "interrupted-fixture", State = "Running" });
        var reopened = new StorageSession(index);
        Assert.Contains(reopened.Store.Recoveries(scope.Root), row => row.State == "Interrupted" && row.TargetChange is null);
        Assert.Contains(reopened.Store.Recoveries(scope.Root), row => row.State == "Verified" && row.Id == result.Id);
    }

    [Fact]
    public async Task DockerUsesAnchoredPrivateCacheFiltersAndExcludesIneligibleRecords()
    {
        const string eligible = "aaaaaaaaaaaaaaaaaaaaaaaaa";
        const string active = "bbbbbbbbbbbbbbbbbbbbbbbbb";
        const string shared = "ccccccccccccccccccccccccc";
        const string mount = "ddddddddddddddddddddddddd";
        var posts = 0;
        using var transport = new DockerStub(request =>
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath.EndsWith("/info", StringComparison.Ordinal)) return new { ID = "fixture-engine", OSType = "linux" };
            if (url.AbsolutePath.EndsWith("/system/df", StringComparison.Ordinal))
            {
                Assert.Equal("?type=build-cache", url.Query);
                return new
                {
                    BuildCache = new[]
                    {
                        new { ID = eligible, Size = 8192, Type = "regular", InUse = false, Shared = false },
                        new { ID = active, Size = 8192, Type = "regular", InUse = true, Shared = false },
                        new { ID = shared, Size = 8192, Type = "regular", InUse = false, Shared = true },
                        new { ID = mount, Size = 8192, Type = "exec.cachemount", InUse = false, Shared = false }
                    }
                };
            }
            posts++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1.47/build/prune", url.AbsolutePath);
            using var filters = JsonDocument.Parse(Uri.UnescapeDataString(url.Query["?filters=".Length..]));
            Assert.True(filters.RootElement.GetProperty("id").GetProperty($"^({eligible})$").GetBoolean());
            Assert.True(filters.RootElement.GetProperty("type").GetProperty("regular").GetBoolean());
            Assert.Empty(filters.RootElement.GetProperty("private").EnumerateObject());
            return new { CachesDeleted = new[] { eligible } };
        });
        var provider = new DockerRecovery(transport);

        var preview = await provider.InspectAsync(CancellationToken.None);
        Assert.Equal(eligible, Assert.Single(preview.Items).Id);
        Assert.Equal(3, preview.Excluded);
        Assert.Equal(4, preview.PresentIds.Count);
        Assert.Equal(1, await provider.RecoverAsync(preview, CancellationToken.None));
        Assert.Equal(1, posts);
        Assert.Throws<IOException>(() => DockerRecovery.PrunePath(["a.*"]));
    }

    [Fact]
    public async Task InterruptedBatchKeepsMeasuredPartialResult()
    {
        var index = Directory.CreateDirectory(Path.Join(temporary, "index")).FullName;
        var cache = Directory.CreateDirectory(Path.Join(temporary, "v3-cache")).FullName;
        File.WriteAllBytes(Path.Join(cache, "first.dat"), new byte[8192]);
        File.WriteAllBytes(Path.Join(cache, "second.dat"), new byte[8192]);
        var session = new StorageSession(index);
        var service = new RecoveryService(session, _ => new FaultingRecovery(new(cache)));
        var scope = WindowsStorage.GetScope(temporary, index);
        var preview = await service.PreviewAsync(RecoveryTool.NuGet, scope, CancellationToken.None);

        var result = await service.ApplyAsync(preview, CancellationToken.None);
        Assert.Equal("Partial", result.State);
        Assert.Equal(preview.EstimatedBytes / 2, result.TargetChange);
        Assert.Equal(1, result.RemainingItems);
        Assert.Contains("Fixture interrupted", result.Detail);
        Assert.Equal(result, Assert.Single(session.Store.Recoveries(scope.Root)));
    }

    [Fact]
    public async Task UnexpectedRecoveryErrorClosesTheRunningHistoryRow()
    {
        var index = Directory.CreateDirectory(Path.Join(temporary, "index")).FullName;
        var cache = Directory.CreateDirectory(Path.Join(temporary, "v3-cache")).FullName;
        File.WriteAllBytes(Path.Join(cache, "first.dat"), new byte[8192]);
        var session = new StorageSession(index);
        var service = new RecoveryService(session, _ => new FaultingRecovery(new(cache), unexpected: true));
        var scope = WindowsStorage.GetScope(temporary, index);
        var preview = await service.PreviewAsync(RecoveryTool.NuGet, scope, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(preview, CancellationToken.None));

        var result = Assert.Single(session.Store.Recoveries(scope.Root));
        Assert.Equal("Unverified", result.State);
        Assert.NotNull(result.FinishedAt);
        Assert.Contains("Fixture interrupted", result.Detail);
    }

    [Fact]
    public void HardLinkAllocationMovesHaveFolderEvidence()
    {
        var store = new ScanStore(Path.Join(temporary, "index.sqlite"));
        const string root = @"W:\", firstFolder = @"W:\first", secondFolder = @"W:\second";
        Save("before", firstBytes: 10, secondBytes: 0);
        Save("after", firstBytes: 0, secondBytes: 10);

        var groups = store.Investigation("after").Groups;
        var gain = Assert.Single(groups, group => group.Dimension == "Folder" && group.Label == secondFolder);
        var evidence = Assert.Single(store.GrowthEvidence("after", gain));
        Assert.Equal(@"W:\first\linked.dat", evidence.BeforePath);
        Assert.Equal(@"W:\second\linked.dat", evidence.AfterPath);
        Assert.Equal(10, evidence.AllocatedChange);
        Assert.Equal(0, store.Investigation("after").IndexedChange);

        void Save(string id, long firstBytes, long secondBytes)
        {
            var scan = new ScanStatus(id, root, "running", "2026-10-01T00:00:00Z", null, 0, 0, 0, 0, 0, null);
            var drive = new DriveSummary(root, "Fixture", "NTFS", 1000, 900);
            store.CreateScoped(scan, new(drive, root, "volume-fixture"));
            store.SetScanEvidence(id, "rules-fixture", "stable");
            store.SaveBatch(id, [
                new(1, 0, "first", firstFolder, "directory", 10, firstBytes, false, "Other", null, null, null),
                new(2, 0, "second", secondFolder, "directory", 10, secondBytes, false, "Other", null, null, null),
                new(3, 1, "linked.dat", @"W:\first\linked.dat", "file", 10, firstBytes, false, "Shared files", null, null, null,
                    Identity: "linked"),
                new(4, 2, "linked.dat", @"W:\second\linked.dat", "file", 10, secondBytes, false, "Shared files", null, null, null,
                    Identity: "linked")
            ], []);
            store.Finish(scan with { Status = "completed", FinishedAt = "2026-10-01T00:00:01Z", AllocatedBytes = 10 }, drive);
        }
    }

    [Fact]
    public void InvestigationBreaksOutProjectEvidenceAndUnexplainedVolumeChange()
    {
        var store = new ScanStore(Path.Join(temporary, "index.sqlite"));
        const string root = @"W:\", project = @"W:\repo", nested = @"W:\repo\inner";
        store.SetProjectFolder(project, tracked: true);
        store.SetProjectFolder(nested, tracked: true);
        Save("before", 10, 900);
        Assert.Null(store.Investigation("before").IndexedChange);
        Save("after", 23, 880);

        var result = store.Investigation("after");
        Assert.Equal(13, result.IndexedChange);
        Assert.Equal(20, result.VolumeUsedChange);
        Assert.Equal(7, result.UnexplainedChange);
        var group = Assert.Single(result.Groups, item => item.Dimension == "Project");
        Assert.Equal(nested, group.Label);
        Assert.Equal(13, group.Bytes);
        var change = Assert.Single(store.GrowthEvidence("after", group));
        Assert.Equal(@"W:\repo\inner\file.dat", change.AfterPath);
        Assert.Equal(13, change.AllocatedChange);
        using (var db = new SqliteConnection($"Data Source={Path.Join(temporary, "index.sqlite")}"))
        {
            db.Open();
            using var delete = db.CreateCommand();
            delete.CommandText = "DELETE FROM snapshotGrowthEvidence WHERE scanId = 'after'";
            delete.ExecuteNonQuery();
        }
        Assert.Single(store.GrowthEvidence("after", new("Project", @"w:\REPO", 13)));
        Assert.Single(store.GrowthEvidence("after", new("Folder", @"w:\REPO\INNER", 13)));

        void Save(string id, long bytes, long free)
        {
            var drive = new DriveSummary(root, "Fixture", "NTFS", 1000, free);
            var scan = new ScanStatus(id, root, "running", "2026-10-01T00:00:00Z", null, 0, 0, 0, 0, 0, null);
            store.CreateScoped(scan, new(drive, root, "volume-fixture"));
            store.SetScanEvidence(id, "rules-fixture", "stable");
            store.SaveBatch(id, [
                new(1, 0, "inner", nested, "directory", bytes, bytes, false, "Other", null, null, null),
                new(2, 1, "file.dat", @"W:\repo\inner\file.dat", "file", bytes, bytes, false, "Other", null, null, null,
                    Identity: "stable-file")
            ], []);
            store.Finish(scan with { Status = "completed", FinishedAt = "2026-10-01T00:00:01Z", AllocatedBytes = bytes }, drive);
        }
    }

    [Fact]
    public async Task DashboardLoadsInvestigationAndRecoveryViews()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dashboard = new Dashboard(new StorageSession(temporary));
                var navigation = Assert.IsType<System.Windows.Controls.TabControl>(dashboard.FindName("Navigation"));
                var first = Assert.IsType<System.Windows.Controls.TabItem>(navigation.Items[0]);
                Assert.Equal("_What changed", first.Header);
                Assert.IsType<System.Windows.Controls.DataGrid>(dashboard.FindName("InvestigationGroups"));
                Assert.IsType<System.Windows.Controls.DataGrid>(dashboard.FindName("RecoveryHistory"));
                Assert.False(Assert.IsType<System.Windows.Controls.Button>(dashboard.FindName("ApplyRecoveryButton")).IsEnabled);
                dashboard.Close();
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class FaultingRecovery(NuGetRecovery inner, bool unexpected = false) : IRecoveryProvider
    {
        public Task<RecoveryInventory> InspectAsync(CancellationToken cancellation) => inner.InspectAsync(cancellation);

        public async Task<int> RecoverAsync(RecoveryInventory inventory, CancellationToken cancellation)
        {
            await inner.RecoverAsync(inventory with { Items = [inventory.Items[0]] }, cancellation);
            if (unexpected) throw new InvalidOperationException("Fixture interrupted recovery.");
            throw new IOException("Fixture interrupted recovery.");
        }
    }

    private sealed class DockerStub(Func<HttpRequestMessage, object> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("docker-local", request.RequestUri?.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(response(request)))
            });
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(temporary, recursive: true);
    }
}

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
    public async Task DockerStopsOnHttpFailureInvalidJsonAndCancellation()
    {
        using var unavailable = new DockerStub(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var error = await Assert.ThrowsAsync<IOException>(() => new DockerRecovery(unavailable).InspectAsync(CancellationToken.None));
        Assert.Contains("503", error.Message);

        using var malformed = new DockerStub(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") });
        await Assert.ThrowsAsync<JsonException>(() => new DockerRecovery(malformed).InspectAsync(CancellationToken.None));

        using var source = new CancellationTokenSource();
        using var interrupted = new DockerStub(_ =>
        {
            source.Cancel();
            throw new OperationCanceledException(source.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DockerRecovery(interrupted).InspectAsync(source.Token));
    }

    [Fact]
    public void RecoveryPreviewRejectsDuplicateInventoryAndSelectionIds()
    {
        var item = new RecoveryItem("selected", "Selected", 100, "unchanged");
        var inventory = new RecoveryInventory("Fixture", "test", 100, 0, 0, [item], new HashSet<string> { item.Id });
        Assert.True(RecoveryService.MatchesPreview(inventory, inventory));
        Assert.False(RecoveryService.MatchesPreview(inventory, inventory with { Items = [item, item] }));
        Assert.False(RecoveryService.MatchesPreview(inventory with { Items = [item, item] }, inventory));
    }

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
    public void NuGetRefusesACustomHttpCacheFromTheEnvironment()
    {
        const string variable = "NUGET_HTTP_CACHE_PATH";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, Path.Join(temporary, "custom-cache"));
            var failure = Assert.Throws<IOException>(() => NuGetRecovery.ForCurrentUser(temporary));
            Assert.Contains("custom HTTP cache location", failure.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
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
        var unknownFormat = new string('e', 64);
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
                        new { ID = mount, Size = 8192, Type = "exec.cachemount", InUse = false, Shared = false },
                        new { ID = unknownFormat, Size = 8192, Type = "regular", InUse = false, Shared = false }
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
        Assert.Equal(4, preview.Excluded);
        Assert.Equal(5, preview.PresentIds.Count);
        Assert.Equal(1, await provider.RecoverAsync(preview, CancellationToken.None));
        Assert.Equal(1, posts);
        Assert.Throws<IOException>(() => DockerRecovery.PrunePath(["a.*"]));
        Assert.Throws<IOException>(() => DockerRecovery.PrunePath([unknownFormat]));
    }

    [Fact]
    public async Task DockerRefusesAResponseWithoutBuildCacheInventory()
    {
        using var transport = new DockerStub(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return request.RequestUri!.AbsolutePath.EndsWith("/info", StringComparison.Ordinal)
                ? new { ID = "fixture-engine", OSType = "linux" } : new { Images = Array.Empty<object>() };
        });
        var provider = new DockerRecovery(transport);
        var failure = await Assert.ThrowsAsync<IOException>(() => provider.InspectAsync(CancellationToken.None));
        Assert.Contains("did not provide individual build-cache records", failure.Message);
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

    [Theory]
    [InlineData(@"W:\", 1000L, 20L, 7L)]
    [InlineData(@"W:\repo", 1000L, null, null)]
    [InlineData(@"W:\", 2000L, null, null)]
    public void InvestigationBreaksOutProjectEvidenceAndUnexplainedVolumeChange(
        string root, long currentCapacity, long? volumeChange, long? unexplainedChange)
    {
        var store = new ScanStore(Path.Join(temporary, "index.sqlite"));
        const string project = @"W:\repo", nested = @"W:\repo\inner";
        store.SetProjectFolder(project, tracked: true);
        store.SetProjectFolder(nested, tracked: true);
        Save("before", 10, 900, 1000);
        Assert.Null(store.Investigation("before").IndexedChange);
        Save("after", 23, 880, currentCapacity);

        var result = store.Investigation("after");
        Assert.Equal(13, result.IndexedChange);
        Assert.Equal(volumeChange, result.VolumeUsedChange);
        Assert.Equal(unexplainedChange, result.UnexplainedChange);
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

        void Save(string id, long bytes, long free, long total)
        {
            var drive = new DriveSummary(@"W:\", "Fixture", "NTFS", total, free);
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
                Assert.Equal("_Overview", first.Header);
                Assert.Same(first, navigation.SelectedItem);
                Assert.IsType<System.Windows.Controls.DataGrid>(dashboard.FindName("InvestigationGroups"));
                Assert.IsType<System.Windows.Controls.DataGrid>(dashboard.FindName("RecoveryHistory"));
                Assert.False(Assert.IsType<System.Windows.Controls.Button>(dashboard.FindName("ApplyRecoveryButton")).IsEnabled);
                navigation.SelectedItem = dashboard.FindName("AppsTab");
                var applications = Assert.IsType<System.Windows.Controls.DataGrid>(dashboard.FindName("Applications"));
                Assert.Same(dashboard.FindResource("DashboardDataRow"), applications.RowStyle);
                Assert.Same(dashboard.FindResource("DashboardDataCell"), applications.CellStyle);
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

    [Fact]
    public async Task TimelineOpensSeparateSavedScansOnTheSameLocalDate()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
                var session = new StorageSession(temporary);
                var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 10000, 5000);
                var leapDay = new DateTime(2024, 2, 29);
                var march = new DateTime(2024, 3, 1);
                Save("february", leapDay.AddHours(21), 1);
                Save("morning", march.AddMinutes(10), 2);
                Save("afternoon", march.AddHours(14), 3);
                var dashboard = new Dashboard(session);
                try
                {
                    T Control<T>(string name) => Assert.IsType<T>(dashboard.FindName(name));
                    var history = Control<System.Windows.Controls.ListBox>("History");
                    var previous = Control<System.Windows.Controls.Button>("PreviousMonthButton");
                    var next = Control<System.Windows.Controls.Button>("NextMonthButton");
                    var latest = Control<System.Windows.Controls.Button>("LatestScanButton");
                    var date = Control<System.Windows.Controls.TextBlock>("CalendarSelectedDate");
                    var days = Control<System.Windows.Controls.Primitives.UniformGrid>("CalendarDays");
                    var facts = Control<System.Windows.Controls.TextBlock>("TimelineScanFacts");
                    var navigation = Control<System.Windows.Controls.TabControl>("Navigation");
                    var scans = session.Store.History(drive.Root);
                    dashboard.SetTimelineHistory(drive.Root, scans, []);
                    navigation.SelectedItem = Control<System.Windows.Controls.TabItem>("TimelineTab");

                    Assert.Equal(march.ToString("D"), date.Text);
                    Assert.Equal(new[] { "afternoon", "morning" }, history.Items.Cast<HistoryPoint>().Select(scan => scan.Id));
                    Assert.Equal("afternoon", Assert.IsType<HistoryPoint>(history.SelectedItem).Id);
                    history.SelectedIndex = 1;
                    Assert.StartsWith("2 files", facts.Text);
                    dashboard.SetTimelineHistory(drive.Root, scans, []);
                    Assert.Equal("morning", Assert.IsType<HistoryPoint>(history.SelectedItem).Id);
                    var emptyDate = march.AddDays(1);
                    var emptyButton = days.Children.OfType<System.Windows.Controls.Button>().Single(button =>
                        System.Windows.Automation.AutomationProperties.GetName(button).StartsWith($"{emptyDate:D},"));
                    Click(emptyButton);
                    Assert.Empty(history.Items);
                    Assert.Equal(System.Windows.Visibility.Collapsed, Control<System.Windows.Controls.Border>("TimelineReport").Visibility);
                    Click(previous);
                    Assert.Equal(leapDay.ToString("D"), date.Text);
                    Assert.Equal("february", Assert.IsType<HistoryPoint>(history.SelectedItem).Id);
                    Assert.False(previous.IsEnabled);
                    Click(next);
                    Assert.Equal("afternoon", Assert.IsType<HistoryPoint>(history.SelectedItem).Id);
                    Click(latest);
                    Assert.Equal("afternoon", Assert.IsType<HistoryPoint>(history.SelectedItem).Id);
                    dashboard.SetTimelineHistory(@"G:\", [], []);
                    Assert.Empty(history.Items);
                    Assert.False(latest.IsEnabled);
                    Assert.Equal(DateTime.Today.ToString("D"), date.Text);
                }
                finally { dashboard.Close(); }
                finished.SetResult();

                void Save(string id, DateTime date, long files)
                {
                    var time = date.ToUniversalTime();
                    var scan = new ScanStatus(id, drive.Root, "running", time.AddSeconds(-5).ToString("O"),
                        null, files, 1, 4000, 0, 0, null);
                    session.Store.Create(scan, drive);
                    session.Store.Finish(scan with { Status = "completed", FinishedAt = time.ToString("O") }, drive);
                }
            }
            catch (Exception ex) { finished.SetException(ex); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));

        static void Click(System.Windows.Controls.Button button) =>
            button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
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
            var payload = response(request);
            if (payload is HttpResponseMessage message) return Task.FromResult(message);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload))
            });
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(temporary, recursive: true);
    }
}

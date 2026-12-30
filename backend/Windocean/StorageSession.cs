using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Windocean;

internal sealed class StorageSession(string dataDirectory, bool protectIndex = false)
{
    public string DataDirectory { get; } = dataDirectory;
    public ScanStore Store { get; } = new(Path.Combine(dataDirectory, "storage.sqlite"), protectIndex);

    public Task<ScanStatus> ScanAsync(ScanScope scope, IProgress<ScanStatus>? progress, CancellationToken cancellation,
        bool deferArchiving = false, bool deferComparison = false) =>
        Task.Run(async () =>
        {
            var result = new ScanStatus(Guid.NewGuid().ToString("N"), scope.Root, "running",
                DateTime.UtcNow.ToString("O"), null, 0, 0, 0, 0, 0, null);
            Store.CreateScoped(result, scope);
            var scanner = new DriveScanner(Store, rulesDirectory: null, DataDirectory);
            var rollup = new ScanStore.ScanRollup();
            try
            {
                result = await scanner.RunAsync(result, next =>
                {
                    result = next;
                    progress?.Report(next);
                }, cancellation, rollup);
                cancellation.ThrowIfCancellationRequested();
                if (scope.VolumeKey is not null &&
                    WindowsStorage.GetScope(scope.Root, DataDirectory).VolumeKey != scope.VolumeKey)
                    throw new IOException("The volume changed during the scan.");
                progress?.Report(result with { Status = "saving", Message = "Preparing the snapshot." });
                var completed = result with { Status = "completed", FinishedAt = DateTime.UtcNow.ToString("O") };
                Store.Finish(completed, WindowsStorage.Describe(scope.Drive.Root) ?? scope.Drive, cancellation,
                    progress is null ? null : message => progress.Report(result with { Status = "saving", Message = message }),
                    progress is null ? null : () => progress.Report(completed with { Status = "comparing" }),
                    deferArchiving, rollup, deferComparison);
                return completed;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                result = result with { Status = "cancelled" };
            }
            catch (Exception ex)
            {
                result = result with { Status = "failed", Message = ex.Message };
            }
            result = result with { FinishedAt = DateTime.UtcNow.ToString("O") };
            if (cancellation.IsCancellationRequested)
            {
                result = result with { Status = "cancelled", Message = null };
                Store.MarkCancelled(result, scope.Drive);
            }
            else Store.Finish(result, WindowsStorage.Describe(scope.Drive.Root) ?? scope.Drive);
            return result;
        });

    public void WriteReport(string output, string root, bool includePaths)
    {
        var overview = Store.GetOverview(root, active: null);
        var scan = overview.Scan ?? throw new IOException("Complete a scan before exporting.");
        if (!Store.HasFileIndex(scan.Id)) throw new IOException("Run a fresh scan to export a full storage report.");
        var coverage = Store.Coverage(scan.Id) ?? throw new IOException("The selected scan is no longer available. Run a fresh scan before exporting.");
        var comparison = Store.Comparison(scan.Id);
        var applications = Store.Applications(scan.Id, 250, measuredOnly: true);
        var cloudStorage = Store.CloudTotals(scan.Id);
        var changes = Store.Changes(scan.Id);
        var growth = Store.Growth(scan.Id).Where(row => includePaths || row.Dimension == "Owner").ToArray();
        if (!includePaths)
            changes = changes.Select(change => change with { BeforePath = null, AfterPath = null }).ToArray();
        var used = coverage.TotalBytes - coverage.FreeBytes;
        long? unknown = coverage.WholeVolume && used >= scan.AllocatedBytes ? used - scan.AllocatedBytes : null;
        if (output.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            SaveReportFile(output, stream =>
            {
                using var writer = new StreamWriter(stream, new UTF8Encoding(true), leaveOpen: true);
                writer.WriteLine("section,label,allocated_bytes,detail");
                Row("scan", includePaths ? root : "(redacted)", scan.AllocatedBytes, scan.FinishedAt);
                if (unknown is { } remainder) Row("coverage", "Unexplained volume usage", remainder, null);
                Row("coverage", "Unreadable paths", null, scan.Issues.ToString(CultureInfo.InvariantCulture));
                Row("coverage", "Skipped paths", null, scan.ReparsePoints.ToString(CultureInfo.InvariantCulture));
                foreach (var category in overview.Categories) Row("category", category.Category, category.Bytes, null);
                foreach (var app in applications) Row("application", app.Name, app.AllocatedBytes, app.Source);
                foreach (var item in growth) Row(item.Dimension, item.Label, item.Bytes, null);
                foreach (var item in cloudStorage)
                    Row("cloud", item.Availability, item.LocalBytes,
                        FormattableString.Invariant($"files={item.Files}; logical_bytes={item.LogicalBytes}; unmeasured_files={item.UnmeasuredFiles}"));
                foreach (var change in changes) Row(change.Kind, change.AfterPath ?? change.BeforePath ?? change.Owner,
                    change.AllocatedChange, change.BeforePath);
                if (comparison is not null)
                    Row("comparison", comparison.PreviousId, comparison.Limitation is null ? comparison.NetAllocatedBytes : null,
                        comparison.Limitation);
                if (includePaths)
                    foreach (var issue in overview.Issues) Row("coverage", issue.Path, null, issue.Reason);

                void Row(string section, string? label, long? bytes, string? detail) =>
                    writer.WriteLine(string.Join(",", Cell(section), Cell(label),
                        bytes?.ToString(CultureInfo.InvariantCulture) ?? "", Cell(detail)));
            });
            return;
        }

        var report = new
        {
            version = 1,
            platform = "windows",
            scanId = scan.Id,
            root = includePaths ? root : null,
            scan.FinishedAt,
            scan.Files,
            scan.Directories,
            scan.AllocatedBytes,
            unreadablePaths = scan.Issues,
            skippedPaths = scan.ReparsePoints,
            coverage.WholeVolume,
            volumeTotalBytes = coverage.TotalBytes,
            volumeFreeBytes = coverage.FreeBytes,
            unknownVolumeBytes = unknown,
            unmeasuredCloudFiles = cloudStorage.Sum(item => item.UnmeasuredFiles),
            cloudStorage = cloudStorage.Select(item => new
            {
                item.Availability,
                item.Files,
                item.LogicalBytes,
                localAllocatedBytes = item.LocalBytes,
                item.UnmeasuredFiles
            }),
            coverage.RuleVersion,
            overview.Categories,
            applications,
            comparison,
            changes,
            growth,
            issues = includePaths ? overview.Issues : null
        };
        SaveReportFile(output, stream => JsonSerializer.Serialize(stream, report, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        }));
    }

    private static void SaveReportFile(string output, Action<Stream> write)
    {
        var destination = Path.GetFullPath(output);
        var directory = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a report file inside a folder.");
        var temporary = Path.Combine(directory, $".windocean-report-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                write(stream);
            }
            File.Move(temporary, destination, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning("Could not remove a temporary report: {0}", ex.Message);
                }
            }
        }
    }

    private static string Cell(string? value)
    {
        value ??= "";
        var trimmed = value.TrimStart();
        if (value.Length != 0 && (value[0] is '\t' or '\r' or '\n' ||
            trimmed.Length != 0 && trimmed[0] is '=' or '+' or '-' or '@')) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}

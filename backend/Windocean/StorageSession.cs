using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Windocean;

internal sealed class StorageSession(string dataDirectory)
{
    public string DataDirectory { get; } = dataDirectory;
    public ScanStore Store { get; } = new(Path.Combine(dataDirectory, "storage.sqlite"));

    public Task<ScanStatus> ScanAsync(ScanScope scope, IProgress<ScanStatus>? progress, CancellationToken cancellation) =>
        Task.Run(async () =>
        {
            var result = new ScanStatus(Guid.NewGuid().ToString("N"), scope.Root, "running",
                DateTimeOffset.UtcNow.ToString("O"), null, 0, 0, 0, 0, 0, null);
            Store.CreateScoped(result, scope);
            var rulesDirectory = Path.Combine(AppContext.BaseDirectory, "rules");
            var scanner = new DriveScanner(Store, Directory.Exists(rulesDirectory) ? rulesDirectory : null, DataDirectory);
            try
            {
                result = await scanner.RunAsync(result, next =>
                {
                    result = next;
                    progress?.Report(next);
                }, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (scope.VolumeKey is not null &&
                    WindowsStorage.GetScope(scope.Root, DataDirectory).VolumeKey != scope.VolumeKey)
                    throw new IOException("The volume changed during the scan.");
                progress?.Report(result with { Status = "saving" });
                var completed = result with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow.ToString("O") };
                Store.Finish(completed, WindowsStorage.Describe(scope.Drive.Root) ?? scope.Drive, cancellation);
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
            result = result with { FinishedAt = DateTimeOffset.UtcNow.ToString("O") };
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
        var coverage = Store.Coverage(scan.Id)!;
        var comparison = Store.Comparison(scan.Id);
        var applications = Store.Applications(scan.Id, 250, measuredOnly: true);
        var changes = Store.Changes(scan.Id);
        var growth = Store.Growth(scan.Id).Where(row => includePaths || row.Dimension == "Owner").ToArray();
        if (!includePaths)
            changes = changes.Select(change => change with { BeforePath = null, AfterPath = null }).ToArray();
        var used = coverage.TotalBytes - coverage.FreeBytes;
        long? unknown = coverage.WholeVolume && used >= scan.AllocatedBytes ? used - scan.AllocatedBytes : null;
        if (output.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            using var writer = new StreamWriter(output, false, new UTF8Encoding(true));
            writer.WriteLine("section,label,allocated_bytes,detail");
            Row("scan", includePaths ? root : "(redacted)", scan.AllocatedBytes, scan.FinishedAt);
            if (unknown is { } remainder) Row("coverage", "Unexplained volume usage", remainder, null);
            Row("coverage", "Unreadable paths", null, scan.Issues.ToString(CultureInfo.InvariantCulture));
            Row("coverage", "Skipped paths", null, scan.ReparsePoints.ToString(CultureInfo.InvariantCulture));
            foreach (var category in overview.Categories) Row("category", category.Category, category.Bytes, null);
            foreach (var app in applications) Row("application", app.Name, app.AllocatedBytes, app.Source);
            foreach (var item in growth) Row(item.Dimension, item.Label, item.Bytes, null);
            foreach (var change in changes) Row(change.Kind, change.AfterPath ?? change.BeforePath ?? change.Owner,
                change.AllocatedChange, change.BeforePath);
            if (comparison is not null)
                Row("comparison", comparison.PreviousId, comparison.Limitation is null ? comparison.NetAllocatedBytes : null,
                    comparison.Limitation);
            if (includePaths)
                foreach (var issue in overview.Issues) Row("coverage", issue.Path, null, issue.Reason);
            return;

            void Row(string section, string? label, long? bytes, string? detail) =>
                writer.WriteLine(string.Join(",", Cell(section), Cell(label),
                    bytes?.ToString(CultureInfo.InvariantCulture) ?? "", Cell(detail)));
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
            coverage.RuleVersion,
            overview.Categories,
            applications,
            comparison,
            changes,
            growth,
            issues = includePaths ? overview.Issues : null
        };
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        }));
    }

    private static string Cell(string? value)
    {
        value ??= "";
        var trimmed = value.TrimStart();
        if (trimmed.Length != 0 && trimmed[0] is '=' or '+' or '-' or '@') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}

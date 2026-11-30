using System.Runtime.Versioning;
using System.Threading.Channels;

namespace Windocean;

[SupportedOSPlatform("windows")]
public sealed class ScanCoordinator(ScanStore store, DriveScanner scanner, ILogger<ScanCoordinator> logger) : BackgroundService
{
    private sealed class Job(ScanStatus status, DriveSummary drive)
    {
        public ScanStatus Status { get; set; } = status;
        public DriveSummary Drive { get; } = drive;
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Finishing { get; set; }
    }

    private readonly Channel<Job> queue = Channel.CreateUnbounded<Job>(new() { SingleReader = true });
    private readonly Lock gate = new();
    private Job? active;
    private ScanStatus? lastUnsaved;

    public ScanStatus? Active
    {
        get { lock (gate) return active?.Status; }
    }

    public ScanStatus? Start(DriveSummary drive)
    {
        lock (gate)
        {
            if (active is not null) return null;
            var status = new ScanStatus(Guid.NewGuid().ToString("N"), drive.Root, "queued",
                DateTimeOffset.UtcNow.ToString("O"), null, 0, 0, 0, 0, 0, null);
            store.Create(status, drive);
            active = new Job(status, drive);
            queue.Writer.TryWrite(active);
            return status;
        }
    }

    public ScanStatus? Status(string id)
    {
        lock (gate)
        {
            if (active?.Status.Id == id) return active.Status;
            if (lastUnsaved?.Id == id) return lastUnsaved;
        }
        return store.Status(id);
    }

    public bool Cancel(string id)
    {
        lock (gate)
        {
            if (active?.Status.Id != id || active.Finishing) return false;
            active.Cancellation.Cancel();
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken))
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancellation.Token);
            var result = job.Status with { Status = "running" };
            Publish(job, result);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                result = await scanner.RunAsync(result, next => Publish(job, next), linked.Token);
                lock (gate)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    job.Finishing = true;
                }
                result = result with { Status = "completed" };
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                result = job.Status with { Status = stoppingToken.IsCancellationRequested ? "interrupted" : "cancelled" };
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scan {ScanId} failed", result.Id);
                result = job.Status with { Status = "failed", Message = "The scan could not finish. See the local agent log for details." };
            }
            result = result with { FinishedAt = DateTimeOffset.UtcNow.ToString("O") };
            try
            {
                lock (gate) job.Finishing = true;
                store.Finish(result, WindowsStorage.Describe(result.Root) ?? job.Drive);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not persist scan {ScanId}", result.Id);
                result = result with { Status = "failed", Message = "The local index could not save the scan." };
                lock (gate) lastUnsaved = result;
            }
            finally
            {
                lock (gate)
                {
                    active = null;
                    job.Cancellation.Dispose();
                }
            }
        }
    }

    private void Publish(Job job, ScanStatus status)
    {
        lock (gate) job.Status = status;
    }
}

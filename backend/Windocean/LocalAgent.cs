using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Windocean;

internal static class LocalAgent
{
    private const int HeadlessPort = 8765;
    internal const string DesktopCookie = "WindoceanDesktop";

    internal static WebApplication Create(string dataDirectory, string? desktopAccess)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, desktopAccess is null ? HeadlessPort : 0);
            kestrel.Limits.MaxRequestBodySize = 4096;
        });

        var store = new ScanStore(Path.Combine(dataDirectory, "storage.sqlite"));
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new DriveScanner(store, Path.Combine(AppContext.BaseDirectory, "rules"), dataDirectory));
        builder.Services.AddSingleton<ScanCoordinator>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ScanCoordinator>());

        var app = builder.Build();
        var coordinator = app.Services.GetRequiredService<ScanCoordinator>();
        var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var sessionBytes = Encoding.ASCII.GetBytes(session);
        var desktopBytes = desktopAccess is null ? null : Encoding.ASCII.GetBytes(desktopAccess);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Host.Host != IPAddress.Loopback.ToString() || request.Host.Port != context.Connection.LocalPort ||
                (desktopBytes is not null && !MatchesKey(request.Cookies[DesktopCookie], desktopBytes)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; "
                + "img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'none'";
            if (request.Path.StartsWithSegments("/api"))
            {
                if ((request.Headers.TryGetValue("Origin", out var suppliedOrigin) && suppliedOrigin != $"http://{request.Host.Value}") ||
                    (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site is { Count: > 0 } &&
                        site != "same-origin" && site != "none"))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                context.Response.Headers.CacheControl = "no-store";
                if (request.Path == "/api/session" && HttpMethods.IsGet(request.Method))
                {
                    if (request.Headers["X-Windocean-Client"] != "local-ui")
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
                else if (!request.Headers.TryGetValue("X-Windocean-Session", out var key) ||
                    key.Count != 1 || !MatchesKey(key[0], sessionBytes))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }
            await next(context);
        });

        var api = app.MapGroup("/api");
        api.MapGet("/session", () => Results.Ok(new { token = session }));
        api.MapGet("/system", () => Results.Ok(new { name = "Windocean Clean", version = "0.1.0", platform = "Windows", readOnly = true }));
        api.MapGet("/drives", () => Results.Ok(WindowsStorage.Drives()));
        api.MapPost("/scans", (ScanRequest request) =>
        {
            var drive = WindowsStorage.Drives().FirstOrDefault(item => item.Root.Equals(request.Root, StringComparison.OrdinalIgnoreCase));
            if (drive is null) return Results.BadRequest(new { message = "Select a listed, ready drive." });
            var scan = coordinator.Start(drive);
            return scan is null
                ? Results.Conflict(new { message = "A scan is already running." })
                : Results.Accepted($"/api/scans/{scan.Id}", scan);
        });
        api.MapGet("/scans/{id}", (string id) => coordinator.Status(id) is { } scan ? Results.Ok(scan) : Results.NotFound());
        api.MapPost("/scans/{id}/cancel", (string id) => coordinator.Cancel(id) ? Results.Accepted() : Results.Conflict());
        api.MapGet("/scans/{id}/events", async (string id, HttpContext context, CancellationToken cancel) =>
        {
            var scan = coordinator.Status(id);
            if (scan is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            context.Response.ContentType = "text/event-stream";
            while (scan is not null && !cancel.IsCancellationRequested)
            {
                await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(scan, jsonOptions)}\n\n", cancel);
                await context.Response.Body.FlushAsync(cancel);
                if (scan.Status is not ("queued" or "running")) break;
                await Task.Delay(650, cancel);
                scan = coordinator.Status(id);
            }
        });

        api.MapGet("/storage/overview", (string root) => store.GetOverview(root, coordinator.Active));
        api.MapGet("/storage/history", (string root) => store.History(root));
        api.MapGet("/applications", (string scanId, int? limit, int? offset, string? q) =>
            store.Applications(scanId, Limit(limit), Offset(offset), q?.Trim() ?? ""));
        api.MapGet("/applications/{id}", (string id, string scanId) =>
            store.Application(scanId, id) is { } details ? Results.Ok(details) : Results.NotFound());
        api.MapGet("/directories/{id:long}", (long id, string scanId, int? limit, int? offset) =>
            store.Directory(scanId, id, Limit(limit), Offset(offset)) is { } directory ? Results.Ok(directory) : Results.NotFound());
        api.MapGet("/files/{mode}", (string mode, string scanId, int? limit, int? offset) =>
            mode is "large" or "hidden" or "developer" or "cache"
                ? Results.Ok(store.Files(scanId, mode, Limit(limit), Offset(offset))) : Results.NotFound());
        api.MapGet("/storage/treemap", (string scanId, long? directory, int? limit) =>
            store.Treemap(scanId, directory ?? 1, Limit(limit, 40)));

        app.Map("/api/{**path}", () => Results.NotFound());
        app.UseStaticFiles();
        app.MapGet("/", ServeInterface);
        app.MapGet("/desktop", ServeInterface);

        return app;

        static IResult ServeInterface(HttpContext context)
        {
            var index = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
            context.Response.Headers.CacheControl = "no-cache";
            return File.Exists(index)
                ? Results.File(index, "text/html; charset=utf-8")
                : Results.Problem("The Windocean interface is missing. Rebuild or reinstall the Windows app.");
        }
    }

    private static bool MatchesKey(string? key, byte[] expected) =>
        key?.Length == expected.Length && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(key), expected);

    private static int Limit(int? count, int fallback = 50) => Math.Clamp(count ?? fallback, 1, 100);
    private static int Offset(int? count) => Math.Max(0, count ?? 0);
}

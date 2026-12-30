using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using ShutterstockUploader.Models;

namespace ShutterstockUploader.Services;

public sealed class LocalSyncServer : IDisposable
{
    public const string Prefix = "http://127.0.0.1:47821/";
    private readonly DatabaseService _database;
    private readonly string _statusFilePath;
    private readonly HttpListener _listener = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public bool IsRunning { get; private set; }
    public string LastError { get; private set; } = string.Empty;
    public string StatusFilePath => _statusFilePath;

    public event Action<PortfolioSyncPayload, int, DateTime>? SyncReceived;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public LocalSyncServer(DatabaseService database, string appDataFolder)
    {
        _database = database;
        _statusFilePath = Path.Combine(appDataFolder, "latest_status.json");
    }

    public void Start()
    {
        if (IsRunning) return;

        try
        {
            _listener.Prefixes.Clear();
            _listener.Prefixes.Add(Prefix);
            _listener.Start();
            _cts = new CancellationTokenSource();
            IsRunning = true;
            LastError = string.Empty;
            _loopTask = Task.Run(() => ListenLoopAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            IsRunning = false;
            LastError = ex.Message;
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext? context = null;
            try
            {
                context = await _listener.GetContextAsync();
                _ = HandleRequestAsync(context);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                if (context is not null)
                    SafeClose(context.Response);
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        var req = context.Request;
        var res = context.Response;

        AddCorsHeaders(req, res);

        if (req.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            res.StatusCode = 204;
            SafeClose(res);
            return;
        }

        try
        {
            var path = req.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? string.Empty;

            if (req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && path == "/api/health")
            {
                var counts = await _database.GetLatestTabCountsAsync();
                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    app = "ShutterstockUploader",
                    port = 47821,
                    statusFile = _statusFilePath,
                    counts
                });
                return;
            }

            if (req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && path == "/api/status")
            {
                var statusObj = await BuildStatusSnapshotAsync();
                await WriteJsonAsync(res, 200, statusObj);
                return;
            }

            if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/api/sync")
            {
                using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var payload = JsonSerializer.Deserialize<PortfolioSyncPayload>(body, JsonOptions);

                if (payload is null)
                {
                    await WriteJsonAsync(res, 400, new { ok = false, error = "Invalid JSON payload." });
                    return;
                }

                var (upserted, syncedAtUtc) = await _database.SavePortfolioSyncAsync(payload);
                await WriteLatestStatusFileAsync();

                SyncReceived?.Invoke(payload, upserted, syncedAtUtc);

                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    upserted,
                    syncedAtUtc = syncedAtUtc.ToString("O"),
                    statusFile = _statusFilePath
                });
                return;
            }

            await WriteJsonAsync(res, 404, new { ok = false, error = "Not found" });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(res, 500, new { ok = false, error = ex.Message });
        }
    }

    public async Task WriteLatestStatusFileAsync()
    {
        try
        {
            var status = await BuildStatusSnapshotAsync();
            var json = JsonSerializer.Serialize(status, JsonOptions);
            await File.WriteAllTextAsync(_statusFilePath, json, Encoding.UTF8);
        }
        catch
        {
            // Ignore non-fatal status export errors
        }
    }

    private async Task<object> BuildStatusSnapshotAsync()
    {
        var uploaded = await _database.GetAllUploadedMapAsync();
        var portfolio = await _database.GetPortfolioItemsAsync();
        var counts = await _database.GetLatestTabCountsAsync();

        return new
        {
            generatedAtUtc = DateTime.UtcNow.ToString("O"),
            tabCounts = counts,
            uploadedCount = uploaded.Count,
            portfolioSummary = new
            {
                total = portfolio.Count,
                notSubmitted = portfolio.Count(i => i.TabState == "not_submitted"),
                pending = portfolio.Count(i => i.TabState == "pending"),
                accepted = portfolio.Count(i => i.TabState == "accepted"),
                rejected = portfolio.Count(i => i.TabState == "rejected"),
                catalog = portfolio.Count(i => i.TabState == "catalog")
            },
            uploadedFiles = uploaded.Values.Select(v => new
            {
                v.FileName,
                v.Category,
                v.Source,
                v.UploadedAtUtc
            }),
            portfolioItems = portfolio.Select(p => new
            {
                p.ShutterstockId,
                p.FileName,
                p.TabState,
                p.StatusText,
                p.RejectionReason,
                p.MediaType,
                lastSeenUtc = p.LastSeenUtc
            })
        };
    }

    private static void AddCorsHeaders(HttpListenerRequest req, HttpListenerResponse res)
    {
        var origin = req.Headers["Origin"];
        if (string.IsNullOrEmpty(origin) ||
            origin.Equals("https://submit.shutterstock.com", StringComparison.OrdinalIgnoreCase) ||
            origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
        {
            res.Headers["Access-Control-Allow-Origin"] = string.IsNullOrEmpty(origin) ? "*" : origin;
            res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
            res.Headers["Access-Control-Allow-Private-Network"] = "true";
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        res.StatusCode = statusCode;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        SafeClose(res);
    }

    private static void SafeClose(HttpListenerResponse res)
    {
        try { res.Close(); } catch { }
    }

    public void Dispose()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _cts?.Dispose();
    }
}

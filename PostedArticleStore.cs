using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SportsNewsBot.Services;

public interface IPostedArticleStore
{
    bool WasPosted(string url);

    /// <summary>Persists the given URLs as posted (survives restarts) — call only after
    /// they've actually been sent, not merely fetched/summarized.</summary>
    Task MarkPostedAsync(IEnumerable<string> urls, CancellationToken ct = default);
}

/// <summary>
/// Tracks which article URLs have already been posted, persisted to a JSON file so dedup
/// survives restarts — needed because the daily timer and the on-demand /sportsnews command
/// both pull from the same rolling 24h RSS window and would otherwise repost the same
/// articles. Entries older than RetentionDays are pruned on load/save so the file doesn't
/// grow forever.
/// </summary>
public sealed class PostedArticleStore : IPostedArticleStore
{
    private const int RetentionDays = 14;

    private readonly string _filePath;
    private readonly ILogger<PostedArticleStore> _logger;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _posted;

    public PostedArticleStore(IHostEnvironment env, ILogger<PostedArticleStore> logger)
    {
        _filePath = Path.Combine(env.ContentRootPath, "posted-articles.json");
        _logger = logger;
        _posted = Load(_filePath, logger);
    }

    public bool WasPosted(string url) => _posted.ContainsKey(url);

    public async Task MarkPostedAsync(IEnumerable<string> urls, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var url in urls)
            _posted[url] = now;

        PruneOld(_posted);

        await _saveLock.WaitAsync(ct);
        try
        {
            var json = JsonSerializer.Serialize(_posted);
            await File.WriteAllTextAsync(_filePath, json, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save posted-articles store to {Path}", _filePath);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private static ConcurrentDictionary<string, DateTimeOffset> Load(string path, ILogger logger)
    {
        if (!File.Exists(path))
            return new ConcurrentDictionary<string, DateTimeOffset>();

        try
        {
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(json) ?? new();
            var result = new ConcurrentDictionary<string, DateTimeOffset>(loaded);
            PruneOld(result);
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load posted-articles store from {Path}; starting fresh", path);
            return new ConcurrentDictionary<string, DateTimeOffset>();
        }
    }

    private static void PruneOld(ConcurrentDictionary<string, DateTimeOffset> posted)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
        foreach (var (url, postedAt) in posted)
        {
            if (postedAt < cutoff)
                posted.TryRemove(url, out _);
        }
    }
}

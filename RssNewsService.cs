using System.Net;
using System.ServiceModel.Syndication;
using System.Xml;
using Microsoft.Extensions.Logging;
using SportsNewsBot.Models;

namespace SportsNewsBot.Services;

public interface IRssNewsService
{
    Task<IReadOnlyList<Article>> GetArticlesAsync(IReadOnlyList<FeedSource> feeds, int maxArticles, CancellationToken ct = default);
}

/// <summary>
/// Pulls articles from whatever feeds it's given. Deliberately dumb and deterministic —
/// no LLM involvement here, just parsing. Takes feeds as a parameter (rather than owning
/// a single global list) so it can be called once per sport with that sport's own feeds.
/// </summary>
public sealed class RssNewsService : IRssNewsService
{
    private readonly HttpClient _http;
    private readonly ILogger<RssNewsService> _logger;

    public RssNewsService(HttpClient http, ILogger<RssNewsService> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<IReadOnlyList<Article>> GetArticlesAsync(
        IReadOnlyList<FeedSource> feeds, int maxArticles, CancellationToken ct = default)
    {
        var results = new List<Article>();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-1);

        foreach (var feed in feeds)
        {
            try
            {
                await using var stream = await _http.GetStreamAsync(feed.Url, ct);
                using var xmlReader = XmlReader.Create(stream);
                var syndicationFeed = SyndicationFeed.Load(xmlReader);

                if (syndicationFeed is null)
                {
                    _logger.LogWarning("Feed {FeedName} returned no data", feed.Name);
                    continue;
                }

                foreach (var item in syndicationFeed.Items)
                {
                    var publishedAt = item.PublishDate != default ? item.PublishDate : (DateTimeOffset?)null;

                    // Skip stale items so a slow day doesn't reprint yesterday's news.
                    if (publishedAt is not null && publishedAt < cutoff)
                        continue;

                    var link = item.Links.FirstOrDefault()?.Uri?.ToString();
                    if (string.IsNullOrWhiteSpace(link))
                        continue;

                    results.Add(new Article
                    {
                        // Some feeds (e.g. Yahoo) double-encode entities inside CDATA, so the raw
                        // text can literally contain "&#39;" etc. — decode defensively.
                        Title = WebUtility.HtmlDecode(item.Title?.Text) ?? "(untitled)",
                        Url = link,
                        SourceName = feed.Name,
                        RawDescription = WebUtility.HtmlDecode(item.Summary?.Text),
                        PublishedAt = publishedAt
                    });
                }
            }
            catch (Exception ex)
            {
                // One bad feed shouldn't take down the whole run.
                _logger.LogError(ex, "Failed to fetch/parse feed {FeedName} ({FeedUrl})", feed.Name, feed.Url);
            }
        }

        return results
            .OrderByDescending(a => a.PublishedAt)
            .Take(maxArticles)
            .ToList();
    }
}

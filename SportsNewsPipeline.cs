using Discord;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SportsNewsBot.Models;

namespace SportsNewsBot.Services;

public interface ISportsNewsPipeline
{
    /// <summary>Runs fetch -> dedup -> summarize -> build embeds for one sport. Does not post
    /// anywhere, but does mark returned articles as posted (assumes the caller will actually
    /// send them right after, same as every current caller does).</summary>
    Task<IReadOnlyList<Embed>> RunForSportAsync(SportChannelConfig sport, CancellationToken ct = default);
}

/// <summary>
/// The one place that knows how to go from "a sport's feed list" to "ready-to-post embeds."
/// Called once per sport, both by the daily timer loop and by the /sportsnews slash command,
/// so there's a single code path for "what counts as news and how it's summarized."
/// </summary>
public sealed class SportsNewsPipeline : ISportsNewsPipeline
{
    private readonly IRssNewsService _rss;
    private readonly ISummarizationService _summarizer;
    private readonly IPostedArticleStore _postedStore;
    private readonly SportChannelsOptions _options;
    private readonly ILogger<SportsNewsPipeline> _logger;

    public SportsNewsPipeline(
        IRssNewsService rss,
        ISummarizationService summarizer,
        IPostedArticleStore postedStore,
        IOptions<SportChannelsOptions> options,
        ILogger<SportsNewsPipeline> logger)
    {
        _rss = rss;
        _summarizer = summarizer;
        _postedStore = postedStore;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<Embed>> RunForSportAsync(SportChannelConfig sport, CancellationToken ct = default)
    {
        var articles = await _rss.GetArticlesAsync(sport.Feeds, _options.MaxArticlesPerRun, ct);
        _logger.LogInformation("{Sport}: fetched {Count} articles", sport.Name, articles.Count);

        var freshArticles = articles.Where(a => !_postedStore.WasPosted(a.Url)).ToList();
        if (freshArticles.Count < articles.Count)
            _logger.LogInformation("{Sport}: skipping {Skipped} already-posted article(s)",
                sport.Name, articles.Count - freshArticles.Count);

        if (freshArticles.Count == 0)
            return Array.Empty<Embed>();

        await _summarizer.SummarizeAsync(freshArticles, ct);

        var embeds = new List<Embed>();

        var overview = await _summarizer.SummarizeOverallAsync(sport.Name, freshArticles, ct);
        if (!string.IsNullOrWhiteSpace(overview))
            embeds.Add(BuildOverviewEmbed(sport.Name, overview));

        embeds.AddRange(freshArticles.Select(BuildEmbed));

        await _postedStore.MarkPostedAsync(freshArticles.Select(a => a.Url), ct);

        return embeds;
    }

    private static Embed BuildOverviewEmbed(string sportName, string overview) =>
        new EmbedBuilder()
            .WithTitle($"{sportName}: Today's Recap")
            .WithDescription(Truncate(overview, 4096))
            .WithColor(Color.Gold)
            .Build();

    private static Embed BuildEmbed(Article article)
    {
        var builder = new EmbedBuilder()
            .WithTitle(Truncate(article.Title, 256))
            .WithUrl(article.Url)
            .WithDescription(Truncate(article.Summary ?? article.RawDescription ?? "", 2048))
            .WithFooter(article.SourceName)
            .WithColor(Color.Blue);

        if (article.PublishedAt is { } publishedAt)
            builder.WithTimestamp(publishedAt);

        return builder.Build();
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";
}

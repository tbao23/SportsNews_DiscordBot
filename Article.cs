namespace SportsNewsBot.Models;

/// <summary>One RSS item, optionally summarized in place by ISummarizationService.</summary>
public sealed class Article
{
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required string SourceName { get; init; }
    public string? RawDescription { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Set by ISummarizationService; null until summarized.</summary>
    public string? Summary { get; set; }
}

using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SportsNewsBot.Models;

namespace SportsNewsBot.Services;

public interface ISummarizationService
{
    /// <summary>Summarizes each article in place, setting Article.Summary. Best-effort: a
    /// failure on one article leaves it with its RawDescription rather than failing the batch.</summary>
    Task SummarizeAsync(IReadOnlyList<Article> articles, CancellationToken ct = default);

    /// <summary>One synthesized paragraph recapping the day's articles for a sport — call after
    /// SummarizeAsync so it can draw on the per-article summaries. Returns null on failure
    /// (caller should just skip the overview, not fail the whole run).</summary>
    Task<string?> SummarizeOverallAsync(string sportName, IReadOnlyList<Article> articles, CancellationToken ct = default);
}

/// <summary>
/// Summarizes articles via the Gemini API's generateContent endpoint. Request/response shape
/// verified live against the real API (POST /v1beta/models/{model}:generateContent) rather
/// than assumed from docs.
/// </summary>
public sealed class GeminiSummarizationService : ISummarizationService
{
    private const string BaseUrl = "https://generativelanguage.googleapis.com";

    // Verified live: gemini-3.1-flash-lite's free tier caps at 15 requests/minute, and a
    // single "/sportsnews" run with no sport filter fires many calls (6 sports x up to
    // MaxArticlesPerRun, plus one overview call per sport) back-to-back — comfortably blowing
    // past that without throttling (confirmed via real 429 "Quota exceeded... limit: 15"
    // responses). 4.5s spacing keeps us under 15/min with margin. Static/shared across
    // instances (this service is Transient via AddHttpClient) since a single command
    // invocation reuses one instance across all 6 sports, but a static gate also protects
    // against overlap with the separate daily-post path.
    private static readonly SemaphoreSlim RateLimitLock = new(1, 1);
    private static readonly TimeSpan MinCallSpacing = TimeSpan.FromSeconds(4.5);
    private static DateTimeOffset _lastCallAt = DateTimeOffset.MinValue;

    private readonly HttpClient _http;
    private readonly GeminiOptions _options;
    private readonly ILogger<GeminiSummarizationService> _logger;

    public GeminiSummarizationService(HttpClient http, IOptions<GeminiOptions> options, ILogger<GeminiSummarizationService> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task SummarizeAsync(IReadOnlyList<Article> articles, CancellationToken ct = default)
    {
        foreach (var article in articles)
        {
            var sourceText = article.RawDescription;
            if (string.IsNullOrWhiteSpace(sourceText))
                continue;

            try
            {
                var prompt = "Summarize the following news article in 2-3 concise sentences. " +
                             $"No preamble, just the summary.\n\nTitle: {article.Title}\n\n{sourceText}";
                article.Summary = await CallGeminiAsync(prompt, _options.MaxOutputTokens, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Summarization failed for '{Title}'; falling back to raw description", article.Title);
            }
        }
    }

    public async Task<string?> SummarizeOverallAsync(string sportName, IReadOnlyList<Article> articles, CancellationToken ct = default)
    {
        var withText = articles.Where(a => !string.IsNullOrWhiteSpace(a.Summary ?? a.RawDescription)).ToList();
        if (withText.Count == 0)
            return null;

        var bullets = string.Join("\n", withText.Select(a => $"- {a.Title}: {a.Summary ?? a.RawDescription}"));
        var prompt = $"Here are today's {sportName} headlines with brief summaries:\n\n{bullets}\n\n" +
                     $"Write one cohesive paragraph (4-6 sentences) recapping today in {sportName}, weaving " +
                     "these stories together naturally. No preamble, no bullet points, no headers — just the paragraph.";

        try
        {
            // Synthesizing several articles into one paragraph needs more room than a single
            // article's summary.
            return await CallGeminiAsync(prompt, Math.Max(_options.MaxOutputTokens * 2, 400), ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Overall summary failed for {Sport}", sportName);
            return null;
        }
    }

    private static async Task WaitForRateLimitAsync(CancellationToken ct)
    {
        await RateLimitLock.WaitAsync(ct);
        try
        {
            var wait = MinCallSpacing - (DateTimeOffset.UtcNow - _lastCallAt);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _lastCallAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            RateLimitLock.Release();
        }
    }

    private async Task<string?> CallGeminiAsync(string prompt, int maxOutputTokens, CancellationToken ct)
    {
        await WaitForRateLimitAsync(ct);

        var requestBody = new GenerateContentRequest
        {
            Contents = [new GeminiContent { Parts = [new GeminiPart { Text = prompt }] }],
            GenerationConfig = new GenerationConfig { MaxOutputTokens = maxOutputTokens }
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"{BaseUrl}/v1beta/models/{_options.Model}:generateContent");
        request.Headers.Add("x-goog-api-key", _options.ApiKey);
        request.Content = JsonContent.Create(requestBody);

        using var response = await _http.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            _logger.LogError("Gemini API returned {Status}: {Body}", response.StatusCode, body);
            return null;
        }

        var result = await response.Content.ReadFromJsonAsync<GenerateContentResponse>(cancellationToken: ct);
        return result?.Candidates?.FirstOrDefault()?.Content?.Parts?.FirstOrDefault()?.Text?.Trim();
    }

    // DTOs match the live-verified contract of POST /v1beta/models/{model}:generateContent.
    // Unrecognized response fields (e.g. thoughtSignature, usageMetadata) are ignored by
    // System.Text.Json's default deserialization — no need to model everything Gemini returns.

    private sealed class GenerateContentRequest
    {
        [JsonPropertyName("contents")]
        public required List<GeminiContent> Contents { get; init; }

        [JsonPropertyName("generationConfig")]
        public GenerationConfig? GenerationConfig { get; init; }
    }

    private sealed class GeminiContent
    {
        [JsonPropertyName("parts")]
        public required List<GeminiPart> Parts { get; init; }
    }

    private sealed class GeminiPart
    {
        [JsonPropertyName("text")]
        public required string Text { get; init; }
    }

    private sealed class GenerationConfig
    {
        [JsonPropertyName("maxOutputTokens")]
        public int? MaxOutputTokens { get; init; }
    }

    private sealed class GenerateContentResponse
    {
        [JsonPropertyName("candidates")]
        public List<Candidate>? Candidates { get; init; }
    }

    private sealed class Candidate
    {
        [JsonPropertyName("content")]
        public GeminiContent? Content { get; init; }
    }
}

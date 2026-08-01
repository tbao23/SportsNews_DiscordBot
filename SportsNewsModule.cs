using Discord.Interactions;
using Microsoft.Extensions.Logging;
using SportsNewsBot.Services;

namespace SportsNewsBot.Discord;

/// <summary>
/// On-demand version of the daily job. Posts into each sport's own channel (not the
/// channel the command was run from), same as the scheduled run does.
/// </summary>
public sealed class SportsNewsModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ISportsNewsPipeline _pipeline;
    private readonly IGuildSetupService _setup;
    private readonly ILogger<SportsNewsModule> _logger;

    public SportsNewsModule(ISportsNewsPipeline pipeline, IGuildSetupService setup, ILogger<SportsNewsModule> logger)
    {
        _pipeline = pipeline;
        _setup = setup;
        _logger = logger;
    }

    [SlashCommand("sportsnews", "Fetch and post today's headlines now. Leave sport blank to run all of them.")]
    public async Task SportsNewsAsync(
        [Summary("sport", "e.g. nfl, nba, mma, nhl, mlb, wwe — leave blank for all")] string? sport = null)
    {
        await DeferAsync(ephemeral: true);

        var targets = string.IsNullOrWhiteSpace(sport)
            ? _setup.SportChannels
            : _setup.SportChannels
                .Where(s => s.Config.Name.Contains(sport, StringComparison.OrdinalIgnoreCase)
                         || s.Config.ChannelName.Contains(sport, StringComparison.OrdinalIgnoreCase))
                .ToList();

        if (targets.Count == 0)
        {
            await FollowupAsync($"No configured sport matches \"{sport}\".", ephemeral: true);
            return;
        }

        var posted = new List<string>();
        var failed = new List<string>();
        foreach (var target in targets)
        {
            try
            {
                var embeds = await _pipeline.RunForSportAsync(target.Config, CancellationToken.None);
                foreach (var embed in embeds)
                    await target.Channel.SendMessageAsync(embed: embed);

                if (embeds.Count > 0)
                    posted.Add($"{target.Channel.Mention} ({embeds.Count})");
            }
            catch (Exception ex)
            {
                // Deferred interaction needs a followup no matter what happens below, or the
                // user is left with a permanently "thinking..." spinner.
                _logger.LogError(ex, "Posting failed for {Sport}", target.Config.Name);
                failed.Add(target.Config.Name);
            }
        }

        var parts = new List<string>();
        if (posted.Count > 0)
            parts.Add($"Posted: {string.Join(", ", posted)}");
        if (failed.Count > 0)
            parts.Add($"Failed: {string.Join(", ", failed)}");
        if (parts.Count == 0)
            parts.Add("No new articles found right now.");

        await FollowupAsync(string.Join(" | ", parts), ephemeral: true);
    }
}

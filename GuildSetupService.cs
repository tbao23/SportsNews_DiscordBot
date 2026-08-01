using System.Text;
using Discord;
using Discord.Rest;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SportsNewsBot.Models;

namespace SportsNewsBot.Services;

public sealed class ResolvedSportChannel
{
    public required SportChannelConfig Config { get; init; }
    public required ITextChannel Channel { get; init; }
    public required IRole Role { get; init; }
}

public interface IGuildSetupService
{
    IReadOnlyList<ResolvedSportChannel> SportChannels { get; }
    ulong? RoleSelectChannelId { get; }
    ulong? RoleSelectMessageId { get; }

    /// <summary>Idempotent: safe to call every time the bot connects. Creates only what's missing.</summary>
    Task EnsureSetupAsync(RestGuild guild, CancellationToken ct = default);
}

/// <summary>
/// Runs when the bot connects (and again on every reconnect that redownloads guild data —
/// Discord.Net's Ready event isn't strictly once-per-process-lifetime). For each configured
/// sport, finds-or-creates its role and text channel (grouped under a category), then
/// finds-or-creates a single pinned message listing all sports with one reaction per sport.
/// Re-running on restart won't duplicate anything — existing channels/roles/messages are
/// matched by name/marker and reused.
///
/// Takes a RestGuild (fetched fresh over REST by the caller) rather than the gateway's
/// cached SocketGuild — verified live that the socket cache can be incompletely populated
/// right as the connection comes up (observed as "Error handling Dispatch (GUILD_AVAILABLE)"
/// immediately followed by this service creating duplicate channels/roles because the cached
/// TextChannels/Roles collections appeared empty). A fresh REST fetch sidesteps that race
/// regardless of its underlying cause.
/// </summary>
public sealed class GuildSetupService : IGuildSetupService
{
    // Embedded in the role-select message's footer so we can find it again on restart
    // without needing our own persistent storage.
    private const string RoleSelectFooterMarker = "sportsnewsbot:role-select-v1";

    private readonly SportChannelsOptions _sportOptions;
    private readonly RoleSelectionOptions _roleSelectionOptions;
    private readonly ILogger<GuildSetupService> _logger;

    // Reference (not struct) assignment is atomic in .NET, and each field below is only ever
    // replaced wholesale (never mutated in place) — so a reader on another thread (e.g.
    // ReactionRoleHandler reacting to a message, or the daily post timer) always sees either
    // a fully-old or fully-new snapshot, never a torn one, even if EnsureSetupAsync reruns
    // concurrently after a gateway reconnect.
    private volatile IReadOnlyList<ResolvedSportChannel> _sportChannels = Array.Empty<ResolvedSportChannel>();
    private volatile RoleSelectInfo? _roleSelectInfo;

    public IReadOnlyList<ResolvedSportChannel> SportChannels => _sportChannels;
    public ulong? RoleSelectChannelId => _roleSelectInfo?.ChannelId;
    public ulong? RoleSelectMessageId => _roleSelectInfo?.MessageId;

    public GuildSetupService(
        IOptions<SportChannelsOptions> sportOptions,
        IOptions<RoleSelectionOptions> roleSelectionOptions,
        ILogger<GuildSetupService> logger)
    {
        _sportOptions = sportOptions.Value;
        _roleSelectionOptions = roleSelectionOptions.Value;
        _logger = logger;
    }

    public async Task EnsureSetupAsync(RestGuild guild, CancellationToken ct = default)
    {
        var resolved = new List<ResolvedSportChannel>();

        ICategoryChannel? category = null;
        if (!string.IsNullOrWhiteSpace(_roleSelectionOptions.CategoryName))
            category = await FindOrCreateCategoryAsync(guild, _roleSelectionOptions.CategoryName);

        var existingChannels = await guild.GetTextChannelsAsync();

        foreach (var sport in _sportOptions.Sports)
        {
            IRole role = (IRole?)guild.Roles.FirstOrDefault(r => r.Name == sport.RoleName)
                ?? await guild.CreateRoleAsync(sport.RoleName, GuildPermissions.None, Color.Blue,
                    isHoisted: false, isMentionable: true);

            var channelSlug = Slugify(sport.ChannelName);
            ITextChannel channel = (ITextChannel?)existingChannels.FirstOrDefault(c => c.Name == channelSlug)
                ?? await guild.CreateTextChannelAsync(sport.ChannelName, props =>
                {
                    if (category is not null) props.CategoryId = category.Id;
                });

            resolved.Add(new ResolvedSportChannel { Config = sport, Channel = channel, Role = role });
            _logger.LogInformation("Resolved {Sport} -> #{Channel} / @{Role}", sport.Name, channel.Name, role.Name);
        }

        _sportChannels = resolved;

        await EnsureRoleSelectMessageAsync(guild, category, existingChannels, resolved, ct);
    }

    private static async Task<ICategoryChannel> FindOrCreateCategoryAsync(RestGuild guild, string name)
    {
        var existing = await guild.GetCategoryChannelsAsync();
        ICategoryChannel category = (ICategoryChannel?)existing.FirstOrDefault(c => c.Name == name)
            ?? await guild.CreateCategoryChannelAsync(name);
        return category;
    }

    private async Task EnsureRoleSelectMessageAsync(
        RestGuild guild, ICategoryChannel? category, IReadOnlyCollection<RestTextChannel> existingChannels,
        IReadOnlyList<ResolvedSportChannel> resolved, CancellationToken ct)
    {
        var channelSlug = Slugify(_roleSelectionOptions.ChannelName);
        ITextChannel channel = (ITextChannel?)existingChannels.FirstOrDefault(c => c.Name == channelSlug)
            ?? await guild.CreateTextChannelAsync(_roleSelectionOptions.ChannelName, props =>
            {
                if (category is not null) props.CategoryId = category.Id;
            });

        var pins = await channel.GetPinnedMessagesAsync();
        var existing = pins.FirstOrDefault(m =>
            m.Author.IsBot && m.Embeds.Any(e => e.Footer?.Text == RoleSelectFooterMarker));

        if (existing is not null)
        {
            _roleSelectInfo = new RoleSelectInfo { ChannelId = channel.Id, MessageId = existing.Id };
            _logger.LogInformation("Found existing role-select message {MessageId} in #{Channel}", existing.Id, channel.Name);

            // Sports config can change between restarts (README documents "add a sport,
            // restart" as sufficient) — keep the already-pinned message in sync rather than
            // silently leaving new sports without a reaction.
            if (existing is IUserMessage existingMessage)
                await SyncRoleSelectMessageAsync(existingMessage, resolved);

            return;
        }

        var description = BuildRoleSelectDescription(resolved);
        var embed = BuildRoleSelectEmbed(description);
        var message = await channel.SendMessageAsync(embed: embed);

        foreach (var sport in resolved)
        {
            try
            {
                await message.AddReactionAsync(new Emoji(sport.Config.Emoji));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to add reaction {Emoji} for {Sport} — check it's a valid unicode emoji",
                    sport.Config.Emoji, sport.Config.Name);
            }
        }

        await message.PinAsync();

        _roleSelectInfo = new RoleSelectInfo { ChannelId = channel.Id, MessageId = message.Id };
        _logger.LogInformation("Created role-select message {MessageId} in #{Channel}", message.Id, channel.Name);
    }

    private async Task SyncRoleSelectMessageAsync(IUserMessage message, IReadOnlyList<ResolvedSportChannel> resolved)
    {
        var description = BuildRoleSelectDescription(resolved);
        var currentDescription = message.Embeds.FirstOrDefault(e => e.Footer?.Text == RoleSelectFooterMarker)?.Description;

        if (currentDescription != description)
        {
            var embed = BuildRoleSelectEmbed(description);
            await message.ModifyAsync(m => m.Embed = embed);
            _logger.LogInformation("Updated role-select message {MessageId} — sport list changed", message.Id);
        }

        var alreadyReacted = message.Reactions
            .Where(r => r.Value.IsMe)
            .Select(r => r.Key.Name)
            .ToHashSet();

        foreach (var sport in resolved)
        {
            if (alreadyReacted.Contains(sport.Config.Emoji))
                continue;

            try
            {
                await message.AddReactionAsync(new Emoji(sport.Config.Emoji));
                _logger.LogInformation("Added missing reaction {Emoji} for new sport {Sport} to existing role-select message",
                    sport.Config.Emoji, sport.Config.Name);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to add reaction {Emoji} for {Sport} to existing role-select message",
                    sport.Config.Emoji, sport.Config.Name);
            }
        }
    }

    // Returns the *complete* embed description (not just the sport list) so the sync path's
    // string comparison is apples-to-apples against message.Embeds[].Description — verified
    // live that comparing just the sport-list fragment against the full description caused
    // SyncRoleSelectMessageAsync to think something changed on every single run.
    private static string BuildRoleSelectDescription(IReadOnlyList<ResolvedSportChannel> resolved)
    {
        var sportList = string.Join("\n", resolved.Select(r => $"{r.Config.Emoji}  —  {r.Config.Name}"));
        return $"React to get the matching role and see that sport's channel.\n\n{sportList}";
    }

    private static Embed BuildRoleSelectEmbed(string description) =>
        new EmbedBuilder()
            .WithTitle("Pick your sports")
            .WithDescription(description)
            .WithFooter(RoleSelectFooterMarker)
            .WithColor(Color.Purple)
            .Build();

    /// <summary>
    /// Approximates Discord's text-channel name normalization: lowercase, non-alphanumeric
    /// runs collapsed to a single hyphen, no leading/trailing hyphen. Good enough to match
    /// what CreateTextChannelAsync will actually produce for the plain names this bot uses.
    /// </summary>
    private static string Slugify(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        var lastWasHyphen = false;

        foreach (var ch in lower)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                sb.Append(ch);
                lastWasHyphen = false;
            }
            else if (!lastWasHyphen)
            {
                sb.Append('-');
                lastWasHyphen = true;
            }
        }

        return sb.ToString().Trim('-');
    }

    private sealed class RoleSelectInfo
    {
        public required ulong ChannelId { get; init; }
        public required ulong MessageId { get; init; }
    }
}

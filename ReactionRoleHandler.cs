using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using SportsNewsBot.Services;

namespace SportsNewsBot.Discord;

/// <summary>
/// Subscribes to the client's reaction events in its constructor — register this as a
/// singleton and resolve it once at startup (see SportsNewsWorker) so the subscription
/// actually happens even though nothing calls its methods directly.
/// </summary>
public sealed class ReactionRoleHandler
{
    private readonly DiscordSocketClient _client;
    private readonly IGuildSetupService _setup;
    private readonly ILogger<ReactionRoleHandler> _logger;

    public ReactionRoleHandler(DiscordSocketClient client, IGuildSetupService setup, ILogger<ReactionRoleHandler> logger)
    {
        _client = client;
        _setup = setup;
        _logger = logger;

        _client.ReactionAdded += (msg, chan, reaction) => HandleAsync(chan, reaction, add: true);
        _client.ReactionRemoved += (msg, chan, reaction) => HandleAsync(chan, reaction, add: false);
    }

    private async Task HandleAsync(Cacheable<IMessageChannel, ulong> cachedChannel, SocketReaction reaction, bool add)
    {
        _logger.LogInformation(
            "Reaction {Action}: message {MessageId}, emote '{Emote}', user {UserId} (expecting message {ExpectedMessageId})",
            add ? "added" : "removed", reaction.MessageId, reaction.Emote.Name, reaction.UserId, _setup.RoleSelectMessageId);

        // Ignore the bot's own reactions (added when building the message) and anything
        // that isn't on the one message we care about.
        if (reaction.UserId == _client.CurrentUser.Id)
            return;

        if (_setup.RoleSelectMessageId is not { } roleMessageId || reaction.MessageId != roleMessageId)
        {
            _logger.LogInformation("Ignoring: not the role-select message");
            return;
        }

        var match = _setup.SportChannels.FirstOrDefault(s =>
            reaction.Emote is Emoji e && e.Name == s.Config.Emoji);
        if (match is null)
        {
            _logger.LogInformation("Ignoring: emote '{Emote}' didn't match any configured sport emoji", reaction.Emote.Name);
            return;
        }

        if (await cachedChannel.GetOrDownloadAsync() is not SocketTextChannel textChannel)
        {
            _logger.LogInformation("Ignoring: channel could not be resolved as a SocketTextChannel");
            return;
        }

        IGuildUser? guildUser = textChannel.Guild.GetUser(reaction.UserId)
            ?? await ((IGuild)textChannel.Guild).GetUserAsync(reaction.UserId);
        if (guildUser is null)
        {
            _logger.LogInformation("Ignoring: could not resolve guild user {UserId}", reaction.UserId);
            return;
        }

        try
        {
            if (add)
                await guildUser.AddRoleAsync(match.Role);
            else
                await guildUser.RemoveRoleAsync(match.Role);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to {Action} role '{Role}' for user {User}. Most likely cause: the bot's " +
                "own role needs to be positioned ABOVE '{Role}' in Server Settings > Roles.",
                add ? "add" : "remove", match.Role.Name, reaction.UserId, match.Role.Name);
        }
    }
}

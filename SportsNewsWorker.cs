using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SportsNewsBot.Models;
using SportsNewsBot.Services;

namespace SportsNewsBot.Discord;

/// <summary>
/// Single long-running process: connects to the gateway (so slash commands and reactions
/// work), runs guild setup once ready, and owns a daily timer that posts each sport's
/// headlines to that sport's own channel.
/// </summary>
public sealed class SportsNewsWorker : BackgroundService
{
    private readonly DiscordSocketClient _client;
    private readonly InteractionService _interactions;
    private readonly IGuildSetupService _guildSetup;
    private readonly IServiceProvider _services;
    private readonly DiscordOptions _discordOptions;
    private readonly ScheduleOptions _scheduleOptions;
    private readonly TimeZoneInfo _scheduleTimeZone;
    private readonly ILogger<SportsNewsWorker> _logger;
    // RunContinuationsAsynchronously: TrySetResult happens on Discord.Net's gateway dispatch
    // thread (from OnReadyAsync) — without this, ExecuteAsync's continuation (guild command
    // registration, daily loop) would run synchronously on that same thread.
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SportsNewsWorker(
        DiscordSocketClient client,
        InteractionService interactions,
        IGuildSetupService guildSetup,
        ReactionRoleHandler reactionRoleHandler, // resolved here purely to force its constructor to run and subscribe
        IServiceProvider services,
        IOptions<DiscordOptions> discordOptions,
        IOptions<ScheduleOptions> scheduleOptions,
        ILogger<SportsNewsWorker> logger)
    {
        _client = client;
        _interactions = interactions;
        _guildSetup = guildSetup;
        _services = services;
        _discordOptions = discordOptions.Value;
        _scheduleOptions = scheduleOptions.Value;
        _scheduleTimeZone = TimeZoneInfo.FindSystemTimeZoneById(_scheduleOptions.TimeZoneId);
        _logger = logger;
        _ = reactionRoleHandler;

        _client.Log += LogAsync;
        _client.Ready += OnReadyAsync;
        _client.InteractionCreated += OnInteractionCreatedAsync;

        // Many interaction failures (precondition checks, parameter parsing, unhandled
        // exceptions inside a command method) are reported here as a failed IResult rather
        // than thrown — without this, they're invisible in the logs entirely.
        _interactions.SlashCommandExecuted += OnSlashCommandExecutedAsync;
    }

    private Task OnSlashCommandExecutedAsync(SlashCommandInfo command, IInteractionContext context, IResult result)
    {
        if (!result.IsSuccess)
        {
            _logger.LogError("Slash command {Command} failed: {ErrorType} — {ErrorReason}",
                command.Name, result.Error, result.ErrorReason);
        }
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var modules = await _interactions.AddModulesAsync(typeof(SportsNewsWorker).Assembly, _services);
        _logger.LogInformation("Loaded {Count} interaction module(s): {Modules}",
            modules.Count(), string.Join(", ", modules.Select(m => m.Name)));

        await _client.LoginAsync(TokenType.Bot, _discordOptions.BotToken);
        await _client.StartAsync();

        await _readyTcs.Task.WaitAsync(stoppingToken);

        // Guild-scoped registration propagates instantly (good for dev). Switch to
        // RegisterCommandsGloballyAsync() for production — can take up to an hour to show up.
        var registered = await _interactions.RegisterCommandsToGuildAsync(_discordOptions.GuildId);
        _logger.LogInformation("Registered {Count} command(s) to guild {GuildId}: {Commands}",
            registered.Count, _discordOptions.GuildId, string.Join(", ", registered.Select(c => c.Name)));

        await RunDailyScheduleLoopAsync(stoppingToken);
    }

    private async Task RunDailyScheduleLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = TimeUntilNextRun(DateTimeOffset.UtcNow, _scheduleOptions.DailyPostTimeLocal, _scheduleTimeZone);
            _logger.LogInformation("Next scheduled post in {Delay}", delay);

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await PostDailySummaryAsync(ct);
        }
    }

    /// <summary>
    /// Computed against a named time zone (not a fixed UTC offset) so the daily post stays
    /// pinned to the same local wall-clock time across DST transitions with no manual
    /// adjustment twice a year.
    /// </summary>
    internal static TimeSpan TimeUntilNextRun(DateTimeOffset nowUtc, TimeSpan dailyTimeLocal, TimeZoneInfo timeZone)
    {
        var nowLocal = TimeZoneInfo.ConvertTime(nowUtc, timeZone);
        var todayRunLocal = new DateTime(nowLocal.Year, nowLocal.Month, nowLocal.Day, 0, 0, 0, DateTimeKind.Unspecified) + dailyTimeLocal;

        var nextRunUtc = TimeZoneInfo.ConvertTimeToUtc(todayRunLocal, timeZone);
        if (nextRunUtc <= nowUtc)
            nextRunUtc = TimeZoneInfo.ConvertTimeToUtc(todayRunLocal.AddDays(1), timeZone);

        return nextRunUtc - nowUtc;
    }

    private async Task PostDailySummaryAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var pipeline = scope.ServiceProvider.GetRequiredService<ISportsNewsPipeline>();

        foreach (var sport in _guildSetup.SportChannels)
        {
            try
            {
                var embeds = await pipeline.RunForSportAsync(sport.Config, ct);
                if (embeds.Count == 0)
                {
                    _logger.LogInformation("{Sport}: no new articles this run; skipping post.", sport.Config.Name);
                    continue;
                }

                foreach (var embed in embeds)
                    await sport.Channel.SendMessageAsync(embed: embed);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Daily post run failed for {Sport}", sport.Config.Name);
            }
        }
    }

    private Task OnReadyAsync()
    {
        // EnsureSetupAsync makes several sequential REST calls (create channels/roles/message)
        // — awaiting it directly here blocks Discord.Net's gateway dispatch loop until it
        // finishes (confirmed live: "A Ready handler is blocking the gateway task", plus
        // dispatch errors on our own AddReactionAsync calls queued behind it). Same fire-and-
        // return pattern as OnInteractionCreatedAsync below.
        _ = Task.Run(async () =>
        {
            try
            {
                // Cheap membership check against the socket cache first — this only needs to
                // know "are we in this guild at all", which populates fine even when the
                // fuller channel/role cache doesn't. Actual setup work fetches a fresh RestGuild
                // (see EnsureSetupAsync) rather than trusting that same socket cache further.
                if (_client.GetGuild(_discordOptions.GuildId) is null)
                {
                    _logger.LogError("Configured GuildId {GuildId} not found — is the bot invited to that server?", _discordOptions.GuildId);
                }
                else
                {
                    var guild = await _client.Rest.GetGuildAsync(_discordOptions.GuildId);
                    await _guildSetup.EnsureSetupAsync(guild);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Guild setup failed on Ready");
            }
            finally
            {
                _readyTcs.TrySetResult();
            }
        });
        return Task.CompletedTask;
    }

    private Task OnInteractionCreatedAsync(SocketInteraction interaction)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // Pass the ROOT provider, not a manually-created-and-disposed scope. Discord.Net's
                // InteractionServiceConfig.AutoServiceScopes defaults to true, meaning it already
                // creates its own correctly-scoped, correctly-timed service scope internally per
                // command execution — this matters because InteractionService's DefaultRunMode
                // also defaults to Async, so ExecuteCommandAsync's returned Task completes as soon
                // as the command is *dispatched*, not when it *finishes*. Verified live: wrapping
                // the call in `using var scope = _services.CreateScope()` disposed that scope the
                // instant ExecuteCommandAsync returned (dispatch), while the actual detached command
                // body (module construction, DeferAsync, everything) ran moments later against an
                // already-disposed scope — failing silently on a task nothing awaits, so Discord
                // never got its 3-second acknowledgment ("The application did not respond") with
                // zero trace in our logs (the failure wasn't on any path we were observing).
                var ctx = new SocketInteractionContext(_client, interaction);
                var result = await _interactions.ExecuteCommandAsync(ctx, _services);
                if (!result.IsSuccess)
                    _logger.LogError("ExecuteCommandAsync failed for interaction {InteractionId}: {Error} — {Reason}",
                        interaction.Id, result.Error, result.ErrorReason);
            }
            catch (Exception ex)
            {
                // Without this, an exception here (e.g. module construction failure) vanishes
                // silently on this detached Task.Run — Discord just shows "The application did
                // not respond" with zero diagnostic trail. Verified live: this was masking a
                // real error.
                _logger.LogError(ex, "Unhandled exception executing interaction {InteractionId}", interaction.Id);
            }
        });
        return Task.CompletedTask;
    }

    private Task LogAsync(LogMessage msg)
    {
        _logger.LogInformation("{Source}: {Message}", msg.Source, msg.Message);
        return Task.CompletedTask;
    }
}

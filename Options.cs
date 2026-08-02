namespace SportsNewsBot.Models;

public sealed class DiscordOptions
{
    public const string SectionName = "Discord";

    public string BotToken { get; set; } = string.Empty;
    public ulong GuildId { get; set; }
}

public sealed class GeminiOptions
{
    public const string SectionName = "Gemini";

    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "gemini-3.1-flash-lite";
    public int MaxOutputTokens { get; set; } = 200;
}

public sealed class ScheduleOptions
{
    public const string SectionName = "Schedule";

    /// <summary>Local time of day the daily post should fire, e.g. "18:00:00".</summary>
    public TimeSpan DailyPostTimeLocal { get; set; } = new(18, 0, 0);

    /// <summary>IANA time zone ID (e.g. "America/New_York") the above time is in. Using a
    /// named zone rather than a fixed UTC offset means DST transitions are handled
    /// automatically — no manual adjustment twice a year.</summary>
    public string TimeZoneId { get; set; } = "America/New_York";
}

public sealed class FeedSource
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
}

/// <summary>
/// One sport = one Discord channel + one reaction role + one or more RSS feeds.
/// ChannelName/RoleName are the *desired* names; GuildSetupService creates them if
/// they don't already exist and reuses them (by name) if they do.
/// </summary>
public sealed class SportChannelConfig
{
    public string Name { get; set; } = string.Empty;
    public string ChannelName { get; set; } = string.Empty;
    public string RoleName { get; set; } = string.Empty;
    public string Emoji { get; set; } = string.Empty;
    public List<FeedSource> Feeds { get; set; } = new();
}

public sealed class SportChannelsOptions
{
    public const string SectionName = "SportChannels";

    public List<SportChannelConfig> Sports { get; set; } = new();
    public int MaxArticlesPerRun { get; set; } = 10;
}

/// <summary>Where the single pinned "pick your sports" reaction-role message lives.</summary>
public sealed class RoleSelectionOptions
{
    public const string SectionName = "RoleSelection";

    public string ChannelName { get; set; } = "sports-roles";
    /// <summary>Optional. Leave blank to not group channels under a category.</summary>
    public string CategoryName { get; set; } = "Sports News";
}

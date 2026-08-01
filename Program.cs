using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using SportsNewsBot.Discord;
using SportsNewsBot.Models;
using SportsNewsBot.Services;

var builder = Host.CreateApplicationBuilder(args);

// Lets `dotnet run` work normally in dev, and lets the same binary run as a Windows
// Service (via `sc create` or New-Service) so it survives reboots without Task Scheduler.
builder.Services.AddWindowsService(options => options.ServiceName = "SportsNewsBot");

builder.Configuration.AddUserSecrets<Program>(optional: true);

builder.Services.Configure<DiscordOptions>(builder.Configuration.GetSection(DiscordOptions.SectionName));
builder.Services.Configure<GeminiOptions>(builder.Configuration.GetSection(GeminiOptions.SectionName));
builder.Services.Configure<ScheduleOptions>(builder.Configuration.GetSection(ScheduleOptions.SectionName));
builder.Services.Configure<SportChannelsOptions>(builder.Configuration.GetSection(SportChannelsOptions.SectionName));
builder.Services.Configure<RoleSelectionOptions>(builder.Configuration.GetSection(RoleSelectionOptions.SectionName));

builder.Services.AddHttpClient<IRssNewsService, RssNewsService>(client =>
{
    // ESPN's CDN (Akamai) silently blocks requests without a browser-like User-Agent,
    // returning an empty 202 instead of the feed — confirmed live from a cloud/datacenter IP.
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
});

builder.Services.AddHttpClient<ISummarizationService, GeminiSummarizationService>();
builder.Services.AddSingleton<IPostedArticleStore, PostedArticleStore>();
builder.Services.AddScoped<ISportsNewsPipeline, SportsNewsPipeline>();

builder.Services.AddSingleton<IGuildSetupService, GuildSetupService>();
builder.Services.AddSingleton<ReactionRoleHandler>();

builder.Services.AddSingleton(new DiscordSocketConfig
{
    // Guilds: base guild/channel state. GuildMessageReactions: needed for the reaction-role
    // message. Neither requires enabling privileged intents in the dev portal.
    GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMessageReactions
});
builder.Services.AddSingleton<DiscordSocketClient>();
builder.Services.AddSingleton(sp => new InteractionService(sp.GetRequiredService<DiscordSocketClient>()));

builder.Services.AddHostedService<SportsNewsWorker>();

var host = builder.Build();
await host.RunAsync();

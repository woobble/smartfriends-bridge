using Newtonsoft.Json;
using SmartFriends.Api;
using SmartFriends.Api.JsonConvertes;
using SmartFriends.Api.Models;
using SmartFriends.Covers;
using SmartFriends.Covers.Configuration;
using SmartFriends.Covers.Contracts;
using SmartFriends.Covers.Persistence;
using SmartFriends.Host;
using SmartFriends.Mqtt;
using SmartFriends.Mqtt.Models;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddConsole().AddDebug();

builder.Services.Configure<Configuration>(builder.Configuration.GetSection("SmartFriends"));
builder.Services.Configure<MqttConfiguration>(builder.Configuration.GetSection("Mqtt"));
builder.Services.AddSingleton<Session>();
builder.Services.AddSingleton<ISmartFriendsCoverSession, SessionCoverAdapter>();
builder.Services.AddSingleton<TimedCoverCoordinator>(services =>
{
    var dataPath = services.GetRequiredService<IOptions<MqttConfiguration>>().Value.DataPath;
    var loggerFactory = services.GetRequiredService<ILoggerFactory>();
    var logger = loggerFactory.CreateLogger<TimedCoverCoordinator>();
    return new TimedCoverCoordinator(
        services.GetRequiredService<ISmartFriendsCoverSession>(),
        new PositionStateStore(dataPath, loggerFactory.CreateLogger<PositionStateStore>()),
        new CoverConfigurationLoader(logger),
        dataPath,
        logger);
});
builder.Services.AddSingleton<ITimedCoverService>(services => services.GetRequiredService<TimedCoverCoordinator>());
builder.Services.AddSingleton<TypeTemplateEngine>();
builder.Services.AddSingleton<MqttClient>();
builder.Services.AddHostedService(x => x.GetRequiredService<Session>());
builder.Services.AddHostedService(x => x.GetRequiredService<TimedCoverCoordinator>());
builder.Services.AddHostedService<MqttClientService>();
builder.Services.AddControllers().AddNewtonsoftJson(x =>
{
    x.SerializerSettings.NullValueHandling = NullValueHandling.Ignore;
    x.SerializerSettings.Formatting = Formatting.Indented;
    x.SerializerSettings.Converters = new List<JsonConverter> { new FuzzyValueConverter() };
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseRouting();
app.MapControllers();
app.Run();

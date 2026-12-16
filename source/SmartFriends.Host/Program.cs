using Newtonsoft.Json;
using System.Text;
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

if (args.Contains("--health-check", StringComparer.Ordinal))
{
    using var healthClient = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(2) })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };
    try
    {
        var healthUrl = Environment.GetEnvironmentVariable("HEALTH_CHECK_URL") ?? "http://127.0.0.1:8080/health/live";
        using var healthResponse = await healthClient.GetAsync(healthUrl);
        Environment.ExitCode = healthResponse.IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException)
    {
        Environment.ExitCode = 1;
    }
    catch (TaskCanceledException)
    {
        Environment.ExitCode = 1;
    }

    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 8 * 1024);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));

builder.Logging.AddConsole().AddDebug();

builder.Services.AddOptions<Configuration>()
    .Bind(builder.Configuration.GetSection("SmartFriends"))
    .Validate(configuration => !string.IsNullOrWhiteSpace(configuration.Username), "SmartFriends:Username is required.")
    .Validate(configuration => !string.IsNullOrEmpty(configuration.Password), "SmartFriends:Password is required.")
    .Validate(configuration => !string.IsNullOrWhiteSpace(configuration.Host), "SmartFriends:Host is required.")
    .Validate(configuration => configuration.Port is > 0 and <= 65535, "SmartFriends:Port must be between 1 and 65535.")
    .Validate(configuration => configuration.MinimumCommandIntervalMilliseconds is >= 0 and <= 60_000,
        "SmartFriends:MinimumCommandIntervalMilliseconds must be between 0 and 60000 milliseconds.")
    .ValidateOnStart();
builder.Services.AddOptions<MqttConfiguration>()
    .Bind(builder.Configuration.GetSection("Mqtt"))
    .Validate(configuration => !configuration.Enabled
        || (!string.IsNullOrWhiteSpace(configuration.Server)
            && configuration.Port is > 0 and <= 65535
            && !string.IsNullOrWhiteSpace(configuration.DataPath)),
        "When MQTT is enabled, Server, a valid Port, and DataPath are required.")
    .Validate(configuration => !configuration.Enabled || string.IsNullOrWhiteSpace(configuration.ProtocolVersion)
        || new[] { "V310", "V311", "V500" }.Contains(configuration.ProtocolVersion, StringComparer.OrdinalIgnoreCase),
        "Mqtt:ProtocolVersion must be V310, V311, or V500.")
    .ValidateOnStart();
builder.Services.AddOptions<RestConfiguration>()
    .Bind(builder.Configuration.GetSection("Rest"))
    .Validate(configuration => !configuration.Enabled
        || (configuration.ApiKey != null && Encoding.UTF8.GetByteCount(configuration.ApiKey) >= 32),
        "Rest:ApiKey must contain at least 32 UTF-8 bytes when REST is enabled.")
    .ValidateOnStart();
builder.Services.AddOptions<DiagnosticsConfiguration>()
    .Bind(builder.Configuration.GetSection("Diagnostics"));
builder.Services.AddSingleton<ProtocolDiagnosticRecorder>(services =>
    new ProtocolDiagnosticRecorder(services.GetRequiredService<IOptions<DiagnosticsConfiguration>>().Value.ProtocolEnabled));
builder.Services.AddSingleton<Session>();
builder.Services.AddSingleton<ISmartFriendsCoverSession, SessionCoverAdapter>();
builder.Services.AddSingleton<TimedCoverCoordinator>(services =>
{
    var configuration = services.GetRequiredService<IOptions<MqttConfiguration>>().Value;
    var dataPath = configuration.DataPath;
    var configurationPath = string.IsNullOrWhiteSpace(configuration.ConfigurationPath)
        ? dataPath
        : Path.GetFullPath(configuration.ConfigurationPath, AppContext.BaseDirectory);
    var loggerFactory = services.GetRequiredService<ILoggerFactory>();
    var logger = loggerFactory.CreateLogger<TimedCoverCoordinator>();
    return new TimedCoverCoordinator(
        services.GetRequiredService<ISmartFriendsCoverSession>(),
        new PositionStateStore(dataPath, loggerFactory.CreateLogger<PositionStateStore>()),
        new CoverConfigurationLoader(logger),
        configurationPath,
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
app.UseMiddleware<RestSecurityMiddleware>();
app.MapControllers();
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", (Session session, MqttClient mqtt, IOptions<MqttConfiguration> mqttOptions) =>
{
    var ready = session.Ready && (!mqttOptions.Value.Enabled || mqtt.IsConnected);
    return ready
        ? Results.Ok(new { ready = true })
        : Results.Json(new { ready = false }, statusCode: StatusCodes.Status503ServiceUnavailable);
});
app.Run();

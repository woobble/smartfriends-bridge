using Microsoft.AspNetCore.Mvc;
using SmartFriends.Api;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;
using SmartFriends.Covers.Contracts;
using SmartFriends.Covers.Models;
using SmartFriends.Host.Models;
using System.Net;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SmartFriends.Host.Controllers;

[ApiController]
[Route("[action]")]
[Produces("application/json")]
public class SmartFriendsController : ControllerBase
{
    private readonly ILogger<SmartFriendsController> _logger;
    private readonly Session _session;
    private readonly ITimedCoverService _covers;
    private readonly ProtocolDiagnosticRecorder? _protocolDiagnostics;

    public SmartFriendsController(
        ILogger<SmartFriendsController> logger,
        Session session,
        ITimedCoverService covers,
        ProtocolDiagnosticRecorder? protocolDiagnostics = null)
    {
        _logger = logger;
        _session = session;
        _covers = covers;
        _protocolDiagnostics = protocolDiagnostics;
    }

    [HttpGet]
    public IEnumerable<DeviceMaster> List()
    {
        return _session.DeviceMasters;
    }

    [HttpGet("{root?}")]
    public object? Raw(string root)
    {
        return string.IsNullOrWhiteSpace(root) ? _session.Raw : _session.Raw?[root];
    }

    [HttpGet("~/diagnostics/protocol")]
    public ProtocolDiagnosticSnapshot ProtocolDiagnostics()
    {
        Response.Headers.CacheControl = "no-store";
        return _protocolDiagnostics?.GetSnapshot()
            ?? new ProtocolDiagnosticSnapshot(false, ProtocolDiagnosticRecorder.MaximumCapacity, 0, []);
    }

    [HttpGet("{id}")]
    public DeviceMaster? Get(int id)
    {
        return _session.GetDevice(id);
    }

    [HttpGet("{id}/{kind}")]
    public DeviceTypeProxy? Get(int id, string kind)
    {
        var master = _session.GetDevice(id);
        if (master == null || !master.Devices.TryGetValue(kind, out var device)) return null;

        return device;
    }

    [HttpGet("~/covers")]
    public IReadOnlyList<TimedCoverSnapshot> Covers() => _covers.GetStates();

    [HttpGet("~/covers/{id:int}")]
    public ActionResult<TimedCoverSnapshot> Cover(int id)
    {
        var state = _covers.GetState(id);
        return state == null ? NotFound() : Ok(state);
    }

    [HttpPost("~/covers/{id:int}/position/{position}")]
    public async Task<IActionResult> CorrectCoverPosition(int id, string position, CancellationToken cancellationToken)
    {
        if (!_covers.IsManaged(id)) return NotFound();
        if (!_covers.IsTimedCover(id)) return Conflict(_covers.GetConfigurationError(id) ?? "Timed cover configuration is invalid.");
        if (!double.TryParse(position, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value) || value is < 0 or > 100)
        {
            return BadRequest("Position must be a finite number from 0 to 100 percent.");
        }

        if (!await _covers.CorrectPositionAsync(id, value, cancellationToken))
            return Conflict("Position correction was rejected. Stop the cover before correcting its position.");
        return Ok(_covers.GetState(id));
    }

    [HttpPost("~/covers/{id:int}/calibrate/{endpoint}")]
    public async Task<IActionResult> CalibrateCover(int id, string endpoint, CancellationToken cancellationToken)
    {
        if (!_covers.IsManaged(id)) return NotFound();
        if (!_covers.IsTimedCover(id)) return Conflict(_covers.GetConfigurationError(id) ?? "Timed cover configuration is invalid.");
        var coverEndpoint = endpoint.ToLowerInvariant() switch
        {
            "open" => CoverEndpoint.Open,
            "closed" or "close" => CoverEndpoint.Closed,
            _ => (CoverEndpoint?)null
        };
        if (coverEndpoint == null) return BadRequest("Endpoint must be 'open' or 'closed'.");

        if (!await _covers.CalibrateToEndstopAsync(id, coverEndpoint.Value, cancellationToken))
            return Conflict(_covers.GetConfigurationError(id) ?? "Endstop calibration could not be started.");
        return Accepted(_covers.GetState(id));
    }

    [HttpGet("{id}/{kind?}")]
    public async Task GetImage(int id, string kind = "camera", CancellationToken cancellationToken = default)
    {
        var image = await _session.SendAction<ImageResponse>(id, kind, ObjectActionEnum.getImage, cancellationToken);
        if (image == null)
        {
            Response.StatusCode = (int)HttpStatusCode.NotFound;
            return;
        }
        Response.Headers.ContentType = image.Image.MimeType;
        Response.Headers.ContentLength = image.Image.Data.Length;
        await Response.Body.WriteAsync(image.Image.Data, cancellationToken);
    }

    [HttpPost("~/set/{id:int}/{kind?}")]
    public async Task<ActionResult<bool>> SetPost(int id, string? kind, [FromBody] SetDeviceValueRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Value) || request.Value.Length > 128)
        {
            return BadRequest("Value must contain between 1 and 128 characters.");
        }

        return Ok(await SetValueAsync(id, kind, request.Value, cancellationToken));
    }

    [HttpGet("~/set/{id}/{kind}/{value?}")]
    public Task<bool> Set(int id, string? kind, string? value, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            value = kind;
            kind = null;
        }

        return SetValueAsync(id, kind, value ?? string.Empty, cancellationToken);
    }

    private async Task<bool> SetValueAsync(int id, string? kind, string value, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128) return false;
        value = value.Trim();

        if (_covers.IsManaged(id))
            return await _covers.HandleCommandAsync(id, kind, value, cancellationToken);

        var hsvMatch = Regex.Match(value, @"^\s*(\d+)[^0-9]+(\d+)[^0-9]+(\d+)\s*$", RegexOptions.CultureInvariant);
        if (hsvMatch.Success
            && int.TryParse(hsvMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var hue)
            && int.TryParse(hsvMatch.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var saturation)
            && int.TryParse(hsvMatch.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var brightness)
            && hue is >= 0 and <= 360 && saturation is >= 0 and <= 100 && brightness is >= 0 and <= 100)
        {
            var hsv = new HsvValue
            {
                H = hue,
                S = saturation,
                V = brightness
            };
            return await _session.SetDeviceValue(id, kind, hsv, cancellationToken);
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
        {
            return await _session.SetDeviceValue(id, kind, intValue, cancellationToken);
        }
        if (bool.TryParse(value, out var boolValue))
        {
            return await _session.SetDeviceValue(id, kind, boolValue, cancellationToken);
        }
        return await _session.SetDeviceValue(id, kind, value, cancellationToken);
    }
}

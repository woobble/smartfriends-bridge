using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SmartFriends.Api.Helpers;
using SmartFriends.Mqtt.Models;
using System.Text.RegularExpressions;

namespace SmartFriends.Mqtt;

public class TypeTemplateEngine
{
    public const string TypeTemplateFile = "typeTemplate.json";

    private static readonly Regex DeviceIdRegEx = new Regex(@"(?<!\{)(\{deviceId\})(?!>\})", RegexOptions.IgnoreCase);
    private static readonly Regex BaseTopcRegEx = new Regex(@"(?<!\{)(\{baseTopic\})(?!>\})", RegexOptions.IgnoreCase);
    private static readonly HashSet<string> TimedCoverOverrideKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "name",
        "icon",
        "entity_category",
        "entity_picture",
        "enabled_by_default",
        "suggested_display_precision"
    };

    private readonly TypeTemplate[] _templates;
    private readonly string _baseTopic;

    public TypeTemplateEngine(IOptions<MqttConfiguration> mqttConfig)
    {
        if (!mqttConfig.Value.Enabled)
        {
            _templates = Array.Empty<TypeTemplate>();
            _baseTopic = string.Empty;
            return;
        }
        var configurationPath = string.IsNullOrWhiteSpace(mqttConfig.Value.ConfigurationPath)
            ? mqttConfig.Value.DataPath
            : Path.GetFullPath(mqttConfig.Value.ConfigurationPath, AppContext.BaseDirectory);
        _templates = LoadTemplates(Path.Combine(configurationPath, TypeTemplateFile));
        _baseTopic = mqttConfig.Value.BaseTopic;
    }

    private static TypeTemplate[] LoadTemplates(string path)
    {
        if (File.Exists(path))
        {
            if (new FileInfo(path).Length > 1024 * 1024)
                throw new InvalidDataException("typeTemplate.json exceeds the 1 MiB configuration limit.");
            var templates = JsonConvert.DeserializeObject<TypeTemplate[]>(File.ReadAllText(path));
            if (templates == null) return [];

            foreach (var existingTemplate in templates)
            {
                if (existingTemplate != null) existingTemplate.Parameters ??= new Dictionary<string, object>();
            }

            var coverTemplate = templates.FirstOrDefault(x => x != null
                && string.Equals(x.Type, "cover", StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Class, "shutter", StringComparison.OrdinalIgnoreCase)
                && HasLegacyStoppedState(x.Parameters));
            if (coverTemplate != null)
            {
                //Upgrade template
                coverTemplate.Parameters["state_stopped"] = "Stop";
                coverTemplate.Parameters["state_opening"] = "Up";
                coverTemplate.Parameters["state_closing"] = "Down";
            }
            return templates.Where(x => x != null).ToArray();
        }

        var template = new[]
        {
            new TypeTemplate
            {
                Type = "cover",
                Class = "shutter",
                Parameters = new()
                {
                    {"command_topic", "{baseTopic}/{deviceId}/rollingShutter/set"},
                    {"position_topic", "{baseTopic}/{deviceId}/position"},
                    {"position_template", "{{ 100 - value | int }}"},
                    {"set_position_topic", "{baseTopic}/{deviceId}/position/set"},
                    {"set_position_template", "{{ 100 - position }}"},
                    {"state_stopped", "Stop"},
                    {"state_opening", "Up" },
                    {"state_closing", "Down" },
                    {"payload_stop", "Stop"},
                    {"payload_open", "Up"},
                    {"payload_close", "Down"}
                }
            },
            new TypeTemplate
            {
                Type = "switch",
                Parameters = new()
                {
                    {"state_on", 1 },
                    {"state_off", 0 },
                    {"payload_on", 1 },
                    {"payload_off", 0 },
                    {"assumed_state", true }
                }
            }
        };
        return template;
    }

    private static bool HasLegacyStoppedState(Dictionary<string, object>? parameters)
    {
        if (parameters?.TryGetValue("state_stopped", out var value) != true) return false;
        return value switch
        {
            long number => number == 0,
            int number => number == 0,
            JValue { Type: JTokenType.Integer } number => number.Value<long>() == 0,
            _ => false
        };
    }

    public void Merge(JObject payload, DeviceMap map, string deviceId)
    {
        var template = GetTemplate(map);
        Merge(payload, template, deviceId);
        Merge(payload, map.Parameters, deviceId);
    }

    public void MergeTimedCoverOverrides(JObject payload, DeviceMap map, string deviceId)
    {
        if (map.Parameters == null) return;
        var overrides = map.Parameters
            .Where(x => TimedCoverOverrideKeys.Contains(x.Key))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        Merge(payload, overrides, deviceId);
    }

    private Dictionary<string, object>? GetTemplate(DeviceMap map)
    {
        var template = _templates.FirstOrDefault(x =>
                           string.Equals(x.Type, map.Type, StringComparison.InvariantCultureIgnoreCase) && string.Equals(x.Class, map.Class, StringComparison.InvariantCultureIgnoreCase))
                       ?? _templates.FirstOrDefault(x => string.Equals(x.Type, map.Type, StringComparison.InvariantCultureIgnoreCase));

        return template?.Parameters;
    }

    private void Merge(JObject payload, Dictionary<string, object>? parameters, string deviceId)
    {
        if (parameters == null) return;

        foreach (var kvp in parameters)
        {
            JToken? value;
            if (kvp.Value == null)
            {
                value = null;
            }
            else if (kvp.Value is bool boolVal)
            {
                value = boolVal;
            }
            else if (kvp.Value is long longVal)
            {
                value = longVal;
            }
            else if (kvp.Value is double decimalVal)
            {
                value = decimalVal;
            }
            else if (kvp.Value is DateTime dateVal)
            {
                value = dateVal;
            }
            else if (kvp.Value is JToken tokenVal)
            {
                value = tokenVal;
            }
            else
            {
                value = ReplaceVariables(kvp.Value.ToString() ?? string.Empty, deviceId, _baseTopic);
            }

            if (payload.ContainsKey(kvp.Key))
            {
                payload[kvp.Key] = value;
            }
            else
            {
                payload.Add(kvp.Key, value);
            }
        }
    }

    private static string ReplaceVariables(string input, string deviceId, string baseTopic)
    {
        return BaseTopcRegEx.Replace(DeviceIdRegEx.Replace(input, deviceId), baseTopic);
    }
}

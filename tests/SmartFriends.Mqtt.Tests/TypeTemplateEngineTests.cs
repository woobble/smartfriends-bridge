using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using SmartFriends.Mqtt;
using SmartFriends.Mqtt.Models;
using Xunit;

namespace SmartFriends.Mqtt.Tests;

public sealed class TypeTemplateEngineTests
{
    [Fact]
    public void Merge_AppliesTypeTemplateThenDeviceOverrides()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"smartfriends-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, TypeTemplateEngine.TypeTemplateFile), """
                [{"Type":"switch","Parameters":{"state_topic":"{baseTopic}/{deviceId}/state","icon":"template"}}]
                """);
            var engine = new TypeTemplateEngine(Options.Create(new MqttConfiguration
            {
                Enabled = true,
                DataPath = directory,
                BaseTopic = "bridge"
            }));
            var payload = new JObject();
            var map = new DeviceMap
            {
                Id = 13,
                Type = "switch",
                Parameters = new Dictionary<string, object> { ["icon"] = "device" }
            };

            engine.Merge(payload, map, "sf_13");

            Assert.Equal("bridge/sf_13/state", payload.Value<string>("state_topic"));
            Assert.Equal("device", payload.Value<string>("icon"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Merge_MissingLegacyCoverParameterDoesNotAbortStartup()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"smartfriends-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, TypeTemplateEngine.TypeTemplateFile), """
                [{"Type":"cover","Class":"shutter","Parameters":{"command_topic":"{baseTopic}/{deviceId}/set"}}]
                """);
            var engine = new TypeTemplateEngine(Options.Create(new MqttConfiguration
            {
                Enabled = true,
                DataPath = directory,
                BaseTopic = "bridge"
            }));
            var payload = new JObject();
            var map = new DeviceMap { Id = 13, Type = "cover", Class = "shutter", Parameters = null! };

            engine.Merge(payload, map, "sf_13");

            Assert.Equal("bridge/sf_13/set", payload.Value<string>("command_topic"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

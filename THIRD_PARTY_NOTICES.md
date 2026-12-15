# Third-party notices

SmartFriends Bridge is distributed under GPL-3.0-only; see `LICENSE`.

The .NET 10 self-contained Linux archives include Microsoft's .NET and ASP.NET Core runtimes. `DOTNET-LICENSE.txt` and `DOTNET-THIRD-PARTY-NOTICES.txt` are copied from the official .NET 10 SDK distribution used to build the archives.

The archive's `licenses/` directory includes the applicable package license or third-party notice files listed below. Microsoft runtime and framework components are also covered by `DOTNET-THIRD-PARTY-NOTICES.txt`.

| Package | Version | License |
| --- | --- | --- |
| Microsoft.AspNetCore.Mvc.NewtonsoftJson | 10.0.16 | MIT |
| Microsoft.AspNetCore.JsonPatch | 10.0.16 | MIT |
| Microsoft.Extensions.Hosting.Abstractions | 10.0.11 | MIT |
| Microsoft.Extensions.Logging.Abstractions | 10.0.11 | MIT |
| Microsoft.Extensions.Options | 10.0.11 | MIT |
| MQTTnet | 5.2.0.1603 | MIT |
| Newtonsoft.Json | 13.0.4 | MIT |
| Newtonsoft.Json.Bson | 1.0.2 | MIT |

The archive includes `MQTTnet-LICENSE.txt`, `Newtonsoft.Json-LICENSE.md`, `Newtonsoft.Json.Bson-LICENSE.md`, and the third-party notices for `Microsoft.AspNetCore.Mvc.NewtonsoftJson` and `Microsoft.AspNetCore.JsonPatch`. The build project references `Microsoft.VisualStudio.Azure.Containers.Tools.Targets` 1.23.0 (MIT); it provides IDE/container build tooling and is not included in the published application. Test-only packages are not shipped in release archives.

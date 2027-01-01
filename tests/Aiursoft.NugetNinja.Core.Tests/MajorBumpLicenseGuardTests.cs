using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.Canon;
using Aiursoft.NugetNinja.AllOfficialsPlugin.Services;
using Aiursoft.NugetNinja.Core.Model.Framework;
using Aiursoft.NugetNinja.Core.Model.Workspace;
using Aiursoft.NugetNinja.Core.Services.Analyser;
using Aiursoft.NugetNinja.Core.Services.Extractor;
using Aiursoft.NugetNinja.Core.Services.Nuget;
using Aiursoft.NugetNinja.Core.Services.Nuget.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aiursoft.NugetNinja.Core.Tests;

[TestClass]
public class MajorBumpLicenseGuardTests
{
    [TestMethod]
    public async Task MajorUpgrade_MediatRApacheToFileLicense_IsBlockedAndDoesNotModifyCsproj()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var csprojPath = Path.Combine(directory.FullName, "App.csproj");
            await File.WriteAllTextAsync(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="MediatR" Version="12.5.0" />
                  </ItemGroup>
                </Project>
                """);

            var logger = new CapturingLogger<PossiblePackageUpgradePlugin.Services.PackageReferenceUpgradeDetector>();
            var handler = new GuardTestHttpHandler(
                versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["MediatR"] = ["12.5.0", "15.0.0"]
                },
                nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mediatr/12.5.0"] = """
                        <?xml version="1.0" encoding="utf-8"?>
                        <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                          <metadata>
                            <id>MediatR</id>
                            <version>12.5.0</version>
                            <license type="expression">Apache-2.0</license>
                          </metadata>
                        </package>
                        """,
                    ["mediatr/15.0.0"] = """
                        <?xml version="1.0" encoding="utf-8"?>
                        <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                          <metadata>
                            <id>MediatR</id>
                            <version>15.0.0</version>
                            <license type="file">LICENSE.md</license>
                          </metadata>
                        </package>
                        """
                });

            using var services = CreateServices(handler, detectorLogger: logger);
            var runner = services.GetRequiredService<RunAllOfficialPluginsService>();

            await runner.RunAllPlugins(directory.FullName, shouldTakeAction: true, onlyRunUpdatePlugin: true);

            var updated = await File.ReadAllTextAsync(csprojPath);
            StringAssert.Contains(updated, """Include="MediatR" Version="12.5.0" """);
            Assert.IsFalse(updated.Contains("15.0.0", StringComparison.Ordinal));
            Assert.IsTrue(logger.Warnings.Any(w =>
                w.Contains("MediatR", StringComparison.Ordinal) &&
                w.Contains("12.5.0", StringComparison.Ordinal) &&
                w.Contains("expression:Apache-2.0", StringComparison.Ordinal) &&
                w.Contains("15.0.0", StringComparison.Ordinal) &&
                w.Contains("file:LICENSE.md", StringComparison.Ordinal)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task MajorUpgrade_SamePermissiveExpression_IsAllowed()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var csprojPath = Path.Combine(directory.FullName, "App.csproj");
            await File.WriteAllTextAsync(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Example.Lib" Version="1.2.0" />
                  </ItemGroup>
                </Project>
                """);

            var handler = new GuardTestHttpHandler(
                versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Example.Lib"] = ["1.2.0", "2.0.0"]
                },
                nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["example.lib/1.2.0"] = """<package><metadata><license type="expression">Apache-2.0</license></metadata></package>""",
                    ["example.lib/2.0.0"] = """<package><metadata><license type="expression">apache-2.0</license></metadata></package>"""
                });

            using var services = CreateServices(handler);
            var runner = services.GetRequiredService<RunAllOfficialPluginsService>();

            await runner.RunAllPlugins(directory.FullName, shouldTakeAction: true, onlyRunUpdatePlugin: true);

            var updated = await File.ReadAllTextAsync(csprojPath);
            StringAssert.Contains(updated, """Include="Example.Lib" Version="2.0.0" """);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task SameMajorUpgrade_SkipsLicenseAndS360ChecksAndUpgradesNormally()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var csprojPath = Path.Combine(directory.FullName, "App.csproj");
            await File.WriteAllTextAsync(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Example.Minor" Version="12.5.0" />
                  </ItemGroup>
                </Project>
                """);

            var handler = new GuardTestHttpHandler(
                versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Example.Minor"] = ["12.5.0", "12.6.1"]
                },
                nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Provide 12.5.0 .nuspec for TransitiveSecurityOverrideService dependency inspection,
                    // while intentionally omitting 12.6.1 .nuspec to prove same-major upgrades skip license fetch.
                    ["example.minor/12.5.0"] = """<package><metadata><dependencies /></metadata></package>"""
                },
                s360Handler: _ => throw new InvalidOperationException("S360 should not be called for same-major upgrades."));

            using var services = CreateServices(handler, s360Endpoint: "https://s360.test", s360ApiKey: "secret-key");
            var runner = services.GetRequiredService<RunAllOfficialPluginsService>();

            await runner.RunAllPlugins(directory.FullName, shouldTakeAction: true, onlyRunUpdatePlugin: true);

            var updated = await File.ReadAllTextAsync(csprojPath);
            StringAssert.Contains(updated, """Include="Example.Minor" Version="12.6.1" """);
            Assert.AreEqual(0, handler.S360CallCount);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task MajorUpgrade_ExpressionChanged_IsBlocked()
    {
        var handler = new GuardTestHttpHandler(
            versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.changed/1.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>""",
                ["example.changed/2.0.0"] = """<package><metadata><license type="expression">AGPL-3.0-only</license></metadata></package>"""
            });

        using var services = CreateServices(handler);
        var guard = services.GetRequiredService<MajorBumpLicenseGuard>();

        var result = await guard.EvaluateAsync("Example.Changed", new NugetVersion("1.0.0"), new NugetVersion("2.0.0"));

        Assert.IsFalse(result.IsAllowed);
        Assert.IsTrue(result.IsMajorUpgrade);
        Assert.AreEqual(NugetLicenseKind.Expression, result.CurrentLicense?.Kind);
        Assert.AreEqual(NugetLicenseKind.Expression, result.TargetLicense?.Kind);
        StringAssert.Contains(result.BlockReason, "expression:MIT");
        StringAssert.Contains(result.BlockReason, "expression:AGPL-3.0-only");
    }

    [TestMethod]
    public async Task MajorUpgrade_S360RejectsUntrustedTarget_IsBlocked()
    {
        string? capturedKey = null;
        string? capturedBody = null;
        var handler = new GuardTestHttpHandler(
            versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.s360/1.0.0"] = """<package><metadata><license type="expression">Apache-2.0</license></metadata></package>""",
                ["example.s360/2.0.0"] = """<package><metadata><license type="expression">Apache-2.0</license></metadata></package>"""
            },
            s360Handler: req =>
            {
                capturedKey = req.Headers.TryGetValues("X-S360-Key", out var values) ? values.Single() : null;
                capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"decisions":[{"trusted":false,"reason":"Package version requires manual license review."}]}""",
                        Encoding.UTF8,
                        "application/json")
                };
            });

        using var services = CreateServices(handler, s360Endpoint: "https://s360.test", s360ApiKey: "test-s360-key");
        var guard = services.GetRequiredService<MajorBumpLicenseGuard>();

        var result = await guard.EvaluateAsync("Example.S360", new NugetVersion("1.0.0"), new NugetVersion("2.0.0"));

        Assert.IsFalse(result.IsAllowed);
        Assert.AreEqual("test-s360-key", capturedKey);
        Assert.IsNotNull(capturedBody);
        StringAssert.Contains(capturedBody, "\"ecosystem\":\"nuget\"");
        StringAssert.Contains(capturedBody, "\"name\":\"Example.S360\"");
        StringAssert.Contains(capturedBody, "\"version\":\"2.0.0\"");
        StringAssert.Contains(result.BlockReason, "manual license review");
    }

    [TestMethod]
    public async Task MajorUpgrade_S360ApprovesTarget_IsAllowed()
    {
        var handler = new GuardTestHttpHandler(
            versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.ok/1.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>""",
                ["example.ok/2.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>"""
            },
            s360Handler: _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"decisions":[{"trusted":true,"reason":"Trusted by rule."}]}""",
                    Encoding.UTF8,
                    "application/json")
            });

        using var services = CreateServices(handler, s360Endpoint: "https://s360.test", s360ApiKey: "test-s360-key");
        var guard = services.GetRequiredService<MajorBumpLicenseGuard>();

        var result = await guard.EvaluateAsync("Example.Ok", new NugetVersion("1.0.0"), new NugetVersion("2.0.0"));

        Assert.IsTrue(result.IsAllowed);
        Assert.AreEqual(1, handler.S360CallCount);
    }

    [TestMethod]
    public async Task MajorUpgrade_MissingMetadataOrNetworkFailure_FailsSafeBlocked()
    {
        var missingNuspecHandler = new GuardTestHttpHandler(
            versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.missing/1.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>"""
                // 2.0.0 intentionally missing -> HTTP 404
            });

        using (var services = CreateServices(missingNuspecHandler))
        {
            var guard = services.GetRequiredService<MajorBumpLicenseGuard>();
            var result = await guard.EvaluateAsync("Example.Missing", new NugetVersion("1.0.0"), new NugetVersion("2.0.0"));
            Assert.IsFalse(result.IsAllowed);
            StringAssert.Contains(result.BlockReason, "Unable to verify .nuspec license metadata");
        }

        var noLicenseHandler = new GuardTestHttpHandler(
            versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.nolicense/1.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>""",
                ["example.nolicense/2.0.0"] = """<package><metadata><id>Example.NoLicense</id></metadata></package>"""
            });

        using (var services = CreateServices(noLicenseHandler))
        {
            var guard = services.GetRequiredService<MajorBumpLicenseGuard>();
            var result = await guard.EvaluateAsync("Example.NoLicense", new NugetVersion("1.0.0"), new NugetVersion("2.0.0"));
            Assert.IsFalse(result.IsAllowed);
            StringAssert.Contains(result.BlockReason, "no declared license metadata");
        }

        var s360FailureHandler = new GuardTestHttpHandler(
            versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.s360err/1.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>""",
                ["example.s360err/2.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>"""
            },
            s360Handler: _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        using (var services = CreateServices(s360FailureHandler, s360Endpoint: "https://s360.test", s360ApiKey: "k"))
        {
            var guard = services.GetRequiredService<MajorBumpLicenseGuard>();
            var result = await guard.EvaluateAsync("Example.S360Err", new NugetVersion("1.0.0"), new NugetVersion("2.0.0"));
            Assert.IsFalse(result.IsAllowed);
            StringAssert.Contains(result.BlockReason, "HTTP 503");
        }
    }

    [TestMethod]
    public async Task MajorUpgrade_LegacyLicenseUrl_AllowsIdenticalAndBlocksChange()
    {
        var handler = new GuardTestHttpHandler(
            versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.url/1.0.0"] = """<package><metadata><licenseUrl>https://opensource.org/licenses/MIT</licenseUrl></metadata></package>""",
                ["example.url/2.0.0"] = """<package><metadata><licenseUrl>https://opensource.org/licenses/MIT</licenseUrl></metadata></package>""",
                ["example.url/3.0.0"] = """<package><metadata><licenseUrl>https://example.com/commercial-license</licenseUrl></metadata></package>"""
            });

        using var services = CreateServices(handler);
        var guard = services.GetRequiredService<MajorBumpLicenseGuard>();

        var sameUrl = await guard.EvaluateAsync("Example.Url", new NugetVersion("1.0.0"), new NugetVersion("2.0.0"));
        Assert.IsTrue(sameUrl.IsAllowed);

        var changedUrl = await guard.EvaluateAsync("Example.Url", new NugetVersion("1.0.0"), new NugetVersion("3.0.0"));
        Assert.IsFalse(changedUrl.IsAllowed);
        StringAssert.Contains(changedUrl.BlockReason, "License changed");
    }

    [TestMethod]
    public async Task GroupMajorUpgrade_BlockedWhenAnyMemberChangesLicense()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var csprojPath = Path.Combine(directory.FullName, "Group.csproj");
            await File.WriteAllTextAsync(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Group.A" Version="1.0.0" />
                    <PackageReference Include="Group.B" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "ninja.yaml"), """
                nuget:
                  sameVersionGroups:
                    grp:
                      - Group.A
                      - Group.B
                """);

            var handler = new GuardTestHttpHandler(
                versionsByPackage: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Group.A"] = ["1.0.0", "2.0.0"],
                    ["Group.B"] = ["1.0.0", "2.0.0"]
                },
                nuspecByPackageVersion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["group.a/1.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>""",
                    ["group.a/2.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>""",
                    ["group.b/1.0.0"] = """<package><metadata><license type="expression">MIT</license></metadata></package>""",
                    ["group.b/2.0.0"] = """<package><metadata><license type="file">COMMERCIAL.txt</license></metadata></package>"""
                });

            using var services = CreateServices(handler);
            var runner = services.GetRequiredService<RunAllOfficialPluginsService>();

            await runner.RunAllPlugins(directory.FullName, shouldTakeAction: true, onlyRunUpdatePlugin: true);

            var updated = await File.ReadAllTextAsync(csprojPath);
            StringAssert.Contains(updated, """Include="Group.A" Version="1.0.0" """);
            StringAssert.Contains(updated, """Include="Group.B" Version="1.0.0" """);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static ServiceProvider CreateServices(
        HttpMessageHandler handler,
        string s360Endpoint = "",
        string s360ApiKey = "",
        ILogger<PossiblePackageUpgradePlugin.Services.PackageReferenceUpgradeDetector>? detectorLogger = null)
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddTaskCanon();
        services.AddLogging();
        if (detectorLogger != null)
        {
            services.AddSingleton(detectorLogger);
        }
        services.Configure<AppSettings>(options =>
        {
            options.CustomNugetServer = "https://packages.test/v3/index.json";
            options.S360Endpoint = s360Endpoint;
            options.S360ApiKey = s360ApiKey;
        });
        services.AddSingleton(new HttpClient(handler));
        services.AddTransient<Extractor>();
        services.AddTransient<ProjectsEnumerator>();
        services.AddTransient<VersionCrossChecker>();
        services.AddTransient<NugetService>();
        services.AddTransient<MajorBumpLicenseGuard>();
        new AllOfficialsPlugin.StartUp().ConfigureServices(services);
        services.AddTransient<RunAllOfficialPluginsService>();
        return services.BuildServiceProvider();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class GuardTestHttpHandler(
        Dictionary<string, string[]> versionsByPackage,
        Dictionary<string, string> nuspecByPackageVersion,
        Func<HttpRequestMessage, HttpResponseMessage>? s360Handler = null) : HttpMessageHandler
    {
        public int S360CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host.Equals("s360.test", StringComparison.OrdinalIgnoreCase) &&
                uri.AbsolutePath == "/api/artifacts/assess")
            {
                S360CallCount++;
                return Task.FromResult(s360Handler!(request));
            }

            if (uri.AbsolutePath == "/v3/index.json")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"resources":[
                          {"@id":"https://packages.test/packages/","@type":"PackageBaseAddress/3.0.0"},
                          {"@id":"https://packages.test/registrations/","@type":"RegistrationsBaseUrl/3.6.0"},
                          {"@id":"https://packages.test/audit/index.json","@type":"VulnerabilityInfo/6.7.0"}
                        ]}
                        """, Encoding.UTF8, "application/json")
                });
            }

            if (uri.AbsolutePath == "/audit/index.json")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"@name":"base","@id":"https://packages.test/audit/base.json"}]""", Encoding.UTF8, "application/json")
                });
            }

            if (uri.AbsolutePath == "/audit/base.json")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                });
            }

            if (uri.AbsolutePath.StartsWith("/packages/", StringComparison.Ordinal) &&
                uri.AbsolutePath.EndsWith("/index.json", StringComparison.Ordinal))
            {
                var pkg = uri.AbsolutePath["/packages/".Length..^"/index.json".Length];
                if (versionsByPackage.TryGetValue(pkg, out var versions))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { versions }), Encoding.UTF8, "application/json")
                    });
                }
            }

            if (uri.AbsolutePath.StartsWith("/packages/", StringComparison.Ordinal) &&
                uri.AbsolutePath.EndsWith(".nuspec", StringComparison.Ordinal))
            {
                var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 4)
                {
                    var key = $"{segments[1]}/{segments[2]}";
                    if (nuspecByPackageVersion.TryGetValue(key, out var nuspec))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(nuspec, Encoding.UTF8, "application/xml")
                        });
                    }
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}

using System.Net;
using System.Text;
using System.Xml.Linq;
using Aiursoft.Canon;
using Aiursoft.NugetNinja.AllOfficialsPlugin.Models;
using Aiursoft.NugetNinja.AllOfficialsPlugin.Services;
using Aiursoft.NugetNinja.Core.Abstracts;
using Aiursoft.NugetNinja.Core.Model.Framework;
using Aiursoft.NugetNinja.Core.Model.Workspace;
using Aiursoft.NugetNinja.Core.Services.Analyser;
using Aiursoft.NugetNinja.Core.Services.Extractor;
using Aiursoft.NugetNinja.Core.Services.Nuget;
using Aiursoft.NugetNinja.DeprecatedPackagePlugin.Models;
using Aiursoft.NugetNinja.DeprecatedPackagePlugin.Services;
using Aiursoft.NugetNinja.DuplicatePropertyPlugin.Models;
using Aiursoft.NugetNinja.DuplicatePropertyPlugin.Services;
using Aiursoft.NugetNinja.ExpectFilesPlugin.Models;
using Aiursoft.NugetNinja.ExpectFilesPlugin.Services;
using Aiursoft.NugetNinja.MissingPropertyPlugin.Services;
using Aiursoft.NugetNinja.PossiblePackageUpgradePlugin.Services;
using Aiursoft.NugetNinja.UselessPackageReferencePlugin.Services;
using Aiursoft.NugetNinja.UselessProjectReferencePlugin.Models;
using Aiursoft.NugetNinja.UselessProjectReferencePlugin.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WorkspaceModel = Aiursoft.NugetNinja.Core.Model.Workspace.Model;

namespace Aiursoft.NugetNinja.Core.Tests;

[TestClass]
public class AdditionalPluginTests
{
    // ── ExpectFilesPlugin ──────────────────────────────────────────

    [TestMethod]
    public async Task ExpectFilesDetector_HandlesEmptyNameCaseRenameEmptyFileAndMultipleMatches()
    {
        var root = CreateTempDir();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "readme.md"), "old");
            using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("new content", Encoding.UTF8, "text/plain")
            });
            using var client = new HttpClient(handler);
            var detector = new ExpectFilesDetector(client, NullLogger<ExpectFilesDetector>.Instance);

            var model = new WorkspaceModel
            {
                RootPath = root,
                NinjaConfig = new NinjaConfig
                {
                    Files =
                    [
                        new NinjaConfigFile { Name = "   " },
                        new NinjaConfigFile { Name = "README.md", ContentUri = "https://example.test/README.md" },
                        new NinjaConfigFile { Name = "empty.txt" }
                    ]
                }
            };

            var actions = await CollectAsync(detector.AnalyzeAsync(model));
            Assert.IsTrue(actions.OfType<RenameFileAction>().Any());
            Assert.IsTrue(actions.OfType<PatchFileAction>().Any(p => p.FilePath.EndsWith("README.md", StringComparison.Ordinal)));
            Assert.IsTrue(actions.OfType<PatchFileAction>().Any(p => p.FilePath.EndsWith("empty.txt", StringComparison.Ordinal)));

            foreach (var action in actions)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(action.BuildMessage()));
                await action.TakeActionAsync();
            }

            Assert.AreEqual("new content", await File.ReadAllTextAsync(Path.Combine(root, "README.md")));
            Assert.AreEqual(string.Empty, await File.ReadAllTextAsync(Path.Combine(root, "empty.txt")));

            // RenameFileAction creates destination directory when missing
            var srcFile = Path.Combine(root, "move-me.txt");
            var dstFile = Path.Combine(root, "nested", "moved.txt");
            await File.WriteAllTextAsync(srcFile, "hi");
            var renameAction = new RenameFileAction { SourcePath = srcFile, DestinationPath = dstFile, SourceProject = null };
            Assert.IsNull(renameAction.SourceProject);
            Assert.Contains("move-me.txt", renameAction.BuildMessage());
            await renameAction.TakeActionAsync();
            Assert.IsTrue(File.Exists(dstFile));

            // Multiple case-insensitive matches throw (on case-sensitive Linux FS)
            var multiDir = Path.Combine(root, "multi");
            Directory.CreateDirectory(multiDir);
            await File.WriteAllTextAsync(Path.Combine(multiDir, "dup.txt"), "1");
            await File.WriteAllTextAsync(Path.Combine(multiDir, "DUP.txt"), "2");
            if (Directory.GetFiles(multiDir).Length == 2)
            {
                var multiModel = new WorkspaceModel
                {
                    RootPath = multiDir,
                    NinjaConfig = new NinjaConfig { Files = [new NinjaConfigFile { Name = "Dup.txt" }] }
                };
                await Assert.ThrowsExactlyAsync<Exception>(() => CollectAsync(detector.AnalyzeAsync(multiModel)));
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task ExpectFilesDetector_RejectsInvalidHttpProfileConfigurations()
    {
        var root = CreateTempDir();
        try
        {
            using var client = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
            var detector = new ExpectFilesDetector(client, NullLogger<ExpectFilesDetector>.Instance, client);

            // Duplicate origin across two profiles
            var duplicateOriginModel = new WorkspaceModel
            {
                RootPath = root,
                NinjaConfig = new NinjaConfig
                {
                    Http = new NinjaHttpConfig
                    {
                        Profiles = new Dictionary<string, NinjaHttpProfile?>
                        {
                            ["a"] = new() { Origin = "https://dup.example", HeadersFromEnv = new() },
                            ["b"] = new() { Origin = "https://dup.example", HeadersFromEnv = new() }
                        }
                    }
                }
            };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CollectAsync(detector.AnalyzeAsync(duplicateOriginModel)));

            // Empty headers dict
            var emptyHeadersModel = new WorkspaceModel
            {
                RootPath = root,
                NinjaConfig = new NinjaConfig
                {
                    Http = new NinjaHttpConfig
                    {
                        Profiles = new Dictionary<string, NinjaHttpProfile?>
                        {
                            ["a"] = new() { Origin = "https://one.example", HeadersFromEnv = new() }
                        }
                    }
                }
            };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CollectAsync(detector.AnalyzeAsync(emptyHeadersModel)));

            // Null profile value
            var nullProfileModel = new WorkspaceModel
            {
                RootPath = root,
                NinjaConfig = new NinjaConfig
                {
                    Http = new NinjaHttpConfig
                    {
                        Profiles = new Dictionary<string, NinjaHttpProfile?> { ["a"] = null }
                    }
                }
            };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CollectAsync(detector.AnalyzeAsync(nullProfileModel)));

            // Whitespace env var name
            var blankVarModel = new WorkspaceModel
            {
                RootPath = root,
                NinjaConfig = new NinjaConfig
                {
                    Http = new NinjaHttpConfig
                    {
                        Profiles = new Dictionary<string, NinjaHttpProfile?>
                        {
                            ["a"] = new()
                            {
                                Origin = "https://two.example",
                                HeadersFromEnv = new Dictionary<string, string> { ["X-Key"] = "   " }
                            }
                        }
                    }
                }
            };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CollectAsync(detector.AnalyzeAsync(blankVarModel)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ── DeprecatedPackagePlugin ────────────────────────────────────

    [TestMethod]
    public async Task DeprecatedPackageDetector_DetectsDeprecatedWithAltWithoutAltAndVulnerable()
    {
        var root = CreateTempDir();
        try
        {
            var csproj = Path.Combine(root, "App.csproj");
            await File.WriteAllTextAsync(csproj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="OldWithAlt" Version="1.0.0" />
                    <PackageReference Include="OldNoAlt" Version="1.0.0" />
                    <PackageReference Include="VulnPkg" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);

            using var handler = new StubHttpHandler(req =>
            {
                var uri = req.RequestUri!.AbsoluteUri;
                if (uri.EndsWith("/v3/index.json", StringComparison.Ordinal))
                {
                    return JsonOk("""
                    {
                      "resources": [
                        { "@id": "https://fake.nuget.test/flat/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "https://fake.nuget.test/reg/", "@type": "RegistrationsBaseUrl/3.6.0" },
                        { "@id": "https://fake.nuget.test/query", "@type": "SearchQueryService/3.5.0" },
                        { "@id": "https://fake.nuget.test/vuln/index.json", "@type": "VulnerabilityInfo/6.7.0" }
                      ]
                    }
                    """);
                }

                if (uri.Contains("q=OldWithAlt", StringComparison.Ordinal))
                {
                    return JsonOk("""
                    {
                      "data": [{
                        "id": "OldWithAlt",
                        "deprecation": {
                          "reasons": ["Legacy"],
                          "message": "Use NewAlt",
                          "alternatePackage": { "id": "NewAlt", "range": "[2.0.0, )" }
                        }
                      }]
                    }
                    """);
                }

                if (uri.Contains("q=OldNoAlt", StringComparison.Ordinal))
                {
                    return JsonOk("""
                    {
                      "data": [{
                        "id": "OldNoAlt",
                        "deprecation": { "reasons": ["Legacy"] }
                      }]
                    }
                    """);
                }

                if (uri.Contains("q=VulnPkg", StringComparison.Ordinal))
                {
                    return JsonOk("""{ "data": [{ "id": "VulnPkg" }] }""");
                }

                if (uri.EndsWith("/flat/newalt/index.json", StringComparison.Ordinal))
                {
                    return JsonOk("""{ "versions": ["1.0.0", "2.5.0"] }""");
                }

                if (uri.EndsWith("/vuln/index.json", StringComparison.Ordinal))
                {
                    return JsonOk("""[{ "@id": "https://fake.nuget.test/vuln/page0.json" }]""");
                }

                if (uri.EndsWith("/vuln/page0.json", StringComparison.Ordinal))
                {
                    return JsonOk("""
                    {
                      "vulnpkg": [{ "url": "https://advisory.test/1", "severity": 2, "versions": "[1.0.0, 2.0.0)" }]
                    }
                    """);
                }

                throw new AssertFailedException($"Unexpected request: {uri}");
            });

            using var memoryCache = new MemoryCache(new MemoryCacheOptions());
            var nuget = new NugetService(
                new CacheService(memoryCache, NullLogger<CacheService>.Instance),
                new HttpClient(handler),
                NullLogger<NugetService>.Instance,
                Options.Create(new AppSettings { CustomNugetServer = "https://fake.nuget.test/v3/index.json" }),
                new VersionCrossChecker());

            var extractor = new Extractor(NullLogger<Extractor>.Instance);
            var model = await extractor.Parse(root);
            var detector = new DeprecatedPackageDetector(NullLogger<DeprecatedPackageDetector>.Instance, nuget);

            var actions = await CollectAsync(detector.AnalyzeAsync(model));
            var replacements = actions.OfType<DeprecatedPackageReplacement>().ToList();
            var vulns = actions.OfType<VulnerablePackageReplacement>().ToList();

            Assert.HasCount(2, replacements);
            var withAlt = replacements.Single(r => r.Package.Name == "OldWithAlt");
            Assert.AreEqual("NewAlt", withAlt.Alternative?.Name);
            Assert.AreEqual("2.5.0", withAlt.Alternative?.Version.ToString());
            await withAlt.TakeActionAsync();

            var noAlt = replacements.Single(r => r.Package.Name == "OldNoAlt");
            Assert.IsNull(noAlt.Alternative);
            await noAlt.TakeActionAsync();

            Assert.HasCount(1, vulns);
            Assert.IsFalse(vulns[0].IsModifyingAction);
            Assert.Contains("VulnPkg", vulns[0].BuildMessage());
            await vulns[0].TakeActionAsync();

            var updatedXml = await File.ReadAllTextAsync(csproj);
            Assert.Contains("NewAlt", updatedXml);
            Assert.IsFalse(updatedXml.Contains("OldWithAlt", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ── UselessProjectReferencePlugin & DuplicatePropertyPlugin ────

    [TestMethod]
    public async Task UselessProjectReferenceDetector_And_DuplicateProperty_EndToEnd()
    {
        var root = CreateTempDir();
        try
        {
            var aDir = Path.Combine(root, "A");
            var bDir = Path.Combine(root, "B");
            var cDir = Path.Combine(root, "C");
            Directory.CreateDirectory(aDir);
            Directory.CreateDirectory(bDir);
            Directory.CreateDirectory(cDir);

            await File.WriteAllTextAsync(Path.Combine(cDir, "C.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(bDir, "B.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\C\C.csproj" /></ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(aDir, "A.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\B\B.csproj" />
                    <ProjectReference Include="..\C\C.csproj" />
                  </ItemGroup>
                </Project>
                """);

            var extractor = new Extractor(NullLogger<Extractor>.Instance);
            var model = await extractor.Parse(root);

            var prjDetector = new UselessProjectReferenceDetector(new ProjectsEnumerator());
            var prjActions = await CollectAsync(prjDetector.AnalyzeAsync(model));
            Assert.HasCount(1, prjActions);
            var uselessRef = (UselessProjectReference)prjActions[0];
            Assert.Contains("C", uselessRef.BuildMessage());
            await uselessRef.TakeActionAsync();

            var aXml = await File.ReadAllTextAsync(Path.Combine(aDir, "A.csproj"));
            Assert.IsFalse(aXml.Contains("C.csproj", StringComparison.Ordinal));
            Assert.Contains("B.csproj", aXml);

            var dupDetector = new DuplicatePropertyDetector(NullLogger<DuplicatePropertyDetector>.Instance);
            var dupActions = await CollectAsync(dupDetector.AnalyzeAsync(model));
            Assert.HasCount(1, dupActions);
            var dup = (DuplicateProperty)dupActions[0];
            Assert.Contains("nullable", dup.BuildMessage(), StringComparison.OrdinalIgnoreCase);
            await dup.TakeActionAsync();

            var cDoc = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(cDir, "C.csproj")));
            Assert.HasCount(1, cDoc.Descendants("Nullable").ToList());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ── UselessPackageReferenceDetector error handling ─────────────

    [TestMethod]
    public async Task UselessPackageReferenceDetector_HandlesNugetFailuresGracefully()
    {
        var root = CreateTempDir();
        try
        {
            var appDir = Path.Combine(root, "App");
            var libDir = Path.Combine(root, "Lib");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(libDir);

            var commands = new Aiursoft.CSTools.Services.CommandService();
            await commands.RunCommandAsync("git", "init -q", root);
            await commands.RunCommandAsync("git", "remote add origin https://example.test/demo.git", root);

            await File.WriteAllTextAsync(Path.Combine(libDir, "Lib.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="TransitivePkg" Version="1.0.0" /></ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(appDir, "App.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Lib\Lib.csproj" />
                    <PackageReference Include="PkgA" Version="1.0.0" />
                    <PackageReference Include="PkgB" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);

            using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
            using var memoryCache = new MemoryCache(new MemoryCacheOptions());
            var nuget = new NugetService(
                new CacheService(memoryCache, NullLogger<CacheService>.Instance),
                new HttpClient(handler),
                NullLogger<NugetService>.Instance,
                Options.Create(new AppSettings { CustomNugetServer = "https://broken.nuget.test/v3/index.json" }),
                new VersionCrossChecker());

            var enumerator = new ProjectsEnumerator();
            var secOverride = new TransitiveSecurityOverrideService(
                NullLogger<TransitiveSecurityOverrideService>.Instance, nuget, enumerator);
            var detector = new UselessPackageReferenceDetector(
                NullLogger<UselessPackageReferenceDetector>.Instance,
                nuget,
                enumerator,
                secOverride);

            var extractor = new Extractor(NullLogger<Extractor>.Instance);
            var model = await extractor.Parse(root);
            var actions = await CollectAsync(detector.AnalyzeAsync(model));
            Assert.IsEmpty(actions);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ── AllOfficialsPlugin & IncreaseVersionAction ─────────────────

    [TestMethod]
    public async Task AllOfficialsPlugin_IncreasesVersionOnModifiedAndDependentProjects()
    {
        var root = CreateTempDir();
        try
        {
            var appDir = Path.Combine(root, "App");
            var libDir = Path.Combine(root, "Lib");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(libDir);

            var commands = new Aiursoft.CSTools.Services.CommandService();
            await commands.RunCommandAsync("git", "init -q", root);
            await commands.RunCommandAsync("git", "remote add origin https://example.test/demo.git", root);

            await File.WriteAllTextAsync(Path.Combine(libDir, "Lib.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Version>1.2.3</Version>
                    <OutputType>Library</OutputType>
                    <AssemblyName>Lib</AssemblyName>
                    <RootNamespace>Lib</RootNamespace>
                    <IsTestProject>false</IsTestProject>
                    <IsPackable>false</IsPackable>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(appDir, "App.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Version>2.0.0</Version>
                    <OutputType>Library</OutputType>
                    <AssemblyName>App</AssemblyName>
                    <RootNamespace>App</RootNamespace>
                    <IsTestProject>false</IsTestProject>
                    <IsPackable>false</IsPackable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Lib\Lib.csproj" />
                  </ItemGroup>
                </Project>
                """);

            using var handler = new StubHttpHandler(_ => JsonOk("""{ "resources": [] }"""));
            using var memoryCache = new MemoryCache(new MemoryCacheOptions());
            var httpClient = new HttpClient(handler);
            var nuget = new NugetService(
                new CacheService(memoryCache, NullLogger<CacheService>.Instance),
                httpClient,
                NullLogger<NugetService>.Instance,
                Options.Create(new AppSettings { CustomNugetServer = "https://fake.nuget.test/v3/index.json" }),
                new VersionCrossChecker());

            var extractor = new Extractor(NullLogger<Extractor>.Instance);
            var enumerator = new ProjectsEnumerator();
            var secOverride = new TransitiveSecurityOverrideService(
                NullLogger<TransitiveSecurityOverrideService>.Instance, nuget, enumerator);
            var npmDetector = new NpmPackageUpgradeDetector();
            var licenseGuard = new MajorBumpLicenseGuard(
                NullLogger<MajorBumpLicenseGuard>.Instance,
                nuget,
                httpClient,
                Options.Create(new AppSettings { CustomNugetServer = "https://fake.nuget.test/v3/index.json" }));

            var runner = new RunAllOfficialPluginsService(
                NullLogger<RunAllOfficialPluginsService>.Instance,
                extractor,
                secOverride,
                new MissingPropertyDetector(new ProjectTypeDetector(NullLogger<ProjectTypeDetector>.Instance), NullLogger<MissingPropertyDetector>.Instance),
                new DuplicatePropertyDetector(NullLogger<DuplicatePropertyDetector>.Instance),
                new DeprecatedPackageDetector(NullLogger<DeprecatedPackageDetector>.Instance, nuget),
                new PackageReferenceUpgradeDetector(NullLogger<PackageReferenceUpgradeDetector>.Instance, nuget, secOverride, npmDetector, licenseGuard),
                new UselessPackageReferenceDetector(NullLogger<UselessPackageReferenceDetector>.Instance, nuget, enumerator, secOverride),
                new UselessProjectReferenceDetector(enumerator),
                new ExpectFilesDetector(httpClient, NullLogger<ExpectFilesDetector>.Instance, httpClient));

            // Dry run does not modify versions
            await runner.OnServiceStartedAsync(root, shouldTakeAction: false);
            Assert.Contains("<Version>1.2.3</Version>", await File.ReadAllTextAsync(Path.Combine(libDir, "Lib.csproj")));

            // Filtered run skipping all actions does not modify versions
            await runner.RunAllPlugins(root, shouldTakeAction: true, onlyRunUpdatePlugin: false, includeAction: _ => false);
            Assert.Contains("<Version>1.2.3</Version>", await File.ReadAllTextAsync(Path.Combine(libDir, "Lib.csproj")));

            // Actual run fixes duplicate property in Lib and bumps both Lib (1.2.4) and dependent App (2.0.1)
            await runner.RunAllPlugins(root, shouldTakeAction: true, onlyRunUpdatePlugin: false);
            Assert.Contains("<Version>1.2.4</Version>", await File.ReadAllTextAsync(Path.Combine(libDir, "Lib.csproj")));
            Assert.Contains("<Version>2.0.1</Version>", await File.ReadAllTextAsync(Path.Combine(appDir, "App.csproj")));

            // Direct IncreaseVersionAction coverage
            var libProject = (await extractor.Parse(libDir)).AllProjects.Single();
            var inc = new IncreaseVersionAction(libProject, new NugetVersion("1.2.5"));
            Assert.AreEqual("1.2.5", inc.NewVersion.ToString());
            Assert.Contains("release a new version", inc.BuildMessage());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ninja-plugins-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<List<IAction>> CollectAsync(IAsyncEnumerable<IAction> stream)
    {
        var list = new List<IAction>();
        await foreach (var item in stream)
        {
            list.Add(item);
        }
        return list;
    }

    private static HttpResponseMessage JsonOk(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}

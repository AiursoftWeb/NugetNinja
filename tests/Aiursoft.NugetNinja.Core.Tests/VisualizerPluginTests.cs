using System.Net;
using System.Text;
using Aiursoft.Canon;
using Aiursoft.CommandFramework;
using Aiursoft.NugetNinja.Core.Model.Framework;
using Aiursoft.NugetNinja.Core.Services.Analyser;
using Aiursoft.NugetNinja.Core.Services.Extractor;
using Aiursoft.NugetNinja.Core.Services.Nuget;
using Aiursoft.NugetNinja.VisualizerPlugin;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.NugetNinja.Core.Tests;

[TestClass]
public class VisualizerPluginTests
{
    [TestMethod]
    public async Task VisualizerEntry_RendersProjectAndTransitivePackageRelationships_WithExcludesAndDepth()
    {
        var root = Path.Combine(Path.GetTempPath(), "ninja-viz-" + Guid.NewGuid());
        try
        {
            var appDir = Path.Combine(root, "App");
            var libDir = Path.Combine(root, "Lib");
            var ignoredDir = Path.Combine(root, "Ignored.Tests");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(libDir);
            Directory.CreateDirectory(ignoredDir);

            await File.WriteAllTextAsync(Path.Combine(libDir, "Lib.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(ignoredDir, "Ignored.Tests.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(appDir, "App.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Lib\Lib.csproj" />
                    <ProjectReference Include="..\Ignored.Tests\Ignored.Tests.csproj" />
                    <PackageReference Include="PkgA" Version="1.0.0" />
                    <PackageReference Include="Ignored.Pkg" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);

            using var handler = new FakeNugetHandler(uri =>
            {
                if (uri.EndsWith("/v3/index.json", StringComparison.Ordinal))
                {
                    return """
                    {
                      "resources": [
                        { "@id": "https://fake.nuget.test/flat/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "https://fake.nuget.test/reg/", "@type": "RegistrationsBaseUrl/3.6.0" }
                      ]
                    }
                    """;
                }

                if (uri.EndsWith("/flat/pkga/1.0.0/pkga.nuspec", StringComparison.Ordinal))
                {
                    return """
                    <package><metadata><dependencies>
                      <dependency id="PkgB" version="2.0.0" />
                      <dependency id="Ignored.Transitive" version="1.0.0" />
                    </dependencies></metadata></package>
                    """;
                }

                if (uri.EndsWith("/flat/pkgb/2.0.0/pkgb.nuspec", StringComparison.Ordinal))
                {
                    return """
                    <package><metadata><dependencies>
                      <dependency id="PkgC" version="3.0.0" />
                    </dependencies></metadata></package>
                    """;
                }

                throw new AssertFailedException($"Unexpected NuGet request: {uri}");
            });

            using var memoryCache = new MemoryCache(new MemoryCacheOptions());
            var cacheService = new CacheService(memoryCache, NullLogger<CacheService>.Instance);
            var nuget = new NugetService(
                cacheService,
                new HttpClient(handler),
                NullLogger<NugetService>.Instance,
                Options.Create(new AppSettings { CustomNugetServer = "https://fake.nuget.test/v3/index.json" }),
                new VersionCrossChecker());
            var extractor = new Extractor(NullLogger<Extractor>.Instance);
            var entry = new Entry(nuget, extractor);

            // Full run with depth=3 (resolves PkgA -> PkgB -> PkgC, excludes Ignored)
            await entry.OnServiceStartedAsync(root, depth: 3, excludes: ["Ignored"], localOnly: false);

            // Local-only run (skips NuGet calls)
            await entry.OnServiceStartedAsync(root, depth: 1, excludes: [], localOnly: true);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task VisualizerHandler_RunsLocalOnlyViaCommandApp()
    {
        var root = Path.Combine(Path.GetTempPath(), "ninja-viz-cli-" + Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "A.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="B.csproj" /></ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "B.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);

            var app = new NestedCommandApp()
                .WithFeature(new VisualizerHandler())
                .WithGlobalOptions(OptionsProvider.PathOptions)
                .WithGlobalOptions(OptionsProvider.VerboseOption)
                .WithGlobalOptions(OptionsProvider.CustomNugetServerOption)
                .WithGlobalOptions(OptionsProvider.PatTokenOption);

            var result = await app.TestRunAsync(["visualize", "--path", root, "--local", "--excludes", "Foo, Bar", "--depth", "2"]);
            Assert.AreEqual(0, result.ProgramReturn);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class FakeNugetHandler(Func<string, string> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = responder(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}

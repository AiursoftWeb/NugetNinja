using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.Canon;
using Aiursoft.CommandFramework;
using Aiursoft.NugetNinja.Core.Model.Framework;
using Aiursoft.NugetNinja.Core.Model.Workspace;
using Aiursoft.NugetNinja.Core.Services.Analyser;
using Aiursoft.NugetNinja.Core.Services.Nuget;
using Aiursoft.NugetNinja.Core.Services.Nuget.Models;
using Aiursoft.NugetNinja.Core.Services.Utils;
using Aiursoft.NugetNinja.UselessProjectReferencePlugin.App;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.NugetNinja.Core.Tests;

[TestClass]
public class CoreCoverageTests
{
    [TestMethod]
    public async Task ServiceCommandHandler_ExecutesProjectReferenceHandlerOffline()
    {
        var root = Path.Combine(Path.GetTempPath(), "ninja-svc-cmd-" + Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "Solo.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);

            var app = new NestedCommandApp()
                .WithFeature(new ProjectReferenceHandler())
                .WithGlobalOptions(OptionsProvider.PathOptions)
                .WithGlobalOptions(OptionsProvider.DryRunOption)
                .WithGlobalOptions(OptionsProvider.VerboseOption)
                .WithGlobalOptions(OptionsProvider.AllowPreviewOption)
                .WithGlobalOptions(OptionsProvider.CustomNugetServerOption)
                .WithGlobalOptions(OptionsProvider.NpmRegistryOption)
                .WithGlobalOptions(OptionsProvider.PatTokenOption)
                .WithGlobalOptions(OptionsProvider.AllowPackageVersionCrossMicrosoftRuntime);

            var result = await app.TestRunAsync(["clean-prj", "--path", root, "--dry-run"]);
            Assert.AreEqual(0, result.ProgramReturn);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void Utils_HelperAndStringExtensions()
    {
        var version = Helper.AppVersion;
        Assert.IsNotNull(version);

        var rooted = Path.GetFullPath(Path.GetTempPath());
        Assert.AreEqual(rooted, StringExtensions.GetAbsolutePath("/ignored", rooted));

        var combined = StringExtensions.GetAbsolutePath("/tmp/base", @"sub\file.csproj");
        Assert.IsTrue(combined.EndsWith(Path.Combine("sub", "file.csproj"), StringComparison.Ordinal));

        var auth = StringExtensions.PatToHeader("my-secret");
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":my-secret")), auth);
    }

    [TestMethod]
    public void RegistrationIndex_ParsesStringObjectAndNullCatalogEntry()
    {
        var stringEntry = JsonSerializer.Deserialize<RegistrationIndex>("""{"catalogEntry":"https://example.test/cat/1"}""")!;
        Assert.AreEqual("https://example.test/cat/1", stringEntry.GetCatalogEntryUrl());
        Assert.IsNull(stringEntry.GetInlineCatalogInfo());

        var objectEntry = JsonSerializer.Deserialize<RegistrationIndex>("""
            {
              "catalogEntry": {
                "@id": "https://example.test/cat/2",
                "deprecation": { "message": "old", "reasons": ["Legacy"], "alternatePackage": { "id": "New", "range": "[1.0.0, )" } },
                "vulnerabilities": [{ "@id": "v1", "@type": "PackageVulnerability", "advisoryUrl": "https://adv.test", "severity": "2" }]
              }
            }
            """)!;
        Assert.AreEqual("https://example.test/cat/2", objectEntry.GetCatalogEntryUrl());
        var inline = objectEntry.GetInlineCatalogInfo();
        Assert.IsNotNull(inline);
        Assert.AreEqual("old", inline.Deprecation?.Message);
        Assert.AreEqual("New", inline.Deprecation?.AlternatePackage?.Id);
        Assert.AreEqual("[1.0.0, )", inline.Deprecation?.AlternatePackage?.Range);
        Assert.HasCount(1, inline.Vulnerabilities!);

        var nullEntry = JsonSerializer.Deserialize<RegistrationIndex>("""{"catalogEntry":null}""")!;
        Assert.IsNull(nullEntry.GetCatalogEntryUrl());
        Assert.IsNull(nullEntry.GetInlineCatalogInfo());
    }

    [TestMethod]
    public async Task NugetService_HandlesAzureCnRewriteGzipPatTokenAndErrors()
    {
        string? seenAuthHeader = null;
        using var handler = new StubHandler(req =>
        {
            seenAuthHeader = req.Headers.Authorization?.ToString();
            var uri = req.RequestUri!.AbsoluteUri;

            if (uri == "https://nuget.azure.cn/v3/index.json")
            {
                var json = """
                {
                  "version": "3.0.0",
                  "resources": [
                    { "@id": "https://api.nuget.org/v3-flatcontainer/", "@type": "PackageBaseAddress/3.0.0" },
                    { "@id": "https://api.nuget.org/v3/registration5-semver1/", "@type": "RegistrationsBaseUrl/3.6.0" }
                  ]
                }
                """;
                using var ms = new MemoryStream();
                using (var gzip = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
                using (var writer = new StreamWriter(gzip, Encoding.UTF8))
                {
                    writer.Write(json);
                }
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ms.ToArray()) };
                resp.Content.Headers.ContentEncoding.Add("gzip");
                return resp;
            }

            if (uri == "https://missing-pkg.test/v3/index.json")
            {
                return JsonOk("""{ "resources": [{ "@id": "https://x/", "@type": "RegistrationsBaseUrl/3.6.0" }] }""");
            }

            if (uri == "https://missing-reg.test/v3/index.json")
            {
                return JsonOk("""{ "resources": [{ "@id": "https://x/", "@type": "PackageBaseAddress/3.0.0" }] }""");
            }

            if (uri == "https://bad-json.test/v3/index.json")
            {
                return JsonOk("not json at all");
            }

            if (uri == "https://null-json.test/v3/index.json")
            {
                return JsonOk("null");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var nuget = new NugetService(
            new CacheService(memoryCache, NullLogger<CacheService>.Instance),
            new HttpClient(handler),
            NullLogger<NugetService>.Instance,
            Options.Create(new AppSettings
            {
                CustomNugetServer = "https://nuget.azure.cn/",
                PatToken = "pat-123"
            }),
            new VersionCrossChecker());

        var endpoints = await nuget.GetApiEndpoint();
        Assert.AreEqual("https://nuget.azure.cn/v3-flatcontainer/", endpoints.PackageBaseAddress);
        Assert.AreEqual("https://nuget.azure.cn/v3/registration5-semver1/", endpoints.RegistrationsBaseUrl);
        Assert.AreEqual(StringExtensions.PatToHeader("pat-123"), seenAuthHeader);

        await Assert.ThrowsExactlyAsync<WebException>(() => nuget.GetApiEndpoint("https://missing-pkg.test"));
        await Assert.ThrowsExactlyAsync<WebException>(() => nuget.GetApiEndpoint("https://missing-reg.test"));
        await Assert.ThrowsExactlyAsync<WebException>(() => nuget.GetApiEndpoint("https://bad-json.test"));
        await Assert.ThrowsExactlyAsync<WebException>(() => nuget.GetApiEndpoint("https://null-json.test"));
        await Assert.ThrowsExactlyAsync<WebException>(() => nuget.GetApiEndpoint("https://not-found.test"));
    }

    [TestMethod]
    public async Task NugetService_VulnerabilityRangeMatchingAndEmptyPages()
    {
        using var handler = new StubHandler(req =>
        {
            var uri = req.RequestUri!.AbsoluteUri;
            if (uri.EndsWith("/v3/index.json", StringComparison.Ordinal))
            {
                return JsonOk("""
                {
                  "resources": [
                    { "@id": "https://v.test/flat/", "@type": "PackageBaseAddress/3.0.0" },
                    { "@id": "https://v.test/reg/", "@type": "RegistrationsBaseUrl/3.6.0" },
                    { "@id": "https://v.test/vuln/index.json", "@type": "VulnerabilityInfo/6.7.0" }
                  ]
                }
                """);
            }

            if (uri.EndsWith("/vuln/index.json", StringComparison.Ordinal))
            {
                return JsonOk("""
                [
                  { "@name": "base", "@id": "https://v.test/vuln/page0.json" },
                  { "@name": "update", "@id": "https://v.test/vuln/page1.json" }
                ]
                """);
            }

            if (uri.EndsWith("/vuln/page0.json", StringComparison.Ordinal))
            {
                return JsonOk("[]");
            }

            if (uri.EndsWith("/vuln/page1.json", StringComparison.Ordinal))
            {
                return JsonOk("""
                {
                  "exactpkg": [{ "url": "https://adv/exact", "severity": 1, "versions": "[1.2.3]" }],
                  "rangepkg": [{ "url": "https://adv/range", "severity": 2, "versions": "(1.0.0, 2.0.0]" }],
                  "allpkg": [{ "url": "https://adv/all", "severity": 3, "versions": "" }]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var nuget = new NugetService(
            new CacheService(memoryCache, NullLogger<CacheService>.Instance),
            new HttpClient(handler),
            NullLogger<NugetService>.Instance,
            Options.Create(new AppSettings { CustomNugetServer = "https://v.test/v3/index.json" }),
            new VersionCrossChecker());

        Assert.HasCount(1, await nuget.GetKnownVulnerabilities(new Package("ExactPkg", new NugetVersion("1.2.3"))));
        Assert.IsEmpty(await nuget.GetKnownVulnerabilities(new Package("ExactPkg", new NugetVersion("1.2.4"))));
        Assert.IsEmpty(await nuget.GetKnownVulnerabilities(new Package("RangePkg", new NugetVersion("1.0.0"))));
        Assert.HasCount(1, await nuget.GetKnownVulnerabilities(new Package("RangePkg", new NugetVersion("2.0.0"))));
        Assert.IsEmpty(await nuget.GetKnownVulnerabilities(new Package("RangePkg", new NugetVersion("2.0.1"))));
        Assert.HasCount(1, await nuget.GetKnownVulnerabilities(new Package("AllPkg", new NugetVersion("9.9.9"))));
        Assert.IsEmpty(await nuget.GetKnownVulnerabilities(new Package("CleanPkg", new NugetVersion("1.0.0"))));
    }

    private static HttpResponseMessage JsonOk(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}

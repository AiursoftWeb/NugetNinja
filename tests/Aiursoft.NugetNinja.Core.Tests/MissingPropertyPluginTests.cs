using System.Xml.Linq;
using Aiursoft.CSTools.Services;
using Aiursoft.NugetNinja.Core.Abstracts;
using Aiursoft.NugetNinja.Core.Model.Workspace;
using Aiursoft.NugetNinja.Core.Services.Extractor;
using Aiursoft.NugetNinja.MissingPropertyPlugin.Models;
using Aiursoft.NugetNinja.MissingPropertyPlugin.Services;
using Microsoft.Extensions.Logging.Abstractions;
using WorkspaceModel = Aiursoft.NugetNinja.Core.Model.Workspace.Model;

namespace Aiursoft.NugetNinja.Core.Tests;

[TestClass]
public class MissingPropertyPluginTests
{
    // ── LicenseExpressionParser ────────────────────────────────────

    [TestMethod]
    [DataRow("MIT License\n\nCopyright (c) 2026", "MIT")]
    [DataRow("Apache License\nVersion 2.0, January 2004", "Apache-2.0")]
    [DataRow("GNU GENERAL PUBLIC LICENSE\nVersion 3", "GPL-3.0")]
    [DataRow("BSD 3-Clause License\nRedistribution", "BSD-3-Clause")]
    [DataRow("ISC License\nPermission to use", "ISC")]
    [DataRow("Some custom proprietary text with no known headers", "")]
    public void LicenseExpressionParser_DetectsExpectedExpression(string content, string expected)
    {
        Assert.AreEqual(expected, LicenseExpressionParser.Parse(content));
    }

    [TestMethod]
    public void LicenseExpressionParser_FallsBackToFullContentScanAfterLine10()
    {
        var lines = Enumerable.Repeat("Header comment line", 12).Append("This project uses the MIT License.");
        var content = string.Join('\n', lines);

        Assert.AreEqual("MIT", LicenseExpressionParser.Parse(content));
    }

    // ── Models ─────────────────────────────────────────────────────

    [TestMethod]
    public async Task ResetRuntime_SingleAndMultipleRuntimes_UpdateCsproj()
    {
        var dir = CreateTempDir();
        try
        {
            var path = Path.Combine(dir, "App.csproj");
            await File.WriteAllTextAsync(path, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>netcoreapp3.1</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            var project = await LoadProjectAsync(path);

            var multi = new ResetRuntime(project, ["net8.0", "net10.0"], 2, 1);
            Assert.IsTrue(multi.BuildMessage().Contains("net8.0,net10.0", StringComparison.Ordinal));
            await multi.TakeActionAsync();

            var docMulti = XDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.AreEqual("net8.0;net10.0", docMulti.Descendants("TargetFrameworks").Single().Value);
            Assert.IsFalse(docMulti.Descendants("TargetFramework").Any());

            var single = new ResetRuntime(project, ["net10.0"], 0, 1);
            await single.TakeActionAsync();

            var docSingle = XDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.AreEqual("net10.0", docSingle.Descendants("TargetFramework").Single().Value);
            Assert.IsFalse(docSingle.Descendants("TargetFrameworks").Any());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task MissingProperty_And_PackFile_And_OtherActionModels()
    {
        var dir = CreateTempDir();
        try
        {
            var path = Path.Combine(dir, "Lib.csproj");
            await File.WriteAllTextAsync(path, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Microsoft.AspNetCore.App" Version="2.2.0" />
                  </ItemGroup>
                </Project>
                """);
            var project = await LoadProjectAsync(path);

            // MissingProperty message variants
            var missing = new MissingProperty(project, "Nullable", "enable");
            Assert.IsTrue(missing.BuildMessage().Contains("lacks of property 'Nullable'", StringComparison.Ordinal));
            var wrong = new MissingProperty(project, "Nullable", "enable", "disable");
            Assert.IsTrue(wrong.BuildMessage().Contains("was not suggested", StringComparison.Ordinal));
            var same = new MissingProperty(project, "Nullable", "enable", "enable");
            Assert.AreEqual(string.Empty, same.BuildMessage());

            // PackFile
            var packFile = new PackFile(project, "README.md");
            Assert.IsTrue(packFile.BuildMessage().Contains("README.md", StringComparison.Ordinal));
            await packFile.TakeActionAsync();

            // ObsoletePackageReference
            var obsolete = new ObsoletePackageReference(project, "Microsoft.AspNetCore.App");
            Assert.IsTrue(obsolete.BuildMessage().Contains("Microsoft.AspNetCore.App", StringComparison.Ordinal));
            await obsolete.TakeActionAsync();

            // InsertFrameworkReference
            var insertFw = new InsertFrameworkReference(project, "Microsoft.AspNetCore.App");
            Assert.IsTrue(insertFw.BuildMessage().Contains("Microsoft.AspNetCore.App", StringComparison.Ordinal));
            await insertFw.TakeActionAsync();

            // ResetSdkLevel
            var resetSdk = new ResetSdkLevel(project, "Microsoft.NET.Sdk.Web");
            Assert.IsTrue(resetSdk.BuildMessage().Contains("Microsoft.NET.Sdk.Web", StringComparison.Ordinal));
            Assert.AreEqual("Microsoft.NET.Sdk.Web", resetSdk.NewSdk);
            Assert.ThrowsExactly<NotImplementedException>(() => resetSdk.TakeActionAsync());

            var xml = await File.ReadAllTextAsync(path);
            Assert.IsFalse(xml.Contains("PackageReference Include=\"Microsoft.AspNetCore.App\"", StringComparison.Ordinal));
            Assert.IsTrue(xml.Contains("FrameworkReference Include=\"Microsoft.AspNetCore.App\"", StringComparison.Ordinal));
            Assert.IsTrue(xml.Contains("README.md", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ── MissingPropertyDetector ────────────────────────────────────

    [TestMethod]
    public async Task MissingPropertyDetector_DetectsObsoleteWebPackagesAndDeprecatedRuntime()
    {
        var dir = CreateTempDir();
        try
        {
            var path = Path.Combine(dir, "OldWeb.csproj");
            await File.WriteAllTextAsync(path, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>netcoreapp3.1</TargetFramework>
                    <OutputType>Exe</OutputType>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Microsoft.AspNetCore.App" Version="2.2.0" />
                    <PackageReference Include="Microsoft.AspNetCore.All" Version="2.2.0" />
                    <PackageReference Include="Microsoft.AspNetCore.Razor.Design" Version="2.2.0" />
                  </ItemGroup>
                </Project>
                """);
            var project = await LoadProjectAsync(path);
            var detector = new MissingPropertyDetector(
                new ProjectTypeDetector(NullLogger<ProjectTypeDetector>.Instance),
                NullLogger<MissingPropertyDetector>.Instance);

            var actions = await CollectActionsAsync(detector, project);

            Assert.HasCount(3, actions.OfType<ObsoletePackageReference>().ToList());
            Assert.HasCount(1, actions.OfType<InsertFrameworkReference>().ToList());
            Assert.HasCount(1, actions.OfType<ResetRuntime>().ToList());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    [DataRow("git@gitlab.example.test:aiursoft/demo.git", "https://gitlab.example.test/aiursoft/demo.git", "https://gitlab.example.test/aiursoft/demo")]
    [DataRow("ssh://git@gitlab.example.test/aiursoft/demo.git", "https://gitlab.example.test/aiursoft/demo.git", "https://gitlab.example.test/aiursoft/demo")]
    [DataRow("https://user:secret@gitlab.example.test/aiursoft/demo.git", "https://gitlab.example.test/aiursoft/demo.git", "https://gitlab.example.test/aiursoft/demo")]
    public async Task MissingPropertyDetector_PackableLibrary_FindsLicenseReadmeAndNormalizesGitRemote(
        string remoteUrl,
        string expectedRepoUrl,
        string expectedProjectUrl)
    {
        var root = CreateTempDir();
        try
        {
            var srcDir = Path.Combine(root, "src", "Aiursoft.MyCoolTool");
            Directory.CreateDirectory(srcDir);
            await File.WriteAllTextAsync(Path.Combine(root, "LICENSE.md"), "MIT License\n\nCopyright 2026");
            await File.WriteAllTextAsync(Path.Combine(root, "README.md"), "# Demo");

            var commands = new CommandService();
            var (initCode, _, initErr) = await commands.RunCommandAsync("git", "init -q", root);
            Assert.AreEqual(0, initCode, initErr);
            var (remoteCode, _, remoteErr) = await commands.RunCommandAsync("git", $"remote add origin {remoteUrl}", root);
            Assert.AreEqual(0, remoteCode, remoteErr);

            var csprojPath = Path.Combine(srcDir, "Aiursoft.MyCoolTool.csproj");
            await File.WriteAllTextAsync(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Version>1.0.0</Version>
                    <OutputType>Exe</OutputType>
                    <PackAsTool>true</PackAsTool>
                  </PropertyGroup>
                </Project>
                """);

            var project = await LoadProjectAsync(csprojPath);
            var detector = new MissingPropertyDetector(
                new ProjectTypeDetector(NullLogger<ProjectTypeDetector>.Instance),
                NullLogger<MissingPropertyDetector>.Instance);

            var actions = await CollectActionsAsync(detector, project);
            var messages = actions.Select(a => a.BuildMessage()).ToList();

            Assert.IsTrue(messages.Any(m => m.Contains("'ToolCommandName'", StringComparison.Ordinal) && m.Contains("'my-cool-tool'", StringComparison.Ordinal)));
            Assert.IsTrue(messages.Any(m => m.Contains("'PackageLicenseExpression'", StringComparison.Ordinal) && m.Contains("'MIT'", StringComparison.Ordinal)));
            Assert.IsTrue(messages.Any(m => m.Contains("'RepositoryUrl'", StringComparison.Ordinal) && m.Contains($"'{expectedRepoUrl}'", StringComparison.Ordinal)));
            Assert.IsTrue(messages.Any(m => m.Contains("'PackageProjectUrl'", StringComparison.Ordinal) && m.Contains($"'{expectedProjectUrl}'", StringComparison.Ordinal)));
            Assert.IsTrue(messages.Any(m => m.Contains("'PackageReadmeFile'", StringComparison.Ordinal) && m.Contains("'README.md'", StringComparison.Ordinal)));
            Assert.HasCount(1, actions.OfType<PackFile>().ToList());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ninja-missing-prop-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<Project> LoadProjectAsync(string path)
    {
        var extractor = new Extractor(NullLogger<Extractor>.Instance);
        var model = await extractor.Parse(Path.GetDirectoryName(path)!);
        return model.AllProjects.Single(p => p.PathOnDisk == Path.GetFullPath(path));
    }

    private static async Task<List<IAction>> CollectActionsAsync(MissingPropertyDetector detector, Project project)
    {
        var actions = new List<IAction>();
        await foreach (var action in detector.AnalyzeAsync(new WorkspaceModel { AllProjects = [project] }))
        {
            actions.Add(action);
        }

        return actions;
    }
}

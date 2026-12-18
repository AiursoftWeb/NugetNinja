using Aiursoft.NugetNinja.Core.Services.Extractor;
using Aiursoft.NugetNinja.Core.Services.Utils;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Aiursoft.NugetNinja.Core.Model.Workspace;

public class Model
{
    public List<Project> AllProjects { get; set; } = [];

    public List<Package> AllPackages { get; set; } = [];

    public NinjaConfig NinjaConfig { get; set; } = new();

    public string RootPath { get; set; } = null!;

    public async Task<Project> IncludeProject(string path, ILogger logger)
    {
        var projectInDatabases = AllProjects.FirstOrDefault(p => p.PathOnDisk == path);
        if (projectInDatabases != null)
        {
            return projectInDatabases;
        }

        logger.LogTrace("Inserting new project: {Path}", path);
        var builtProject = await BuildNewProject(path, logger);
        AllProjects.Add(builtProject);
        return builtProject;
    }

    private async Task<Project> BuildNewProject(string csprojPath, ILogger logger)
    {
        var csprojFolder = new FileInfo(csprojPath).Directory?.FullName
                           ?? throw new IOException(
                               $"Can not get the .csproj file location based on path: '{csprojPath}'!");
        var csprojContent = await File.ReadAllTextAsync(csprojPath);
        var csprojDoc = new HtmlDocument
        {
            OptionOutputOriginalCase = true,
            OptionAutoCloseOnEnd = true,
            OptionWriteEmptyNodes = true
        };
        csprojDoc.LoadHtml(csprojContent);
        var declared = csprojDoc.DocumentNode.Descendants("PackageReference")
            .Select(node => node.Attributes["Include"]?.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sameVersionGroups = NinjaConfig.Nuget?.SameVersionGroups
            .Where(group => group.Value.All(declared.Contains))
            .ToDictionary() ?? new Dictionary<string, string[]>();
        var packageReferences = GetPackageReferences(csprojDoc, sameVersionGroups.Values);
        var projectReferences = GetProjectReferences(csprojDoc, csprojFolder);
        var frameworkReferences = GetFrameworkReferences(csprojDoc);

        var subProjectReferenceObjects = new List<Project>();
        foreach (var projectReference in projectReferences)
        {
            var projectObject = await IncludeProject(projectReference, logger);
            subProjectReferenceObjects.Add(projectObject);
        }

        logger.LogTrace("Parsing new project: {Path}", csprojPath);
        var project = new Project(csprojPath, csprojDoc.DocumentNode)
        {
            PackageReferences = packageReferences.ToList(),
            SameVersionGroups = sameVersionGroups,
            ProjectReferences = subProjectReferenceObjects,
            FrameworkReferences = frameworkReferences.ToList()
        };
        return project;
    }

    private Package[] GetPackageReferences(HtmlDocument doc, IEnumerable<string[]> groups)
    {
        var grouped = groups.SelectMany(members => members).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var packageReferences = doc.DocumentNode
            .Descendants("PackageReference")
            .Where(node => !grouped.Contains(node.Attributes["Include"]?.Value ?? string.Empty) ||
                           Project.IsLiteralPackageVersion(node.Attributes["Version"]?.Value))
            .Select(p => new Package(
                p.GetRequiredAttributeValue("Include"),
                p.GetRequiredAttributeValue("Version"))
            {
                IsPrivateAssets = HasPrivateCompileAssets(p)
            })
            .ToArray();

        foreach (var package in packageReferences)
            if (!AllPackages.Any(p =>
                    p.Name == package.Name &&
                    p.Version == package.Version))
                AllPackages.Add(package);

        return packageReferences;
    }

    private static bool HasPrivateCompileAssets(HtmlNode node)
    {
        var raw = node.Attributes["PrivateAssets"]?.Value
                  ?? node.ChildNodes
                      .FirstOrDefault(c => string.Equals(c.Name, "PrivateAssets", StringComparison.OrdinalIgnoreCase))
                      ?.InnerText;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        return raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(token =>
                string.Equals(token, "all", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "compile", StringComparison.OrdinalIgnoreCase));
    }

    private string[] GetProjectReferences(HtmlDocument doc, string csprojFolder)
    {
        var projectReferences = doc.DocumentNode
            .Descendants("ProjectReference")
            .Select(p => p.GetRequiredAttributeValue("Include"))
            .Select(p => StringExtensions.GetAbsolutePath(csprojFolder, p))
            .ToArray();

        return projectReferences;
    }

    private string[] GetFrameworkReferences(HtmlDocument doc)
    {
        var projectReferences = doc.DocumentNode
            .Descendants("FrameworkReference")
            .Select(p => p.GetRequiredAttributeValue("Include"))
            .ToArray();

        return projectReferences;
    }
}

namespace Aiursoft.NugetNinja.Core.Services.Nuget.Models;

public enum NugetLicenseKind
{
    None,
    Expression,
    File,
    LegacyUrl
}

public sealed record NugetPackageLicenseInfo(NugetLicenseKind Kind, string Value)
{
    public string DisplayString => Kind switch
    {
        NugetLicenseKind.Expression => $"expression:{Value}",
        NugetLicenseKind.File => $"file:{Value}",
        NugetLicenseKind.LegacyUrl => $"url:{Value}",
        _ => "none"
    };
}

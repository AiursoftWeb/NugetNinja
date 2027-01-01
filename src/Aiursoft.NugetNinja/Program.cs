using Aiursoft.CommandFramework;
using Aiursoft.NugetNinja.AllOfficialsPlugin.App;
using Aiursoft.NugetNinja.Core.Model.Framework;
using Aiursoft.NugetNinja.DeprecatedPackagePlugin.App;
using Aiursoft.NugetNinja.DuplicatePropertyPlugin.App;
using Aiursoft.NugetNinja.ExpectFilesPlugin.App;
using Aiursoft.NugetNinja.MissingPropertyPlugin.App;
using Aiursoft.NugetNinja.PossiblePackageUpgradePlugin.App;
using Aiursoft.NugetNinja.UselessPackageReferencePlugin.App;
using Aiursoft.NugetNinja.UselessProjectReferencePlugin.App;
using Aiursoft.NugetNinja.VisualizerPlugin;

return await new NestedCommandApp()
    .WithFeature(new AllOfficialsHandler())
    .WithFeature(new MissingPropertyHandler())
    .WithFeature(new DuplicatePropertyHandler())
    .WithFeature(new DeprecatedPackageHandler())
    .WithFeature(new PackageUpgradeHandler())
    .WithFeature(new PackageReferenceHandler())
    .WithFeature(new ProjectReferenceHandler())
    .WithFeature(new VisualizerHandler())
    .WithFeature(new ExpectFilesHandler())
    .WithGlobalOptions(OptionsProvider.PathOptions)
    .WithGlobalOptions(OptionsProvider.DryRunOption)
    .WithGlobalOptions(OptionsProvider.VerboseOption)
    .WithGlobalOptions(OptionsProvider.AllowPreviewOption)
    .WithGlobalOptions(OptionsProvider.CustomNugetServerOption)
    .WithGlobalOptions(OptionsProvider.NpmRegistryOption)
    .WithGlobalOptions(OptionsProvider.PatTokenOption)
    .WithGlobalOptions(OptionsProvider.AllowPackageVersionCrossMicrosoftRuntime)
    .WithGlobalOptions(OptionsProvider.S360EndpointOption)
    .WithGlobalOptions(OptionsProvider.S360ApiKeyOption)
    .RunAsync(args);
    


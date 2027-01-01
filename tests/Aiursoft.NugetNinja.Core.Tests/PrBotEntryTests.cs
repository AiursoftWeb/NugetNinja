using System.Net;
using System.Text;
using Aiursoft.Canon;
using Aiursoft.CSTools.Services;
using Aiursoft.GitRunner;
using Aiursoft.GitRunner.Services;
using Aiursoft.NugetNinja.AllOfficialsPlugin.Services;
using Aiursoft.NugetNinja.Core.Model.Framework;
using Aiursoft.NugetNinja.Core.Services.Analyser;
using Aiursoft.NugetNinja.Core.Services.Extractor;
using Aiursoft.NugetNinja.Core.Services.Nuget;
using Aiursoft.NugetNinja.DeprecatedPackagePlugin.Services;
using Aiursoft.NugetNinja.DuplicatePropertyPlugin.Services;
using Aiursoft.NugetNinja.ExpectFilesPlugin.Services;
using Aiursoft.NugetNinja.GitServerBase.Models;
using Aiursoft.NugetNinja.GitServerBase.Models.Abstractions;
using Aiursoft.NugetNinja.GitServerBase.Services;
using Aiursoft.NugetNinja.GitServerBase.Services.Providers;
using Aiursoft.NugetNinja.MissingPropertyPlugin.Services;
using Aiursoft.NugetNinja.PossiblePackageUpgradePlugin.Services;
using Aiursoft.NugetNinja.PrBot;
using Aiursoft.NugetNinja.PrBot.Configuration;
using Aiursoft.NugetNinja.PrBot.Services;
using Aiursoft.NugetNinja.UselessPackageReferencePlugin.Services;
using Aiursoft.NugetNinja.UselessProjectReferencePlugin.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.NugetNinja.Core.Tests;

[TestClass]
[DoNotParallelize]
public class PrBotEntryTests
{
    [TestMethod]
    public async Task LocalizationService_SkipsWhenDisabledMisconfiguredOrNoResources()
    {
        var root = CreateTempDir();
        try
        {
            var services = new ServiceCollection().BuildServiceProvider();
            var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
            var retry = new RetryEngine(NullLogger<RetryEngine>.Instance);

            var disabled = new LocalizationService(scopeFactory, retry,
                Options.Create(new PrBotOptions { LocalizationEnabled = false }),
                NullLogger<LocalizationService>.Instance);
            Assert.IsFalse(await disabled.LocalizeProjectAsync(root));

            var missingOllama = new LocalizationService(scopeFactory, retry,
                Options.Create(new PrBotOptions { LocalizationEnabled = true }),
                NullLogger<LocalizationService>.Instance);
            Assert.IsFalse(await missingOllama.LocalizeProjectAsync(root));

            var noLangs = new LocalizationService(scopeFactory, retry,
                Options.Create(new PrBotOptions
                {
                    LocalizationEnabled = true,
                    OllamaApiEndpoint = "https://ollama.test",
                    OllamaModel = "llama",
                    OllamaApiKey = "key",
                    LocalizationTargetLanguages = []
                }),
                NullLogger<LocalizationService>.Instance);
            Assert.IsFalse(await noLangs.LocalizeProjectAsync(root));

            var noCsproj = new LocalizationService(scopeFactory, retry,
                Options.Create(new PrBotOptions
                {
                    LocalizationEnabled = true,
                    OllamaApiEndpoint = "https://ollama.test",
                    OllamaModel = "llama",
                    OllamaApiKey = "key",
                    LocalizationTargetLanguages = ["zh-CN"]
                }),
                NullLogger<LocalizationService>.Instance);
            Assert.IsFalse(await noCsproj.LocalizeProjectAsync(root));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task PrBotEntry_StandardFlow_FixesRepoPushesAndCreatesPr()
    {
        var root = CreateTempDir();
        try
        {
            var (upstreamBare, forkBare) = await CreateLocalBareRepoPairAsync(root, includeCooldowns: false, includeDuplicateProp: true);
            var vcs = new FakeVersionControlService(
                [
                    new Repository
                    {
                        Id = 101,
                        Name = "demo",
                        FullName = "org/demo",
                        DefaultBranch = "master",
                        CloneUrl = upstreamBare,
                        Archived = false,
                        Owner = new User { Login = "org" }
                    },
                    // Invalid repo (missing Name) should be caught and logged without aborting
                    new Repository
                    {
                        Id = 102,
                        Name = "",
                        FullName = "org/bad",
                        Archived = false,
                        Owner = new User { Login = "org" }
                    }
                ],
                forkBare,
                forkPath: "demo");

            var envVar = "NINJA_PRBOT_TEST_TOKEN_" + Guid.NewGuid().ToString("N");
            var server = new Server
            {
                Provider = "FakeGit",
                EndPoint = "https://git.example.test",
                PushEndPoint = "https://{0}@git.example.test",
                DisplayName = "Bot",
                UserName = "bot",
                UserEmail = "bot@example.test",
                ContributionBranch = "bot/auto-fix",
                Token = "secret-token",
                HttpTokenEnvironmentVariable = envVar
            };

            var entry = CreateEntry(root, [server], vcs);
            await entry.RunAsync();

            Assert.AreEqual(1, vcs.CreatedPullRequests);
            Assert.IsNull(Environment.GetEnvironmentVariable(envVar));
            Assert.IsNull(Environment.GetEnvironmentVariable(envVar + "_ORIGIN"));

            // Second run with existing open PR skips creating duplicate PR
            vcs.OpenPullRequestExists = true;
            await entry.RunAsync();
            Assert.AreEqual(1, vcs.CreatedPullRequests);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task PrBotEntry_NoChangesRepo_SkipsCommitAndPr()
    {
        var root = CreateTempDir();
        try
        {
            var (upstreamBare, forkBare) = await CreateLocalBareRepoPairAsync(root, includeCooldowns: false, includeDuplicateProp: false);
            var vcs = new FakeVersionControlService(
                [
                    new Repository
                    {
                        Id = 201,
                        Name = "clean",
                        FullName = "org/clean",
                        DefaultBranch = "master",
                        CloneUrl = upstreamBare,
                        Archived = false,
                        Owner = new User { Login = "org" }
                    }
                ],
                forkBare,
                forkPath: "clean");

            var server = new Server
            {
                Provider = "FakeGit",
                EndPoint = "https://git.example.test",
                PushEndPoint = "https://{0}@git.example.test",
                DisplayName = "Bot",
                UserName = "bot",
                UserEmail = "bot@example.test",
                ContributionBranch = "bot/auto-fix",
                Token = "secret-token"
            };

            var entry = CreateEntry(root, [server], vcs);
            await entry.RunAsync();
            Assert.AreEqual(0, vcs.CreatedPullRequests);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task PrBotEntry_CooldownFlow_PushesCreatesPrAndPreservesOnSecondRun()
    {
        var root = CreateTempDir();
        try
        {
            var (upstreamBare, forkBare) = await CreateLocalBareRepoPairAsync(root, includeCooldowns: true, includeDuplicateProp: true);
            var vcs = new FakeVersionControlService(
                [
                    new Repository
                    {
                        Id = 301,
                        Name = "cooled",
                        FullName = "org/cooled",
                        DefaultBranch = "master",
                        CloneUrl = upstreamBare,
                        Archived = false,
                        Owner = new User { Login = "org" }
                    }
                ],
                forkBare,
                forkPath: "cooled");

            var server = new Server
            {
                Provider = "FakeGit",
                EndPoint = "https://git.example.test",
                PushEndPoint = "https://{0}@git.example.test",
                DisplayName = "Bot",
                UserName = "bot",
                UserEmail = "bot@example.test",
                ContributionBranch = "bot/auto-fix",
                Token = "secret-token"
            };

            var entry = CreateEntry(root, [server], vcs);
            await entry.RunAsync();
            Assert.AreEqual(1, vcs.CreatedPullRequests);

            // Second run with open PR preserves existing proposal and detects no new changes
            vcs.OpenPullRequestExists = true;
            await entry.RunAsync();
            Assert.AreEqual(1, vcs.CreatedPullRequests);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task PrBotEntry_RejectsNonHttpsHttpTokenExport()
    {
        var root = CreateTempDir();
        try
        {
            var vcs = new FakeVersionControlService([], root, forkPath: "x");
            var server = new Server
            {
                Provider = "FakeGit",
                EndPoint = "http://insecure.example.test",
                UserName = "bot",
                Token = "tok",
                HttpTokenEnvironmentVariable = "NINJA_INSECURE_TEST"
            };

            var entry = CreateEntry(root, [server], vcs);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => entry.RunAsync());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static Entry CreateEntry(string root, List<Server> servers, FakeVersionControlService vcs)
    {
        var workspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceDir);

        var commands = new CommandService();
        var retry = new RetryEngine(NullLogger<RetryEngine>.Instance);
        var extractor = new Extractor(NullLogger<Extractor>.Instance);
        var enumerator = new ProjectsEnumerator();

        var httpClient = new HttpClient(new EmptyNugetHandler());
        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var nuget = new NugetService(
            new CacheService(memoryCache, NullLogger<CacheService>.Instance),
            httpClient,
            NullLogger<NugetService>.Instance,
            Options.Create(new AppSettings { CustomNugetServer = "https://fake.nuget.test/v3/index.json" }),
            new VersionCrossChecker());

        var secOverride = new TransitiveSecurityOverrideService(
            NullLogger<TransitiveSecurityOverrideService>.Instance, nuget, enumerator);
        var npmDetector = new NpmPackageUpgradeDetector();
        var licenseGuard = new MajorBumpLicenseGuard(
            NullLogger<MajorBumpLicenseGuard>.Instance,
            nuget,
            httpClient,
            Options.Create(new AppSettings { CustomNugetServer = "https://fake.nuget.test/v3/index.json" }));
        var allOfficials = new RunAllOfficialPluginsService(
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

        var workspaceManager = new WorkspaceManager(
            NullLogger<WorkspaceManager>.Instance,
            retry,
            new GitCommandRunner(commands, NullLogger<GitCommandRunner>.Instance));
        var services = new ServiceCollection().BuildServiceProvider();
        var localization = new LocalizationService(
            services.GetRequiredService<IServiceScopeFactory>(),
            retry,
            Options.Create(new PrBotOptions { LocalizationEnabled = false }),
            NullLogger<LocalizationService>.Instance);

        var tokenStore = new TokenStoreService(NullLogger<TokenStoreService>.Instance, workspaceDir);
        var tokenManager = new TokenManagementService([vcs], tokenStore, NullLogger<TokenManagementService>.Instance);

        return new Entry(
            retry,
            Options.Create(servers),
            [vcs],
            allOfficials,
            workspaceManager,
            commands,
            extractor,
            localization,
            tokenManager,
            Options.Create(new PrBotOptions { WorkspacePath = workspaceDir }),
            NullLogger<Entry>.Instance);
    }

    private static async Task<(string upstreamBare, string forkBare)> CreateLocalBareRepoPairAsync(
        string root, bool includeCooldowns, bool includeDuplicateProp)
    {
        var commands = new CommandService();
        var upstreamBare = Path.Combine(root, "upstream.git");
        var forkBare = Path.Combine(root, "fork.git");
        var seed = Path.Combine(root, "seed");
        Directory.CreateDirectory(upstreamBare);
        Directory.CreateDirectory(forkBare);
        Directory.CreateDirectory(seed);

        await RunGit(commands, upstreamBare, "init --bare -b master");
        await RunGit(commands, forkBare, "init --bare -b master");
        await RunGit(commands, seed, "init -b master");
        await RunGit(commands, seed, "config user.name Test");
        await RunGit(commands, seed, "config user.email test@example.test");
        await RunGit(commands, seed, "config commit.gpgsign false");

        var dupLine = includeDuplicateProp ? "\n    <Nullable>enable</Nullable>" : string.Empty;
        await File.WriteAllTextAsync(Path.Combine(seed, "Demo.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputType>Library</OutputType>
                <AssemblyName>Demo</AssemblyName>
                <RootNamespace>Demo</RootNamespace>
                <IsTestProject>false</IsTestProject>
                <IsPackable>false</IsPackable>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>{dupLine}
              </PropertyGroup>
            </Project>
            """);

        if (includeCooldowns)
        {
            await File.WriteAllTextAsync(Path.Combine(seed, "ninja.yaml"), """
                proposalCooldowns:
                  nuget: 7d
                  npm: 7d
                  translation: 7d
                """);
        }

        await RunGit(commands, seed, "add .");
        await RunGit(commands, seed, "commit -m init");
        await RunGit(commands, seed, $"remote add origin \"{upstreamBare}\"");
        await RunGit(commands, seed, "push origin master");
        await RunGit(commands, seed, $"push \"{forkBare}\" master");
        return (upstreamBare, forkBare);
    }

    private static async Task RunGit(CommandService commands, string dir, string args)
    {
        var (code, _, err) = await commands.RunCommandAsync("git", args, dir);
        Assert.AreEqual(0, code, $"git {args} failed: {err}");
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ninja-prbot-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class EmptyNugetHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"resources":[]}""", Encoding.UTF8, "application/json")
            });
    }

    private sealed class FakeVersionControlService(
        IReadOnlyList<Repository> stars,
        string forkPushPath,
        string? forkPath) : IVersionControlService
    {
        public int CreatedPullRequests { get; private set; }
        public bool OpenPullRequestExists { get; set; }

        public string GetName() => "FakeGit";
        public bool SupportsTokenRotation => false;

        public Task<bool> RepoExists(string endPoint, string orgName, string repoName, string patToken)
            => Task.FromResult(forkPath is not null);

        public Task<Repository> GetRepository(string endPoint, string org, string repo, string patToken)
            => Task.FromResult(stars.First());

        public Task ForkRepo(string endPoint, string org, string repo, string patToken)
            => Task.CompletedTask;

        public Task<string?> FindForkPath(string endPoint, string userName, Repository upstreamRepo, string patToken)
            => Task.FromResult(forkPath);

        public Task<string> ForkRepoForUpstream(string endPoint, string userName, Repository upstreamRepo, string patToken)
            => Task.FromResult(upstreamRepo.Name!);

        public Task<bool> IsForkReady(string endPoint, string userName, string forkPathArg, Repository upstreamRepo, string patToken)
            => Task.FromResult(true);

        public async IAsyncEnumerable<Repository> GetMyStars(string endPoint, string userName, string patToken)
        {
            await Task.CompletedTask;
            foreach (var star in stars)
            {
                yield return star;
            }
        }

        public async IAsyncEnumerable<Issue> GetAssignedIssues(string endPoint, string userName, string patToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<bool> HasOpenPullRequestForIssue(string endPoint, int projectId, int issueId, string patToken)
            => Task.FromResult(false);

        public Task<IEnumerable<PullRequest>> GetPullRequests(string endPoint, string org, string repo, string head, string patToken)
        {
            IEnumerable<PullRequest> result = OpenPullRequestExists
                ? [new PullRequest { State = "open", User = new User { Login = "bot" } }]
                : [];
            return Task.FromResult(result);
        }

        public Task CreatePullRequest(string endPoint, string org, string repo, string head, string baseBranch, string title, string body, string patToken)
        {
            CreatedPullRequests++;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyCollection<MergeRequestSearchResult>> GetOpenMergeRequests(string endPoint, string userName, string patToken)
            => Task.FromResult<IReadOnlyCollection<MergeRequestSearchResult>>([]);

        public Task<DetailedMergeRequest> GetMergeRequestDetails(string endPoint, string userName, string patToken, int projectId, int mergeRequestId)
            => Task.FromResult(new DetailedMergeRequest());

        public Task MergeRequest(string endPoint, string patToken, int projectId, int mergeRequestId)
            => Task.CompletedTask;

        public Task<IReadOnlyCollection<PipelineJob>> GetPipelineJobs(string endPoint, string patToken, int projectId, int pipelineId)
            => Task.FromResult<IReadOnlyCollection<PipelineJob>>([]);

        public Task<string> GetJobLog(string endPoint, string patToken, int projectId, int jobId)
            => Task.FromResult(string.Empty);

        public string GetPushPath(Server connectionConfiguration, Repository repo)
            => forkPushPath;

        public Task<string> RotateToken(string endPoint, string oldToken)
            => Task.FromResult(oldToken);
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.NugetNinja.GitServerBase.Models;
using Aiursoft.NugetNinja.GitServerBase.Services;
using Aiursoft.NugetNinja.GitServerBase.Services.Providers.GitLab;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.NugetNinja.Core.Tests;

[TestClass]
public class GitLabForkResolutionTests
{
    private const string Endpoint = "https://gitlab.example.com";
    private const string BotUser = "nuget-ninja";
    private const string Token = "test-token";

    [TestMethod]
    public async Task FindForkPath_ReturnsDefaultPath_WhenForkMatchesUpstreamId()
    {
        var upstream = CreateRepo(644, "aiursoft", "rms");
        var handler = new StubHttpMessageHandler((method, uri, _) =>
        {
            Assert.AreEqual(HttpMethod.Get, method);
            Assert.AreEqual($"{Endpoint}/api/v4/projects/nuget-ninja%2Frms", uri);
            return JsonResponse(new
            {
                id = 900,
                path = "rms",
                path_with_namespace = "nuget-ninja/rms",
                @namespace = new { full_path = BotUser },
                forked_from_project = new { id = 644, path_with_namespace = "aiursoft/rms" }
            });
        });

        var service = CreateService(handler);
        var forkPath = await service.FindForkPath(Endpoint, BotUser, upstream, Token);

        Assert.AreEqual("rms", forkPath);
        Assert.HasCount(1, handler.Requests);
    }

    [TestMethod]
    public async Task FindForkPath_IgnoresCollisionWithDifferentUpstream_AndFindsOwnedDisambiguatedFork()
    {
        var upstream = CreateRepo(644, "aiursoft", "rms");
        var handler = new StubHttpMessageHandler((method, uri, _) =>
        {
            Assert.AreEqual(HttpMethod.Get, method);
            if (uri == $"{Endpoint}/api/v4/projects/nuget-ninja%2Frms")
            {
                // Stale fork belonging to archived moog/rms (id=525), NOT aiursoft/rms (id=644).
                return JsonResponse(new
                {
                    id = 700,
                    path = "rms",
                    path_with_namespace = "nuget-ninja/rms",
                    @namespace = new { full_path = BotUser },
                    forked_from_project = new { id = 525, path_with_namespace = "moog/rms" }
                });
            }

            if (uri == $"{Endpoint}/api/v4/projects/644/forks?owned=true&per_page=100")
            {
                return JsonResponse(new[]
                {
                    new
                    {
                        id = 901,
                        path = "rms-644",
                        path_with_namespace = "nuget-ninja/rms-644",
                        @namespace = new { full_path = BotUser },
                        forked_from_project = new { id = 644, path_with_namespace = "aiursoft/rms" }
                    }
                });
            }

            throw new AssertFailedException($"Unexpected request: {method} {uri}");
        });

        var service = CreateService(handler);
        var forkPath = await service.FindForkPath(Endpoint, BotUser, upstream, Token);

        Assert.AreEqual("rms-644", forkPath);
    }

    [TestMethod]
    public async Task FindForkPath_ReturnsNull_WhenDefaultPathIsDifferentUpstreamAndNoOwnedForkExists()
    {
        var upstream = CreateRepo(644, "aiursoft", "rms");
        var handler = new StubHttpMessageHandler((_, uri, _) =>
        {
            if (uri == $"{Endpoint}/api/v4/projects/nuget-ninja%2Frms")
            {
                return JsonResponse(new
                {
                    id = 700,
                    path = "rms",
                    path_with_namespace = "nuget-ninja/rms",
                    @namespace = new { full_path = BotUser },
                    forked_from_project = new { id = 525, path_with_namespace = "moog/rms" }
                });
            }

            if (uri == $"{Endpoint}/api/v4/projects/644/forks?owned=true&per_page=100")
            {
                return JsonResponse(Array.Empty<object>());
            }

            throw new AssertFailedException($"Unexpected request: {uri}");
        });

        var service = CreateService(handler);
        var forkPath = await service.FindForkPath(Endpoint, BotUser, upstream, Token);

        Assert.IsNull(forkPath);
    }

    [TestMethod]
    public async Task ForkRepoForUpstream_UsesDisambiguatedPath_WhenDefaultPathIsOccupied()
    {
        var upstream = CreateRepo(644, "aiursoft", "rms");
        string? capturedPostBody = null;
        var handler = new StubHttpMessageHandler((method, uri, body) =>
        {
            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v4/projects/nuget-ninja%2Frms")
            {
                return JsonResponse(new { id = 700, path = "rms" });
            }

            if (method == HttpMethod.Post && uri == $"{Endpoint}/api/v4/projects/644/fork")
            {
                capturedPostBody = body;
                return JsonResponse(new
                {
                    id = 901,
                    path = "rms-644",
                    path_with_namespace = "nuget-ninja/rms-644",
                    @namespace = new { full_path = BotUser },
                    forked_from_project = new { id = 644, path_with_namespace = "aiursoft/rms" }
                });
            }

            throw new AssertFailedException($"Unexpected request: {method} {uri}");
        });

        var service = CreateService(handler);
        var forkPath = await service.ForkRepoForUpstream(Endpoint, BotUser, upstream, Token);

        Assert.AreEqual("rms-644", forkPath);
        Assert.IsNotNull(capturedPostBody);
        using var doc = JsonDocument.Parse(capturedPostBody);
        Assert.AreEqual("rms-644", doc.RootElement.GetProperty("path").GetString());
        Assert.AreEqual("rms-644", doc.RootElement.GetProperty("name").GetString());
    }

    [TestMethod]
    public async Task ForkRepoForUpstream_UsesDefaultPath_WhenDefaultPathIsFree()
    {
        var upstream = CreateRepo(650, "aiursoft", "licenseserver");
        string? capturedPostBody = "sentinel";
        var handler = new StubHttpMessageHandler((method, uri, body) =>
        {
            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v4/projects/nuget-ninja%2Flicenseserver")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (method == HttpMethod.Post && uri == $"{Endpoint}/api/v4/projects/650/fork")
            {
                capturedPostBody = body;
                return JsonResponse(new
                {
                    id = 902,
                    path = "licenseserver",
                    path_with_namespace = "nuget-ninja/licenseserver",
                    @namespace = new { full_path = BotUser },
                    forked_from_project = new { id = 650, path_with_namespace = "aiursoft/licenseserver" }
                });
            }

            throw new AssertFailedException($"Unexpected request: {method} {uri}");
        });

        var service = CreateService(handler);
        var forkPath = await service.ForkRepoForUpstream(Endpoint, BotUser, upstream, Token);

        Assert.AreEqual("licenseserver", forkPath);
        Assert.IsNull(capturedPostBody);
    }

    [TestMethod]
    public async Task IsForkReady_WaitsForImportCompletionAndMatchingUpstream()
    {
        var upstream = CreateRepo(644, "aiursoft", "rms");
        var statuses = new Queue<string>(["started", "finished"]);
        var handler = new StubHttpMessageHandler((_, uri, _) =>
        {
            Assert.AreEqual($"{Endpoint}/api/v4/projects/nuget-ninja%2Frms-644", uri);
            return JsonResponse(new
            {
                id = 901,
                path = "rms-644",
                import_status = statuses.Dequeue(),
                forked_from_project = new { id = 644, path_with_namespace = "aiursoft/rms" }
            });
        });

        var service = CreateService(handler);
        Assert.IsFalse(await service.IsForkReady(Endpoint, BotUser, "rms-644", upstream, Token));
        Assert.IsTrue(await service.IsForkReady(Endpoint, BotUser, "rms-644", upstream, Token));
    }

    [TestMethod]
    public async Task CreatePullRequest_AndGetPushPath_UseDisambiguatedForkPath()
    {
        var upstream = CreateRepo(644, "aiursoft", "rms");
        string? capturedMrEndpoint = null;
        string? capturedMrBody = null;
        var handler = new StubHttpMessageHandler((method, uri, body) =>
        {
            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v4/projects/aiursoft%2Frms")
            {
                return JsonResponse(new { id = 644, path = "rms", path_with_namespace = "aiursoft/rms" });
            }

            if (method == HttpMethod.Post)
            {
                capturedMrEndpoint = uri;
                capturedMrBody = body;
                return JsonResponse(new { iid = 66 });
            }

            throw new AssertFailedException($"Unexpected request: {method} {uri}");
        });

        var service = CreateService(handler);
        await service.CreatePullRequest(
            Endpoint,
            "aiursoft",
            "rms",
            $"{BotUser}:users/nugetninja/evergreen",
            "master",
            "Auto dependencies upgrade by bot.",
            "Body",
            Token,
            "rms-644");

        Assert.AreEqual($"{Endpoint}/api/v4/projects/nuget-ninja%2Frms-644/merge_requests", capturedMrEndpoint);
        Assert.IsNotNull(capturedMrBody);
        using var doc = JsonDocument.Parse(capturedMrBody);
        Assert.AreEqual(644, doc.RootElement.GetProperty("target_project_id").GetInt32());
        Assert.AreEqual("users/nugetninja/evergreen", doc.RootElement.GetProperty("source_branch").GetString());

        var server = new Server
        {
            UserName = BotUser,
            Token = Token,
            PushEndPoint = "https://{0}@gitlab.example.com"
        };
        Assert.AreEqual($"https://{BotUser}:{Token}@gitlab.example.com/{BotUser}/rms-644.git",
            service.GetPushPath(server, upstream, "rms-644"));
        Assert.AreEqual($"https://{BotUser}:{Token}@gitlab.example.com/{BotUser}/rms.git",
            service.GetPushPath(server, upstream, null));
    }

    private static Repository CreateRepo(int id, string owner, string name) => new()
    {
        Id = id,
        Name = name,
        FullName = $"{owner}/{name}",
        DefaultBranch = "master",
        Owner = new User { Login = owner }
    };

    private static GitLabService CreateService(HttpMessageHandler handler)
    {
        var wrapper = new HttpWrapper(NullLogger<HttpWrapper>.Instance, new HttpClient(handler));
        return new GitLabService(wrapper, NullLogger<GitLabService>.Instance);
    }

    private static HttpResponseMessage JsonResponse(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpMessageHandler(Func<HttpMethod, string, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            Requests.Add((request.Method, uri));
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request.Method, uri, body);
        }
    }
}

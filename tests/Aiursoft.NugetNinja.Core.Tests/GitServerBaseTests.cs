using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.NugetNinja.GitServerBase.Models;
using Aiursoft.NugetNinja.GitServerBase.Models.Abstractions;
using Aiursoft.NugetNinja.GitServerBase.Models.Configuration;
using Aiursoft.NugetNinja.GitServerBase.Services;
using Aiursoft.NugetNinja.GitServerBase.Services.Providers;
using Aiursoft.NugetNinja.GitServerBase.Services.Providers.Gitea;
using Aiursoft.NugetNinja.GitServerBase.Services.Providers.GitHub;
using Aiursoft.NugetNinja.GitServerBase.Services.Providers.GitLab;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.NugetNinja.Core.Tests;

[TestClass]
public class GitServerBaseTests
{
    private const string Endpoint = "https://git.example.test";
    private const string Token = "test-pat-token";

    // ── GitLabService ──────────────────────────────────────────────

    [TestMethod]
    public void GitLabService_MetadataAndPushPath()
    {
        var service = CreateGitLab(new StubHandler((_, _, _) => Json(new { })));
        Assert.AreEqual("GitLab", service.GetName());
        Assert.IsTrue(service.SupportsTokenRotation);

        var server = new Server
        {
            PushEndPoint = "https://{0}@git.example.test",
            UserName = "bot",
            Token = "tok"
        };
        var repo = new Repository { Name = "my-repo" };
        Assert.AreEqual("https://bot:tok@git.example.test/bot/my-repo.git", service.GetPushPath(server, repo));
        Assert.AreEqual("https://bot:tok@git.example.test/bot/my-repo-42.git", service.GetPushPath(server, repo, "my-repo-42"));
    }

    [TestMethod]
    public async Task GitLabService_GetMyStars_PaginatesAndMapsFields()
    {
        var handler = new StubHandler((_, uri, _) =>
        {
            if (uri.EndsWith("page=1", StringComparison.Ordinal))
            {
                return Json(new[]
                {
                    new
                    {
                        id = 10,
                        path = "repo-a",
                        path_with_namespace = "org/repo-a",
                        archived = false,
                        default_branch = "main",
                        http_url_to_repo = "https://git.example.test/org/repo-a.git",
                        @namespace = new { full_path = "org" }
                    }
                });
            }

            return Json(Array.Empty<object>());
        });

        var service = CreateGitLab(handler);
        var repos = new List<Repository>();
        await foreach (var repo in service.GetMyStars(Endpoint, "bot", Token))
        {
            repos.Add(repo);
        }

        Assert.HasCount(1, repos);
        Assert.AreEqual(10, repos[0].Id);
        Assert.AreEqual("repo-a", repos[0].Name);
        Assert.AreEqual("org/repo-a", repos[0].FullName);
        Assert.AreEqual("org", repos[0].Owner?.Login);
        Assert.AreEqual("main", repos[0].DefaultBranch);
        Assert.AreEqual("https://git.example.test/org/repo-a.git", repos[0].CloneUrl);
        Assert.IsFalse(repos[0].Archived);
    }

    [TestMethod]
    public async Task GitLabService_GetMyStars_ThrowsOnNullNamespace()
    {
        var handler = new StubHandler((_, _, _) => Json(new[]
        {
            new
            {
                id = 11,
                path = "repo-b",
                path_with_namespace = "org/repo-b",
                archived = false,
                default_branch = "main",
                http_url_to_repo = "https://git.example.test/org/repo-b.git",
                @namespace = (object?)null
            }
        }));

        var service = CreateGitLab(handler);
        await Assert.ThrowsExactlyAsync<NullReferenceException>(async () =>
        {
            await foreach (var _ in service.GetMyStars(Endpoint, "bot", Token))
            {
            }
        });
    }

    [TestMethod]
    public async Task GitLabService_GetAssignedIssues_PaginatesAndMapsFields()
    {
        var handler = new StubHandler((_, uri, _) =>
        {
            if (uri.EndsWith("page=1", StringComparison.Ordinal))
            {
                return Json(new[]
                {
                    new
                    {
                        id = 100,
                        iid = 5,
                        project_id = 42,
                        title = "Fix bug",
                        description = "Details",
                        state = "opened",
                        web_url = "https://git.example.test/org/repo/-/issues/5",
                        author = new { username = "alice" }
                    }
                });
            }

            return Json(Array.Empty<object>());
        });

        var service = CreateGitLab(handler);
        var issues = new List<Issue>();
        await foreach (var issue in service.GetAssignedIssues(Endpoint, "bot", Token))
        {
            issues.Add(issue);
        }

        Assert.HasCount(1, issues);
        Assert.AreEqual(100, issues[0].Id);
        Assert.AreEqual(5, issues[0].Iid);
        Assert.AreEqual(42, issues[0].ProjectId);
        Assert.AreEqual("Fix bug", issues[0].Title);
        Assert.AreEqual("Details", issues[0].Description);
        Assert.AreEqual("opened", issues[0].State);
        Assert.AreEqual("https://git.example.test/org/repo/-/issues/5", issues[0].WebUrl);
        Assert.AreEqual("alice", issues[0].Author?.Login);
        Assert.AreEqual("Issue #5: Fix bug", issues[0].ToString());
    }

    [TestMethod]
    public async Task GitLabService_GetAssignedIssues_ThrowsOnNullAuthor()
    {
        var handler = new StubHandler((_, _, _) => Json(new[]
        {
            new { id = 1, iid = 1, project_id = 1, title = "t", author = (object?)null }
        }));

        var service = CreateGitLab(handler);
        await Assert.ThrowsExactlyAsync<NullReferenceException>(async () =>
        {
            await foreach (var _ in service.GetAssignedIssues(Endpoint, "bot", Token))
            {
            }
        });
    }

    [TestMethod]
    public async Task GitLabService_HasOpenPullRequestForIssue_DetectsTitleDescriptionAndNone()
    {
        var mrs = new object[]
        {
            new { title = "Closes #12", description = "work" },
            new { title = "Other", description = "Fixes #34" }
        };
        var service = CreateGitLab(new StubHandler((_, _, _) => Json(mrs)));

        Assert.IsTrue(await service.HasOpenPullRequestForIssue(Endpoint, 1, 12, Token));
        Assert.IsTrue(await service.HasOpenPullRequestForIssue(Endpoint, 1, 34, Token));
        Assert.IsFalse(await service.HasOpenPullRequestForIssue(Endpoint, 1, 99, Token));
    }

    [TestMethod]
    public async Task GitLabService_GetRepository_HandlesOrgRepoNumericIdAndErrors()
    {
        var handler = new StubHandler((_, uri, _) =>
        {
            if (uri.EndsWith("/projects/123", StringComparison.Ordinal))
            {
                return Json(new
                {
                    id = 123,
                    path = "demo",
                    path_with_namespace = "org/demo",
                    http_url_to_repo = "https://git.example.test/org/demo.git",
                    default_branch = "master",
                    archived = true,
                    @namespace = new { full_path = "org" }
                });
            }

            if (uri.EndsWith("/projects/org%2Fmissing-fields", StringComparison.Ordinal))
            {
                return Json(new { id = 1 });
            }

            if (uri.EndsWith("/projects/org%2Fnull-path", StringComparison.Ordinal))
            {
                return Json(new
                {
                    id = 2,
                    path = (string?)null,
                    path_with_namespace = "org/null-path",
                    http_url_to_repo = "https://git.example.test/org/null-path.git",
                    default_branch = "main",
                    @namespace = new { full_path = "org" }
                });
            }

            return Json(new
            {
                id = 3,
                path = "null-ns",
                path_with_namespace = "org/null-ns",
                http_url_to_repo = "https://git.example.test/org/null-ns.git",
                default_branch = "main",
                @namespace = (object?)null
            });
        });

        var service = CreateGitLab(handler);
        var repo = await service.GetRepository(Endpoint, "123", string.Empty, Token);
        Assert.AreEqual(123, repo.Id);
        Assert.AreEqual("demo", repo.Name);
        Assert.AreEqual("org", repo.Owner?.Login);
        Assert.IsTrue(repo.Archived);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            service.GetRepository(Endpoint, "org", "missing-fields", Token));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            service.GetRepository(Endpoint, "org", "null-path", Token));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            service.GetRepository(Endpoint, "org", "null-ns", Token));
    }

    [TestMethod]
    public async Task GitLabService_MergeRequestAndPipelineOperations()
    {
        var handler = new StubHandler((method, uri, _) =>
        {
            if (uri.Contains("/api/v4/merge_requests?state=opened", StringComparison.Ordinal))
            {
                return RawJson("""
                [
                  {
                    "id": 1,
                    "iid": 7,
                    "project_id": 42,
                    "source_project_id": 99,
                    "title": "Bump deps",
                    "source_branch": "bot/bump",
                    "has_conflicts": false,
                    "draft": false,
                    "work_in_progress": false
                  }
                ]
                """);
            }

            if (uri.EndsWith("/projects/42/merge_requests/7", StringComparison.Ordinal))
            {
                return RawJson("""
                {
                  "id": 1,
                  "iid": 7,
                  "project_id": 42,
                  "source_project_id": 99,
                  "title": "Bump deps",
                  "source_branch": "bot/bump",
                  "pipeline": { "id": 500, "status": "failed", "web_url": "https://git.example.test/p/500" },
                  "head_pipeline": { "id": 501, "status": "success", "web_url": "https://git.example.test/p/501" }
                }
                """);
            }

            if (method == HttpMethod.Put && uri.EndsWith("/projects/42/merge_requests/7/merge", StringComparison.Ordinal))
            {
                return Json(new { state = "merged" });
            }

            if (uri.EndsWith("/projects/42/pipelines/501/jobs", StringComparison.Ordinal))
            {
                return RawJson("""
                [
                  {
                    "id": 9001,
                    "name": "test",
                    "status": "success",
                    "stage": "validate",
                    "web_url": "https://git.example.test/j/9001",
                    "pipeline": { "id": 501 }
                  }
                ]
                """);
            }

            if (uri.EndsWith("/projects/42/pipelines/404/jobs", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not Found") };
            }

            if (uri.EndsWith("/projects/42/jobs?per_page=100", StringComparison.Ordinal))
            {
                return RawJson("""
                [
                  { "id": 1, "name": "match", "status": "failed", "pipeline": { "id": 404 } },
                  { "id": 2, "name": "other", "status": "success", "pipeline": { "id": 999 } }
                ]
                """);
            }

            if (uri.EndsWith("/projects/43/pipelines/404/jobs", StringComparison.Ordinal) ||
                uri.EndsWith("/projects/43/jobs?per_page=100", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not Found") };
            }

            if (uri.EndsWith("/projects/42/jobs/9001/trace", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("job log output") };
            }

            throw new AssertFailedException($"Unexpected request: {method} {uri}");
        });

        var service = CreateGitLab(handler);

        var openMrs = await service.GetOpenMergeRequests(Endpoint, "bot", Token);
        Assert.HasCount(1, openMrs);
        var mr = openMrs.Single();
        Assert.AreEqual(7, mr.IID);
        Assert.AreEqual(99, mr.SourceProjectId);
        Assert.AreEqual("bot/bump", mr.SourceBranch);
        Assert.IsFalse(mr.HasConflicts);
        Assert.IsFalse(mr.Draft);
        Assert.IsFalse(mr.WorkInProgress);

        var details = await service.GetMergeRequestDetails(Endpoint, "bot", Token, 42, 7);
        Assert.AreEqual(501, details.Pipeline?.Id);
        Assert.AreEqual("success", details.Pipeline?.Status);
        Assert.AreEqual("https://git.example.test/p/501", details.Pipeline?.WebUrl);
        Assert.AreEqual(500, details.MrPipeline?.Id);

        await service.MergeRequest(Endpoint, Token, 42, 7);

        var jobs = await service.GetPipelineJobs(Endpoint, Token, 42, 501);
        Assert.HasCount(1, jobs);
        Assert.AreEqual(9001, jobs.Single().Id);
        Assert.AreEqual("test", jobs.Single().Name);
        Assert.AreEqual("validate", jobs.Single().Stage);
        Assert.AreEqual(501, jobs.Single().PipelineId);

        var fallbackJobs = await service.GetPipelineJobs(Endpoint, Token, 42, 404);
        Assert.HasCount(1, fallbackJobs);
        Assert.AreEqual("match", fallbackJobs.Single().Name);

        var emptyJobs = await service.GetPipelineJobs(Endpoint, Token, 43, 404);
        Assert.IsEmpty(emptyJobs);

        var trace = await service.GetJobLog(Endpoint, Token, 42, 9001);
        Assert.AreEqual("job log output", trace);
    }

    [TestMethod]
    public async Task GitLabService_ForkRepo_GetPullRequests_And_RotateToken()
    {
        var handler = new StubHandler((method, uri, _) =>
        {
            if (method == HttpMethod.Post && uri.EndsWith("/projects/org%2Frepo/fork", StringComparison.Ordinal))
            {
                return Json(new { id = 50 });
            }

            if (method == HttpMethod.Get && uri.Contains("/projects/org%2Frepo/merge_requests?", StringComparison.Ordinal))
            {
                return Json(new[]
                {
                    new { author = new { username = "bot" }, state = "opened" }
                });
            }

            if (method == HttpMethod.Get && uri.Contains("/projects/org%2Fbad-pr/merge_requests?", StringComparison.Ordinal))
            {
                return Json(new[]
                {
                    new { author = (object?)null, state = "opened" }
                });
            }

            if (method == HttpMethod.Post && uri.Contains("/personal_access_tokens/self/rotate", StringComparison.Ordinal))
            {
                if (uri.StartsWith("https://ok.test", StringComparison.Ordinal))
                {
                    return Json(new { token = "glpat-new-rotated-token-12345" });
                }

                if (uri.StartsWith("https://empty.test", StringComparison.Ordinal))
                {
                    return Json(new { token = "" });
                }

                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Unauthorized") };
            }

            throw new AssertFailedException($"Unexpected request: {method} {uri}");
        });

        var service = CreateGitLab(handler);
        await service.ForkRepo(Endpoint, "org", "repo", Token);

        var prs = (await service.GetPullRequests(Endpoint, "org", "repo", "bot:branch", Token)).ToList();
        Assert.HasCount(1, prs);
        Assert.AreEqual("bot", prs[0].User?.Login);
        Assert.AreEqual("open", prs[0].State);

        await Assert.ThrowsExactlyAsync<NullReferenceException>(async () =>
        {
            var badPrs = (await service.GetPullRequests(Endpoint, "org", "bad-pr", "bot:branch", Token)).ToList();
            Assert.IsEmpty(badPrs);
        });

        var rotated = await service.RotateToken("https://ok.test", Token);
        Assert.AreEqual("glpat-new-rotated-token-12345", rotated);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            service.RotateToken("https://empty.test", Token));

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            service.RotateToken("https://fail.test", Token));
    }

    // ── GiteaService & GitHubService ───────────────────────────────

    [TestMethod]
    public async Task GiteaService_FullCoverage()
    {
        var handler = new StubHandler((method, uri, _) =>
        {
            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v1/repos/org/exists")
            {
                return Json(new { id = 1, name = "exists", full_name = "org/exists", default_branch = "main" });
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v1/repos/org/missing")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v1/repos/org/null-repo")
            {
                return RawJson("null");
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v1/users/bot/starred?page=1")
            {
                return Json(new[] { new { id = 2, name = "starred", full_name = "org/starred" } });
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v1/users/bot/starred?page=2")
            {
                return Json(Array.Empty<object>());
            }

            if (method == HttpMethod.Post && uri == $"{Endpoint}/api/v1/repos/org/exists/forks")
            {
                return Json(new { });
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/api/v1/repos/org/exists/pulls?head=bot:main")
            {
                return Json(new[] { new { state = "open", user = new { login = "bot" } } });
            }

            if (method == HttpMethod.Post && uri == $"{Endpoint}/api/v1/repos/org/exists/pulls")
            {
                return Json(new { });
            }

            throw new AssertFailedException($"Unexpected request: {method} {uri}");
        });

        var wrapper = new HttpWrapper(NullLogger<HttpWrapper>.Instance, new HttpClient(handler));
        var gitea = new GiteaService(wrapper, NullLogger<GiteaService>.Instance);
        IVersionControlService vcs = gitea;

        Assert.AreEqual("Gitea", gitea.GetName());
        Assert.IsFalse(gitea.SupportsTokenRotation);
        Assert.IsTrue(await gitea.RepoExists(Endpoint, "org", "exists", Token));
        Assert.IsFalse(await gitea.RepoExists(Endpoint, "org", "missing", Token));

        var repo = await gitea.GetRepository(Endpoint, "org", "exists", Token);
        Assert.AreEqual("org/exists", repo.FullName);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            gitea.GetRepository(Endpoint, "org", "null-repo", Token));

        var stars = new List<Repository>();
        await foreach (var s in gitea.GetMyStars(Endpoint, "bot", Token))
        {
            stars.Add(s);
        }
        Assert.HasCount(1, stars);

        await gitea.ForkRepo(Endpoint, "org", "exists", Token);
        var prs = (await gitea.GetPullRequests(Endpoint, "org", "exists", "bot:main", Token)).ToList();
        Assert.HasCount(1, prs);
        await gitea.CreatePullRequest(Endpoint, "org", "exists", "bot:main", "main", "title", "body", Token);
        await vcs.CreatePullRequest(Endpoint, "org", "exists", "bot:main", "main", "title", "body", Token, "custom");

        Assert.IsFalse(await gitea.HasOpenPullRequestForIssue(Endpoint, 1, 2, Token));
        Assert.AreEqual(Token, await gitea.RotateToken(Endpoint, Token));

        var server = new Server { PushEndPoint = "https://{0}@gitea.test", UserName = "bot", Token = "t" };
        Assert.AreEqual("https://bot:t@gitea.test/bot/exists.git", gitea.GetPushPath(server, repo));
        Assert.AreEqual("https://bot:t@gitea.test/bot/exists.git", vcs.GetPushPath(server, repo, "ignored"));

        // Default IVersionControlService methods
        var upstream = new Repository { Name = "exists", Owner = new User { Login = "org" } };
        Assert.AreEqual("exists", await vcs.FindForkPath(Endpoint, "org", upstream, Token));
        Assert.IsNull(await vcs.FindForkPath(Endpoint, "org", new Repository { Name = "missing" }, Token));
        Assert.AreEqual("exists", await vcs.ForkRepoForUpstream(Endpoint, "bot", upstream, Token));
        Assert.IsTrue(await vcs.IsForkReady(Endpoint, "org", "exists", upstream, Token));

        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => gitea.GetOpenMergeRequests(Endpoint, "bot", Token));
        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => gitea.GetMergeRequestDetails(Endpoint, "bot", Token, 1, 1));
        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => gitea.MergeRequest(Endpoint, Token, 1, 1));
        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => gitea.GetPipelineJobs(Endpoint, Token, 1, 1));
        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => gitea.GetJobLog(Endpoint, Token, 1, 1));
        Assert.ThrowsExactly<NotImplementedException>(() => gitea.GetAssignedIssues(Endpoint, "bot", Token));
    }

    [TestMethod]
    public async Task GitHubService_FullCoverage()
    {
        var handler = new StubHandler((method, uri, _) =>
        {
            if (method == HttpMethod.Get && uri == $"{Endpoint}/repos/org/exists")
            {
                return Json(new { id = 1, name = "exists", full_name = "org/exists", default_branch = "main" });
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/repos/org/missing")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/users/bot/starred?page=1")
            {
                return Json(new[] { new { id = 2, name = "starred", full_name = "org/starred" } });
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/users/bot/starred?page=2")
            {
                return Json(Array.Empty<object>());
            }

            if (method == HttpMethod.Post && uri == $"{Endpoint}/repos/org/exists/forks")
            {
                return Json(new { });
            }

            if (method == HttpMethod.Get && uri == $"{Endpoint}/repos/org/exists/pulls?head=bot:main")
            {
                return Json(new[] { new { state = "open", user = new { login = "bot" } } });
            }

            if (method == HttpMethod.Post && uri == $"{Endpoint}/repos/org/exists/pulls")
            {
                return Json(new { });
            }

            throw new AssertFailedException($"Unexpected request: {method} {uri}");
        });

        var wrapper = new HttpWrapper(NullLogger<HttpWrapper>.Instance, new HttpClient(handler));
        var github = new GitHubService(wrapper, NullLogger<GitHubService>.Instance);

        Assert.AreEqual("GitHub", github.GetName());
        Assert.IsFalse(github.SupportsTokenRotation);
        Assert.IsTrue(await github.RepoExists(Endpoint, "org", "exists", Token));
        Assert.IsFalse(await github.RepoExists(Endpoint, "org", "missing", Token));

        var repo = await github.GetRepository(Endpoint, "org", "exists", Token);
        Assert.AreEqual("org/exists", repo.FullName);

        var stars = new List<Repository>();
        await foreach (var s in github.GetMyStars(Endpoint, "bot", Token))
        {
            stars.Add(s);
        }
        Assert.HasCount(1, stars);

        await github.ForkRepo(Endpoint, "org", "exists", Token);
        var prs = (await github.GetPullRequests(Endpoint, "org", "exists", "bot:main", Token)).ToList();
        Assert.HasCount(1, prs);
        await github.CreatePullRequest(Endpoint, "org", "exists", "bot:main", "main", "title", "body", Token);
        Assert.IsFalse(await github.HasOpenPullRequestForIssue(Endpoint, 1, 2, Token));
        Assert.AreEqual(Token, await github.RotateToken(Endpoint, Token));

        var server = new Server { PushEndPoint = "https://{0}@github.com", UserName = "bot", Token = "t" };
        Assert.AreEqual("https://bot:t@github.com/bot/exists.git", github.GetPushPath(server, repo));

        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => github.GetOpenMergeRequests(Endpoint, "bot", Token));
        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => github.GetMergeRequestDetails(Endpoint, "bot", Token, 1, 1));
        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => github.MergeRequest(Endpoint, Token, 1, 1));
        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => github.GetPipelineJobs(Endpoint, Token, 1, 1));
        await Assert.ThrowsExactlyAsync<NotImplementedException>(() => github.GetJobLog(Endpoint, Token, 1, 1));
        Assert.ThrowsExactly<NotImplementedException>(() => github.GetAssignedIssues(Endpoint, "bot", Token));
    }

    // ── TokenStoreService & TokenManagementService ─────────────────

    [TestMethod]
    public async Task TokenStoreService_ReadsSavesAndHandlesCorruptFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ninja-token-store-" + Guid.NewGuid());
        try
        {
            var store = new TokenStoreService(NullLogger<TokenStoreService>.Instance, dir);
            Assert.IsNull(await store.ReadTokensAsync());

            await store.SaveTokensAsync(new GitLabTokens
            {
                ContributeToken = "contrib-1",
                MergeToken = "merge-1"
            });

            var loaded = await store.ReadTokensAsync();
            Assert.IsNotNull(loaded);
            Assert.AreEqual("contrib-1", loaded.ContributeToken);
            Assert.AreEqual("merge-1", loaded.MergeToken);

            // Corrupt JSON returns null instead of throwing
            await File.WriteAllTextAsync(Path.Combine(dir, "gitlab_tokens.ini"), "{not valid json");
            Assert.IsNull(await store.ReadTokensAsync());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task TokenManagementService_HandlesRotationDiskPriorityAndErrors()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ninja-token-mgmt-" + Guid.NewGuid());
        try
        {
            var store = new TokenStoreService(NullLogger<TokenStoreService>.Instance, dir);
            var rotateCount = 0;
            var handler = new StubHandler((_, _, _) =>
            {
                rotateCount++;
                return Json(new { token = $"rotated-{rotateCount}" });
            });
            var wrapper = new HttpWrapper(NullLogger<HttpWrapper>.Instance, new HttpClient(handler));
            var services = new IVersionControlService[]
            {
                new GitLabService(wrapper, NullLogger<GitLabService>.Instance),
                new GitHubService(wrapper, NullLogger<GitHubService>.Instance)
            };
            var manager = new TokenManagementService(services, store, NullLogger<TokenManagementService>.Instance);

            // Unknown provider
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                manager.GetCurrentTokenAsync("Unknown", Endpoint, "init", true));

            // Missing token
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                manager.GetCurrentTokenAsync("GitHub", Endpoint, "", true));

            // Non-rotating provider returns initial token
            var ghToken = await manager.GetCurrentTokenAsync("GitHub", Endpoint, "gh-init", true);
            Assert.AreEqual("gh-init", ghToken);

            // Rotating provider (PrBot) rotates and saves ContributeToken
            var rotatedContrib = await manager.GetCurrentTokenAsync("GitLab", Endpoint, "gl-init", true);
            Assert.AreEqual("rotated-1", rotatedContrib);

            // Rotating provider (MergeBot) rotates and saves MergeToken
            var rotatedMerge = await manager.GetCurrentTokenAsync("GitLab", Endpoint, "gl-merge-init", false);
            Assert.AreEqual("rotated-2", rotatedMerge);

            var saved = await store.ReadTokensAsync();
            Assert.AreEqual("rotated-1", saved?.ContributeToken);
            Assert.AreEqual("rotated-2", saved?.MergeToken);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    // ── Models ─────────────────────────────────────────────────────

    [TestMethod]
    public void GitServerBase_Models_ValidationAndHelpers()
    {
        var validServer = new Server
        {
            Provider = "GitLab",
            EndPoint = Endpoint,
            UserName = "bot",
            Token = "tok",
            DisplayName = "Bot",
            UserEmail = "bot@example.test",
            ContributionBranch = "bot/branch",
            HttpTokenEnvironmentVariable = "ENV_VAR",
            OnlyUpdate = true,
            IsPrBot = false
        };
        validServer.Validate();
        Assert.AreEqual("Bot", validServer.DisplayName);
        Assert.AreEqual("bot@example.test", validServer.UserEmail);
        Assert.AreEqual("bot/branch", validServer.ContributionBranch);
        Assert.AreEqual("ENV_VAR", validServer.HttpTokenEnvironmentVariable);
        Assert.IsTrue(validServer.OnlyUpdate);
        Assert.IsFalse(validServer.IsPrBot);

        Assert.ThrowsExactly<InvalidOperationException>(() => new Server().Validate());
        Assert.ThrowsExactly<InvalidOperationException>(() => new Server { Provider = "GitLab" }.Validate());
        Assert.ThrowsExactly<InvalidOperationException>(() => new Server { Provider = "GitLab", EndPoint = Endpoint }.Validate());
        Assert.ThrowsExactly<InvalidOperationException>(() => new Server { Provider = "GitLab", EndPoint = Endpoint, UserName = "u" }.Validate());

        var validMerge = new MergeServer
        {
            Provider = "GitLab",
            EndPoint = Endpoint,
            UserName = "bot",
            Token = "tok",
            IsPrBot = false
        };
        validMerge.Validate();
        Assert.IsFalse(validMerge.IsPrBot);

        Assert.ThrowsExactly<InvalidOperationException>(() => new MergeServer().Validate());
        Assert.ThrowsExactly<InvalidOperationException>(() => new MergeServer { Provider = "GitLab" }.Validate());
        Assert.ThrowsExactly<InvalidOperationException>(() => new MergeServer { Provider = "GitLab", EndPoint = Endpoint }.Validate());
        Assert.ThrowsExactly<InvalidOperationException>(() => new MergeServer { Provider = "GitLab", EndPoint = Endpoint, UserName = "u" }.Validate());

        Assert.ThrowsExactly<NullReferenceException>(() => new Repository().ToString());
        Assert.AreEqual("org/repo", new Repository { FullName = "org/repo" }.ToString());

        var jobWithoutPipeline = new PipelineJob { Id = 1, WebUrl = "https://example.test/j/1" };
        Assert.AreEqual(0, jobWithoutPipeline.PipelineId);
        Assert.AreEqual("https://example.test/j/1", jobWithoutPipeline.WebUrl);

        var mrOnlyPipeline = new DetailedMergeRequest
        {
            MrPipeline = new PipelineResult { Id = 77, Status = "running" }
        };
        Assert.AreEqual(77, mrOnlyPipeline.Pipeline?.Id);
    }

    private static GitLabService CreateGitLab(StubHandler handler)
    {
        var wrapper = new HttpWrapper(NullLogger<HttpWrapper>.Instance, new HttpClient(handler));
        return new GitLabService(wrapper, NullLogger<GitLabService>.Instance);
    }

    private static HttpResponseMessage Json(object payload)
        => RawJson(JsonSerializer.Serialize(payload));

    private static HttpResponseMessage RawJson(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler(Func<HttpMethod, string, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request.Method, request.RequestUri!.AbsoluteUri, body);
        }
    }
}

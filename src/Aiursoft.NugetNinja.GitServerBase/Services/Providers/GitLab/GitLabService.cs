using System.Globalization;
using System.Text.Json.Serialization;
using Aiursoft.NugetNinja.GitServerBase.Models;
using Aiursoft.NugetNinja.GitServerBase.Models.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Aiursoft.NugetNinja.GitServerBase.Services.Providers.GitLab;

public class GitLabService(HttpWrapper httpClient, ILogger<GitLabService> logger) : IVersionControlService
{
    public string GetName() => "GitLab";

    public bool SupportsTokenRotation => true;

    public async Task<bool> RepoExists(string endPoint, string orgName, string repoName, string patToken)
    {
        logger.LogInformation("Checking if repository exists in GitLab: {OrgName}/{RepoName}...", orgName, repoName);
        try
        {
            var endpoint = $"{endPoint}/api/v4/projects/{EncodeProjectPath(orgName, repoName)}";
            await httpClient.SendHttp(endpoint, HttpMethod.Get, patToken);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> FindForkPath(string endPoint, string userName, Repository upstreamRepo, string patToken)
    {
        var defaultPath = upstreamRepo.Name!;
        logger.LogInformation("Checking if a fork of {Upstream} exists under {UserName} in GitLab...", upstreamRepo, userName);
        var defaultCandidate = await TryGetProject(endPoint, userName, defaultPath, patToken);
        if (defaultCandidate is not null && IsForkOfUpstream(defaultCandidate, upstreamRepo))
        {
            return string.IsNullOrWhiteSpace(defaultCandidate.Path) ? defaultPath : defaultCandidate.Path;
        }

        if (defaultCandidate is not null)
        {
            logger.LogWarning(
                "Repository {UserName}/{RepoName} in GitLab is not a fork of {Upstream} (id={UpstreamId}; actual upstream id={ActualUpstreamId}, path={ActualUpstreamPath}). Searching owned forks instead.",
                userName,
                defaultPath,
                upstreamRepo,
                upstreamRepo.Id,
                defaultCandidate.ForkedFromProject?.Id,
                defaultCandidate.ForkedFromProject?.PathWithNameSpace);
        }

        var projectRef = GetProjectReference(upstreamRepo);
        var forksEndpoint = $"{endPoint}/api/v4/projects/{projectRef}/forks?owned=true&per_page=100";
        var forks = await httpClient.SendHttpAndGetJson<List<GitLabProject>>(forksEndpoint, HttpMethod.Get, patToken);
        var matched = forks.FirstOrDefault(fork =>
            !string.IsNullOrWhiteSpace(fork.Path) &&
            string.Equals(fork.Namespace?.FullPath, userName, StringComparison.OrdinalIgnoreCase));
        return matched?.Path;
    }

    public async Task<string> ForkRepoForUpstream(string endPoint, string userName, Repository upstreamRepo, string patToken)
    {
        var projectRef = GetProjectReference(upstreamRepo);
        var endpoint = $"{endPoint}/api/v4/projects/{projectRef}/fork";
        var defaultPath = upstreamRepo.Name!;
        var defaultOccupied = await RepoExists(endPoint, userName, defaultPath, patToken);

        string fallbackPath;
        object? body;
        if (!defaultOccupied)
        {
            logger.LogInformation("Forking repository in GitLab: {Upstream}...", upstreamRepo);
            fallbackPath = defaultPath;
            body = null;
        }
        else
        {
            fallbackPath = BuildDisambiguatedForkPath(upstreamRepo);
            logger.LogWarning(
                "Default fork path {UserName}/{DefaultPath} is already occupied by another project; forking {Upstream} to path {ForkPath}.",
                userName,
                defaultPath,
                upstreamRepo,
                fallbackPath);
            body = new
            {
                path = fallbackPath,
                name = fallbackPath
            };
        }

        var responseJson = await httpClient.SendHttp(endpoint, HttpMethod.Post, patToken, body);
        var created = TryDeserializeProject(responseJson);
        return string.IsNullOrWhiteSpace(created?.Path) ? fallbackPath : created.Path;
    }

    public async Task<bool> IsForkReady(string endPoint, string userName, string forkPath, Repository upstreamRepo, string patToken)
    {
        var fork = await TryGetProject(endPoint, userName, forkPath, patToken);
        if (fork is null || !IsForkOfUpstream(fork, upstreamRepo))
        {
            return false;
        }

        return !string.Equals(fork.ImportStatus, "scheduled", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(fork.ImportStatus, "started", StringComparison.OrdinalIgnoreCase);
    }

    public async IAsyncEnumerable<Repository> GetMyStars(string endPoint, string userName, string patToken)
    {
        logger.LogInformation("Listing all starred repositories for user: {UserName} in GitLab...", userName);
        for (var i = 1; ; i++)
        {
            var endpoint = $"{endPoint}/api/v4/users/{userName}/starred_projects?per_page=100&page={i}";
            var currentPageItems = await httpClient.SendHttpAndGetJson<List<GitLabProject>>(endpoint, HttpMethod.Get, patToken);
            if (!currentPageItems.Any()) yield break;

            foreach (var repo in currentPageItems) yield return new Repository
            {
                Id = repo.Id,
                Name = repo.Path,
                FullName = repo.PathWithNameSpace,
                Archived = repo.Archived,
                DefaultBranch = repo.DefaultBranch,
                CloneUrl = repo.HttpUrlToRepo,
                Owner = new User
                {
                    Login = repo.Namespace?.FullPath ?? throw new NullReferenceException("Got a GitLab repo with null namespace!")
                }
            };
        }
    }

    public async IAsyncEnumerable<Issue> GetAssignedIssues(string endPoint, string userName, string patToken)
    {
        logger.LogInformation("Listing all issues assigned to user: {UserName} in GitLab...", userName);
        for (var i = 1; ; i++)
        {
            var endpoint = $"{endPoint}/api/v4/issues?assignee_username={userName}&scope=all&state=opened&per_page=100&page={i}";
            var currentPageItems = await httpClient.SendHttpAndGetJson<List<GitLabIssue>>(endpoint, HttpMethod.Get, patToken);
            if (!currentPageItems.Any()) yield break;

            foreach (var issue in currentPageItems)
            {
                yield return new Issue
                {
                    Id = issue.Id,
                    Iid = issue.Iid,
                    ProjectId = issue.ProjectId,
                    Title = issue.Title,
                    Description = issue.Description,
                    State = issue.State,
                    WebUrl = issue.WebUrl,
                    Author = new User
                    {
                        Login = issue.Author?.UserName ?? throw new NullReferenceException("Issue author is null!")
                    }
                };
            }
        }
    }

    public async Task<bool> HasOpenPullRequestForIssue(string endPoint, int projectId, int issueId, string patToken)
    {
        logger.LogInformation("Checking if issue #{IssueId} has open merge requests...", issueId);

        // Query merge requests for this project that are linked to this issue
        var endpoint = $"{endPoint}/api/v4/projects/{projectId}/merge_requests?state=opened&per_page=100";
        var mrs = await httpClient.SendHttpAndGetJson<List<GitLabPullRequest>>(endpoint, HttpMethod.Get, patToken);

        // Check if any MR references this issue in title or description
        foreach (var mr in mrs)
        {
            if (mr.Title?.Contains($"#{issueId}") == true || mr.Description?.Contains($"#{issueId}") == true)
            {
                logger.LogInformation("Found open MR referencing issue #{IssueId}", issueId);
                return true;
            }
        }

        return false;
    }

    public async Task<Repository> GetRepository(string endPoint, string org, string repo, string patToken)
    {
        logger.LogInformation("Getting repository details for {Org}/{Repo} in GitLab...", org, repo);

        var project = await GetProject(endPoint, org, repo, patToken);

        if (project.HttpUrlToRepo == null || project.DefaultBranch == null || project.PathWithNameSpace == null)
        {
            throw new InvalidOperationException($"Could not get complete project details for {org}/{repo}");
        }

        return new Repository
        {
            Id = project.Id,
            Name = project.Path ?? throw new InvalidOperationException($"Project path is null for {org}/{repo}"),
            FullName = project.PathWithNameSpace,
            DefaultBranch = project.DefaultBranch,
            CloneUrl = project.HttpUrlToRepo,
            Archived = project.Archived,
            Owner = new User
            {
                Login = project.Namespace?.FullPath ?? throw new InvalidOperationException($"Project namespace is null for {org}/{repo}")
            }
        };
    }


    public async Task<IReadOnlyCollection<MergeRequestSearchResult>> GetOpenMergeRequests(string endPoint, string userName, string patToken)
    {
        logger.LogTrace("Listing all open merge requests for user: {UserName} in GitLab...", userName);
        var endpoint = $"{endPoint}/api/v4/merge_requests?state=opened&author_username={userName}&scope=all&per_page=100";
        var json = await httpClient.SendHttp(endpoint, HttpMethod.Get, patToken);
        var mergeRequests = JsonConvert.DeserializeObject<List<MergeRequestSearchResult>>(json);
        return mergeRequests!;
    }

    public async Task<DetailedMergeRequest> GetMergeRequestDetails(string endPoint, string userName, string patToken, int projectId, int mergeRequestId)
    {
        logger.LogTrace("Getting details for merge request {MergeRequestId} in GitLab...", mergeRequestId);
        var endpoint = $"{endPoint}/api/v4/projects/{projectId}/merge_requests/{mergeRequestId}";
        var json = await httpClient.SendHttp(endpoint, HttpMethod.Get, patToken);
        var mergeRequest = JsonConvert.DeserializeObject<DetailedMergeRequest>(json);
        return mergeRequest!;
    }

    public async Task MergeRequest(string endPoint, string patToken, int projectId, int mergeRequestId)
    {
        logger.LogInformation("Merging merge request {MergeRequestId} in GitLab...", mergeRequestId);
        var endpoint = $"{endPoint}/api/v4/projects/{projectId}/merge_requests/{mergeRequestId}/merge";
        await httpClient.SendHttp(endpoint, HttpMethod.Put, patToken);
    }

    public async Task<IReadOnlyCollection<PipelineJob>> GetPipelineJobs(string endPoint, string patToken, int projectId, int pipelineId)
    {
        logger.LogTrace("Getting jobs for pipeline {PipelineId} in project {ProjectId}...", pipelineId, projectId);
        try
        {
            // First try the direct jobs endpoint
            var endpoint = $"{endPoint}/api/v4/projects/{projectId}/pipelines/{pipelineId}/jobs";
            logger.LogTrace("Trying endpoint: {Endpoint}", endpoint);
            var json = await httpClient.SendHttp(endpoint, HttpMethod.Get, patToken);
            var jobs = JsonConvert.DeserializeObject<List<PipelineJob>>(json);
            return jobs ?? new List<PipelineJob>();
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("404"))
        {
            logger.LogWarning("Pipeline {PipelineId} jobs endpoint returned 404 in project {ProjectId}.", pipelineId, projectId);

            // Alternative: Try getting all jobs from the project and filter by pipeline
            try
            {
                logger.LogInformation("Trying alternative approach: fetching all project jobs and filtering...");
                var projectJobsEndpoint = $"{endPoint}/api/v4/projects/{projectId}/jobs?per_page=100";
                var allJobsJson = await httpClient.SendHttp(projectJobsEndpoint, HttpMethod.Get, patToken);
                var allJobs = JsonConvert.DeserializeObject<List<PipelineJob>>(allJobsJson) ?? new List<PipelineJob>();

                // Filter by pipeline ID
                var pipelineJobs = allJobs.Where(j => j.PipelineId == pipelineId).ToList();
                logger.LogInformation("Found {Count} jobs for pipeline {PipelineId} using alternative method", pipelineJobs.Count, pipelineId);
                return pipelineJobs;
            }
            catch (Exception alternativeEx)
            {
                logger.LogError(alternativeEx, "Alternative method also failed for pipeline {PipelineId}", pipelineId);
                return new List<PipelineJob>();
            }
        }
    }

    public async Task<string> GetJobLog(string endPoint, string patToken, int projectId, int jobId)
    {
        logger.LogTrace("Getting log for job {JobId} in GitLab...", jobId);
        var endpoint = $"{endPoint}/api/v4/projects/{projectId}/jobs/{jobId}/trace";
        var log = await httpClient.SendHttp(endpoint, HttpMethod.Get, patToken);
        return log;
    }

    public async Task ForkRepo(string endPoint, string org, string repo, string patToken)
    {
        logger.LogInformation("Forking repository in GitLab: {Org}/{Repo}...", org, repo);
        var endpoint = $"{endPoint}/api/v4/projects/{EncodeProjectPath(org, repo)}/fork";
        await httpClient.SendHttp(endpoint, HttpMethod.Post, patToken);
    }

    public async Task<IEnumerable<PullRequest>> GetPullRequests(string endPoint, string org, string repo, string head, string patToken)
    {
        logger.LogInformation("Getting pull requests in GitLab: {Org}/{Repo}...", org, repo);
        var endpoint = $"{endPoint}/api/v4/projects/{EncodeProjectPath(org, repo)}/merge_requests?state=opened&source_branch={head.Split(':').Last()}";
        var gitlabPrs = await httpClient.SendHttpAndGetJson<List<GitLabPullRequest>>(endpoint, HttpMethod.Get, patToken);
        return gitlabPrs.Select(p => new PullRequest
        {
            User = new User
            {
                Login = p.Author?.UserName ?? throw new NullReferenceException("A pull request's author is null!")
            },
            State = p.State?.Replace("opened", "open")
        });
    }

    public Task CreatePullRequest(string endPoint, string org, string repo, string head, string @base, string title, string body, string patToken)
        => CreatePullRequest(endPoint, org, repo, head, @base, title, body, patToken, null);

    public async Task CreatePullRequest(string endPoint, string org, string repo, string head, string @base, string title, string body, string patToken, string? sourceRepoPath)
    {
        var myName = head.Split(':').First();
        var myBranch = head.Split(":").Last();
        var sourceRepo = string.IsNullOrWhiteSpace(sourceRepoPath) ? repo : sourceRepoPath;
        var project = await GetProject(endPoint, org, repo, patToken);
        logger.LogInformation("Creating a new pull request in GitLab: {Org}/{Repo} (from {SourceNamespace}/{SourceRepo})...", org, repo, myName, sourceRepo);
        var endpoint = $"{endPoint}/api/v4/projects/{EncodeProjectPath(myName, sourceRepo)}/merge_requests";
        await httpClient.SendHttp(endpoint, HttpMethod.Post, patToken, new
        {
            title,
            description = body,
            source_branch = myBranch,
            target_branch = @base,
            target_project_id = project.Id
        });
    }

    public async Task<string> RotateToken(string endPoint, string oldToken)
    {
        var expiresAt = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        logger.LogInformation("Attempting to rotate GitLab token for endpoint: {EndPoint}. New expiration: {ExpiresAt}", endPoint, expiresAt);

        // GitLab supports passing expires_at as a query parameter for the rotate endpoint.
        var rotateEndpoint = $"{endPoint}/api/v4/personal_access_tokens/self/rotate?expires_at={expiresAt}";
        try
        {
            var jsonResponse = await httpClient.SendHttp(rotateEndpoint, HttpMethod.Post, oldToken);
            var rotationResponse = System.Text.Json.JsonSerializer.Deserialize<GitLabRotateTokenResponse>(jsonResponse);

            if (string.IsNullOrEmpty(rotationResponse?.Token))
            {
                throw new InvalidOperationException("GitLab token rotation response did not contain a new token.");
            }

            logger.LogInformation("Successfully rotated GitLab token. New token (partial): {NewToken}...", rotationResponse.Token.Substring(0, Math.Min(rotationResponse.Token.Length, 10)));
            return rotationResponse.Token;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Failed to rotate GitLab token. Status code: {StatusCode}", ex.StatusCode);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred during GitLab token rotation.");
            throw;
        }
    }

    private async Task<GitLabProject> GetProject(string endpoint, string org, string repo, string patToken)
    {
        // GitLab API supports both:
        // - /api/v4/projects/{id} for numeric project IDs
        // - /api/v4/projects/{org}%2F{repo} for org/repo paths
        string projectIdentifier;
        if (string.IsNullOrEmpty(repo) && int.TryParse(org, out _))
        {
            // Using numeric project ID directly
            projectIdentifier = org;
        }
        else
        {
            // Using org/repo path format
            projectIdentifier = EncodeProjectPath(org, repo);
        }

        return await httpClient.SendHttpAndGetJson<GitLabProject>($"{endpoint}/api/v4/projects/{projectIdentifier}", HttpMethod.Get, patToken);
    }

    private async Task<GitLabProject?> TryGetProject(string endpoint, string org, string repo, string patToken)
    {
        try
        {
            return await GetProject(endpoint, org, repo, patToken);
        }
        catch
        {
            return null;
        }
    }

    private static string EncodeProjectPath(string org, string repo)
        => Uri.EscapeDataString($"{org}/{repo}");

    private static string GetProjectReference(Repository repo)
        => repo.Id > 0
            ? repo.Id.ToString(CultureInfo.InvariantCulture)
            : EncodeProjectPath(repo.Owner!.Login!, repo.Name!);

    private static string BuildDisambiguatedForkPath(Repository upstreamRepo)
        => upstreamRepo.Id > 0
            ? $"{upstreamRepo.Name}-{upstreamRepo.Id.ToString(CultureInfo.InvariantCulture)}"
            : $"{upstreamRepo.Owner!.Login!.Replace('/', '-')}-{upstreamRepo.Name}";

    private static bool IsForkOfUpstream(GitLabProject candidate, Repository upstreamRepo)
    {
        if (candidate.ForkedFromProject is null)
        {
            return false;
        }

        if (upstreamRepo.Id > 0 && candidate.ForkedFromProject.Id > 0)
        {
            return candidate.ForkedFromProject.Id == upstreamRepo.Id;
        }

        var expectedFullName = !string.IsNullOrWhiteSpace(upstreamRepo.FullName)
            ? upstreamRepo.FullName
            : $"{upstreamRepo.Owner?.Login}/{upstreamRepo.Name}";
        return string.Equals(candidate.ForkedFromProject.PathWithNameSpace, expectedFullName, StringComparison.OrdinalIgnoreCase);
    }

    private static GitLabProject? TryDeserializeProject(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<GitLabProject>(json);
        }
        catch
        {
            return null;
        }
    }

    public string GetPushPath(Server connectionConfiguration, Repository repo)
        => GetPushPath(connectionConfiguration, repo, null);

    public string GetPushPath(Server connectionConfiguration, Repository repo, string? forkRepoPath)
    {
        var targetRepoName = string.IsNullOrWhiteSpace(forkRepoPath) ? repo.Name : forkRepoPath;
        var pushPath = string.Format(connectionConfiguration.PushEndPoint,
                           $"{connectionConfiguration.UserName}:{connectionConfiguration.Token}")
                       + $"/{connectionConfiguration.UserName}/{targetRepoName}.git";
        return pushPath;
    }
}

public class GitLabRotateTokenResponse
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }
}

public class GitLabNamespace
{
    [JsonPropertyName("full_path")]
    public string? FullPath { get; set; }
}

public class GitLabForkedFromProject
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("path_with_namespace")]
    public string? PathWithNameSpace { get; set; }
}

public class GitLabProject
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("path_with_namespace")]
    public string? PathWithNameSpace { get; set; }

    [JsonPropertyName("http_url_to_repo")]
    public string? HttpUrlToRepo { get; set; }

    [JsonPropertyName("default_branch")]
    public string? DefaultBranch { get; set; }

    [JsonPropertyName("namespace")]
    public GitLabNamespace? Namespace { get; set; }

    [JsonPropertyName("archived")]
    public bool Archived { get; set; }

    [JsonPropertyName("forked_from_project")]
    public GitLabForkedFromProject? ForkedFromProject { get; set; }

    [JsonPropertyName("import_status")]
    public string? ImportStatus { get; set; }
}

public class GitLabPullRequest
{
    [JsonPropertyName("author")]
    public GitLabUser? Author { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}

public class GitLabUser
{
    [JsonPropertyName("username")]
    public string? UserName { get; set; }
}
public class GitLabIssue
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("iid")]
    public int Iid { get; set; }

    [JsonPropertyName("project_id")]
    public int ProjectId { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("web_url")]
    public string? WebUrl { get; set; }

    [JsonPropertyName("author")]
    public GitLabUser? Author { get; set; }
}

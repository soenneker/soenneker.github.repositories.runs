using Microsoft.Extensions.Logging;
using Microsoft.Kiota.Abstractions;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.GitHub.ClientUtil.Abstract;
using Soenneker.GitHub.OpenApiClient;
using Soenneker.GitHub.OpenApiClient.Repos.Item.Item.Commits.Item;
using Soenneker.GitHub.OpenApiClient.Repos.Item.Item.Commits.Item.CheckRuns;
using Soenneker.GitHub.OpenApiClient.Models;
using Soenneker.GitHub.Repositories.Abstract;
using Soenneker.GitHub.Repositories.Runs.Abstract;
using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Repository = Soenneker.GitHub.OpenApiClient.Models.Repository;

namespace Soenneker.GitHub.Repositories.Runs;

/// <inheritdoc cref="IGitHubRepositoriesRunsUtil" />
public sealed class GitHubRepositoriesRunsUtil : IGitHubRepositoriesRunsUtil
{
    private readonly ILogger<GitHubRepositoriesRunsUtil> _logger;
    private readonly IGitHubOpenApiClientUtil _gitHubOpenApiClientUtil;
    private readonly IGitHubRepositoriesUtil _gitHubRepositoriesUtil;

    private static readonly HashSet<string> _badWorkflowRunConclusions = new(StringComparer.OrdinalIgnoreCase)
    {
        "failure",
        "timed_out",
        "cancelled",
        "action_required"
    };

    public GitHubRepositoriesRunsUtil(ILogger<GitHubRepositoriesRunsUtil> logger, IGitHubOpenApiClientUtil gitHubOpenApiClientUtil,
        IGitHubRepositoriesUtil gitHubRepositoriesUtil)
    {
        _logger = logger;
        _gitHubOpenApiClientUtil = gitHubOpenApiClientUtil;
        _gitHubRepositoriesUtil = gitHubRepositoriesUtil;
    }

    public ValueTask<bool> HasFailedRun(Repository repo, PullRequest pr, CancellationToken cancellationToken = default)
    {
        string? owner = repo.Owner?.Login;
        string? name = repo.Name;

        if (owner == null || name == null)
            throw new InvalidOperationException("The repository must include its owner login and name.");

        return HasFailedRun(owner, name, pr, cancellationToken);
    }

    public async ValueTask<bool> HasFailedRun(string owner, string repo, PullRequest pr, CancellationToken cancellationToken = default)
    {
        string? mergeSha = pr.MergeCommitSha;
        string? headSha = pr.Head?.Sha;

        if (mergeSha is null && headSha is null)
            return false; // nothing to evaluate

        GitHubOpenApiClient client = await _gitHubOpenApiClientUtil.Get(cancellationToken)
                                                                   .NoSync();

        if (mergeSha is not null)
        {
            (bool failed, bool hadAnyRuns) = await HasCommitFailureWithAny(owner, repo, mergeSha, client, cancellationToken)
                .NoSync();

            if (failed)
                return true; // red CI on merge commit → block

            if (hadAnyRuns || headSha is null)
                return false; // merge commit ran green CI ⇒ trust it
        }

        // 2) Fall back to the branch head when the merge commit had zero statuses.
        return await HasCommitFailure(owner, repo, headSha!, client, cancellationToken)
            .NoSync();
    }

    public async ValueTask<bool> HasCommitFailure(string owner, string repo, string sha, CancellationToken cancellationToken = default)
    {
        GitHubOpenApiClient client = await _gitHubOpenApiClientUtil.Get(cancellationToken)
                                                                   .NoSync();
        return await HasCommitFailure(owner, repo, sha, client, cancellationToken)
            .NoSync();
    }

    public async ValueTask<List<CheckRun>> GetAllRuns(string owner, string repo, string sha, CancellationToken cancellationToken = default)
    {
        GitHubOpenApiClient client = await _gitHubOpenApiClientUtil.Get(cancellationToken)
                                                                   .NoSync();
        var runs = new List<CheckRun>();
        await GetLatestRuns(client.Repos[owner][repo].Commits[sha], cancellationToken, runs).NoSync();
        return runs;
    }

    /// <summary>
    /// Determines whether a commit has any failing statuses or check‑runs.
    /// </summary>
    private async ValueTask<bool> HasCommitFailure(string owner, string repo, string sha, GitHubOpenApiClient client, CancellationToken cancellationToken)
    {
        // a) legacy combined status roll‑up
        var commit = client.Repos[owner][repo].Commits[sha];
        (bool combinedFailed, _) = await GetCommitStatus(commit, cancellationToken)
            .NoSync();

        if (combinedFailed)
            return true; // hard failure – we’re done

        // b) always inspect latest check‑runs
        var result = await GetLatestRuns(commit, cancellationToken).NoSync();
        return result.Failed;
    }

    /// <summary>
    /// Fetches commit status once and returns both combined-failed and had-statuses to avoid duplicate API calls.
    /// </summary>
    private static async ValueTask<(bool combinedFailed, bool hadStatuses)> GetCommitStatus(WithCommitShaItemRequestBuilder commit,
        CancellationToken ct)
    {
        CombinedCommitStatus? status = await commit.Status.GetAsync(cancellationToken: ct)
                                                   .NoSync();

        bool combinedFailed = status is { State: "failure" or "error" };
        bool hadStatuses = status?.Statuses?.Count > 0;

        return (combinedFailed, hadStatuses);
    }

    /// <summary>
    /// Retrieves the *latest* completed check‑runs (one per suite) for the commit.
    /// This is typically a single page.
    /// </summary>
    private static async ValueTask<(bool Failed, bool HasRuns)> GetLatestRuns(WithCommitShaItemRequestBuilder commit,
        CancellationToken cancellationToken, List<CheckRun>? destination = null)
    {
        const int pageSize = 100;
        bool any = false;
        var page = 1;

        var endpoint = commit.CheckRuns;
        Action<RequestConfiguration<CheckRunsRequestBuilder.CheckRunsRequestBuilderGetQueryParameters>> configurePage = config =>
        {
            config.QueryParameters.PerPage = pageSize;
            config.QueryParameters.Page = page;
            config.QueryParameters.Filter = ChecksListForRefFilterParameter.Latest;
            config.QueryParameters.Status = StatusEnum.Completed;
        };

        while (true)
        {
            ChecksListForRef200Response? resp = await endpoint.GetAsync(configurePage, cancellationToken)
                                                     .NoSync();

            if (resp?.CheckRuns is not { Count: > 0 } runs) break;
            any = true;
            destination?.AddRange(runs);
            foreach (CheckRun run in runs)
                if (run.Conclusion is CheckRunConclusion.Failure or CheckRunConclusion.TimedOut or CheckRunConclusion.Cancelled or CheckRunConclusion.ActionRequired)
                    return (true, true);

            if (runs.Count < pageSize) break;
            page++;
        }

        return (false, any);
    }

    private async ValueTask<(bool failed, bool hadAnyRuns)> HasCommitFailureWithAny(string owner, string repo, string sha, GitHubOpenApiClient client,
        CancellationToken cancellationToken)
    {
        // --- legacy statuses (single API call for both combined state and had-statuses) ---
        var commit = client.Repos[owner][repo].Commits[sha];
        (bool combinedFailed, bool hadStatuses) = await GetCommitStatus(commit, cancellationToken)
            .NoSync();

        if (combinedFailed)
            return (true, true); // we already know it failed and had CI

        // --- check‑runs --------------------------------------------------------
        (bool runsFailed, bool hadCheckRun) = await GetLatestRuns(commit, cancellationToken).NoSync();
        return (runsFailed, hadStatuses || hadCheckRun);
    }

    public async ValueTask<bool> HasAnyRuns(string owner, string repo, string sha, CancellationToken cancellationToken = default)
    {
        GitHubOpenApiClient client = await _gitHubOpenApiClientUtil.Get(cancellationToken)
                                                                   .NoSync();

        // 1) legacy status contexts
        bool hasStatuses = await HasAnyStatuses(owner, repo, sha, client, cancellationToken)
            .NoSync();
        if (hasStatuses)
            return true;

        // 2) check‑runs → request just one
        ChecksListForRef200Response? resp = await client.Repos[owner][repo]
                                                 .Commits[sha]
                                                 .CheckRuns.GetAsync(cfg =>
                                                 {
                                                     cfg.QueryParameters.PerPage = 1; // ask for ONE
                                                     cfg.QueryParameters.Filter = ChecksListForRefFilterParameter.Latest;
                                                 }, cancellationToken)
                                                 .NoSync();

        return resp is { TotalCount: > 0 };
    }

    public async ValueTask<List<MinimalRepository>> GetInProgressIncrementally(string owner, int pageSize = 100, int? maxRepositoryPages = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);

        if (pageSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be greater than 0.");

        List<MinimalRepository> repositories = await _gitHubRepositoriesUtil.GetAllForOwner(owner, cancellationToken: cancellationToken)
            .NoSync();

        var results = new List<MinimalRepository>();
        var seenRepositoryIds = new HashSet<long>();
        int? maxRepositories = maxRepositoryPages * pageSize;

        Random.Shared.Shuffle(CollectionsMarshal.AsSpan(repositories));

        foreach (MinimalRepository repo in repositories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (maxRepositories.HasValue && seenRepositoryIds.Count >= maxRepositories.Value)
                break;

            if (repo.Name is null)
                continue;

            if (repo.Id is not null && !seenRepositoryIds.Add(repo.Id.Value))
                continue;

            bool hasQueuedOrInProgress = await HasInProgressWorkflowRuns(owner, repo.Name, cancellationToken)
                .NoSync();

            if (!hasQueuedOrInProgress)
                continue;

            results.Add(repo);

            GitHubRepositoriesRunsLog.Active(_logger, owner, repo.Name, null);
        }

        return results;
    }

    public ValueTask<List<WorkflowRun>> GetLatestFailedPublishPackageRuns(string owner, int pageSize = 100, int? maxRepositoryPages = null,
        CancellationToken cancellationToken = default) =>
        GetLatestFailedWorkflowRuns(owner, "publish-package.yml", pageSize, maxRepositoryPages, cancellationToken);

    public IAsyncEnumerable<WorkflowRun> GetLatestFailedPublishPackageRunsIncrementally(string owner, int pageSize = 100,
        int? maxRepositoryPages = null, CancellationToken cancellationToken = default) =>
        GetLatestFailedWorkflowRunsIncrementally(owner, "publish-package.yml", pageSize, maxRepositoryPages, cancellationToken);

    public async ValueTask<WorkflowRun?> GetLatestFailedWorkflowRun(string owner, string repo, string workflowFileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repo);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowFileName);

        GitHubOpenApiClient client = await _gitHubOpenApiClientUtil.Get(cancellationToken)
                                                                   .NoSync();

        WorkflowRun? latestRun = await GetLatestCompletedWorkflowRun(owner, repo, workflowFileName, client, cancellationToken)
            .NoSync();

        return latestRun?.Conclusion is not null && _badWorkflowRunConclusions.Contains(latestRun.Conclusion) ? latestRun : null;
    }

    public async ValueTask<List<WorkflowRun>> GetLatestFailedWorkflowRuns(string owner, string workflowFileName, int pageSize = 100,
        int? maxRepositoryPages = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowFileName);

        if (pageSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be greater than 0.");

        GitHubOpenApiClient client = await _gitHubOpenApiClientUtil.Get(cancellationToken)
                                                                   .NoSync();

        List<MinimalRepository> repositories = await _gitHubRepositoriesUtil.GetAllForOwner(owner, cancellationToken: cancellationToken)
            .NoSync();

        var results = new List<WorkflowRun>();
        var seenRepositoryIds = new HashSet<long>();
        int? maxRepositories = maxRepositoryPages * pageSize;

        foreach (MinimalRepository repo in repositories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (maxRepositories.HasValue && seenRepositoryIds.Count >= maxRepositories.Value)
                break;

            if (repo.Name is null)
                continue;

            if (repo.Id is not null && !seenRepositoryIds.Add(repo.Id.Value))
                continue;

            GitHubRepositoriesRunsLog.Scan(_logger, workflowFileName, owner, repo.Name, null);

            WorkflowRun? latestRun = await GetLatestCompletedWorkflowRun(owner, repo.Name, workflowFileName, client, cancellationToken)
                .NoSync();

            bool isFailing = latestRun?.Conclusion is not null && _badWorkflowRunConclusions.Contains(latestRun.Conclusion);

            GitHubRepositoriesRunsLog.Scanned(_logger, workflowFileName, owner, repo.Name, latestRun?.Conclusion ?? "none", isFailing, latestRun?.HtmlUrl, null);

            if (!isFailing)
                continue;

            results.Add(latestRun!);
        }

        return results;
    }

    public async IAsyncEnumerable<WorkflowRun> GetLatestFailedWorkflowRunsIncrementally(string owner, string workflowFileName, int pageSize = 100,
        int? maxRepositoryPages = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowFileName);

        if (pageSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be greater than 0.");

        if (maxRepositoryPages < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRepositoryPages), maxRepositoryPages, "Maximum repository pages cannot be negative.");

        int? maxRepositories = maxRepositoryPages * pageSize;

        if (maxRepositories == 0)
            yield break;

        GitHubOpenApiClient client = await _gitHubOpenApiClientUtil.Get(cancellationToken)
                                                                   .NoSync();

        var seenRepositoryIds = new HashSet<long>();
        var repositoriesScanned = 0;

        await foreach (MinimalRepository repo in _gitHubRepositoriesUtil
                           .GetAllForOwnerIncrementally(owner, pageSize: pageSize, cancellationToken: cancellationToken)
                           .WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            repositoriesScanned++;

            if (repo.Name is not null && (repo.Id is null || seenRepositoryIds.Add(repo.Id.Value)))
            {
                GitHubRepositoriesRunsLog.Scan(_logger, workflowFileName, owner, repo.Name, null);

                WorkflowRun? latestRun = await GetLatestCompletedWorkflowRun(owner, repo.Name, workflowFileName, client, cancellationToken)
                    .NoSync();

                bool isFailing = latestRun?.Conclusion is not null && _badWorkflowRunConclusions.Contains(latestRun.Conclusion);

                GitHubRepositoriesRunsLog.Scanned(_logger, workflowFileName, owner, repo.Name, latestRun?.Conclusion ?? "none", isFailing, latestRun?.HtmlUrl, null);

                if (isFailing)
                {
                    yield return latestRun!;
                }
            }

            // Stop before asking the underlying async enumerator to fetch the next page.
            if (maxRepositories.HasValue && repositoriesScanned >= maxRepositories.Value)
                yield break;
        }
    }

    private async ValueTask<WorkflowRun?> GetLatestCompletedWorkflowRun(string owner, string repo, string workflowFileName, GitHubOpenApiClient client,
        CancellationToken cancellationToken)
    {
        try
        {
            ActionsListWorkflowRuns200Response? runsResponse = await client.Repos[owner][repo]
                                                                .Actions
                                                                .Workflows[workflowFileName]
                                                                .Runs.GetAsync(cfg =>
                                                                {
                                                                    cfg.QueryParameters.PerPage = 1;
                                                                    cfg.QueryParameters.Status = WorkflowRunStatus.Completed;
                                                                    cfg.QueryParameters.ExcludePullRequests = true;
                                                                }, cancellationToken)
                                                                .NoSync();

            return runsResponse?.WorkflowRuns is { Count: > 0 } runs ? runs[0] : null;
        }
        catch (Exception e) when (IsNotFound(e))
        {
            return null;
        }
    }

    private static bool IsNotFound(Exception exception) =>
        exception is ApiException { ResponseStatusCode: (int) HttpStatusCode.NotFound };

    public async ValueTask<bool> HasInProgressWorkflowRuns(string owner, string repo, CancellationToken cancellationToken)
    {
        GitHubOpenApiClient client = await _gitHubOpenApiClientUtil.Get(cancellationToken)
                                                                   .NoSync();

        var endpoint = client.Repos[owner][repo].Actions.Runs;
        ActionsListWorkflowRunsForRepo200Response? inProgressResponse = await endpoint.GetAsync(cfg =>
                                                          {
                                                              cfg.QueryParameters.PerPage = 1;
                                                              cfg.QueryParameters.Status = WorkflowRunStatus.InProgress;
                                                          }, cancellationToken)
                                                          .NoSync();

        if (inProgressResponse?.TotalCount is > 0)
            return true;

        ActionsListWorkflowRunsForRepo200Response? queuedResponse = await endpoint.GetAsync(cfg =>
            {
                cfg.QueryParameters.PerPage = 1;
                cfg.QueryParameters.Status = WorkflowRunStatus.Queued;
            }, cancellationToken).NoSync();

        return queuedResponse?.TotalCount is > 0;
    }

    public async ValueTask<bool> HasAnyStatuses(string owner, string repo, string sha, GitHubOpenApiClient client,
        CancellationToken cancellationToken = default)
    {
        CombinedCommitStatus? status = await client.Repos[owner][repo]
                                                   .Commits[sha]
                                                   .Status.GetAsync(cancellationToken: cancellationToken)
                                                   .NoSync();

        // "statuses" array length > 0  → at least one CI context ran
        return status?.Statuses?.Count > 0;
    }
}

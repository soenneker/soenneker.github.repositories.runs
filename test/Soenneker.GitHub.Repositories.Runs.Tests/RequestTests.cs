using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Soenneker.GitHub.Repositories.Runs.Tests;

public sealed class RequestTests
{
    [Test]
    public async Task Check_conclusions_preserve_failure_classification(CancellationToken cancellationToken)
    {
        foreach (string conclusion in new[] { "success", "neutral", "failure", "timed_out", "cancelled", "action_required" })
        {
            using var client = new LocalGitHubClient(uri => uri.AbsolutePath switch
            {
                "/repos/owner/repo/commits/sha/status" => """{"state":"success"}""",
                "/repos/owner/repo/commits/sha/check-runs" => "{\"check_runs\":[{\"conclusion\":\"" + conclusion + "\"}]}",
                _ => throw new InvalidOperationException(uri.AbsolutePath)
            });
            var util = new GitHubRepositoriesRunsUtil(NullLogger<GitHubRepositoriesRunsUtil>.Instance, client, null!);
            bool failed = await util.HasCommitFailure("owner", "repo", "sha", cancellationToken);
            if (failed != (conclusion is not ("success" or "neutral")) || client.Calls != 2)
                throw new InvalidOperationException($"Unexpected result for {conclusion}.");
        }
    }
}

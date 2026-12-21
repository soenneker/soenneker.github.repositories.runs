using Microsoft.Extensions.Logging;
using System;

namespace Soenneker.GitHub.Repositories.Runs;

internal static class GitHubRepositoriesRunsLog
{
    internal static readonly Action<ILogger, string?, string?, Exception?> Active =
        LoggerMessage.Define<string?, string?>(LogLevel.Information, default, "Repository with active workflow run found: {Owner}/{Repo}");

    internal static readonly Action<ILogger, string?, string?, string?, Exception?> Scan =
        LoggerMessage.Define<string?, string?, string?>(LogLevel.Information, default, "Scanning latest {Workflow} run for {Owner}/{Repo}");

    internal static readonly Action<ILogger, string?, string?, string?, string?, bool, string?, Exception?> Scanned =
        LoggerMessage.Define<string?, string?, string?, string?, bool, string?>(LogLevel.Information, default, "Scanned latest {Workflow} run for {Owner}/{Repo}: conclusion={Conclusion}, failing={IsFailing}, url={Url}");
}

using BlogHelper9000.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BlogHelper9000.Core.Services;

/// <summary>
/// Reports git deploy state and performs deploys for the blog repo at
/// <see cref="BlogHelperOptions.BaseDirectory"/> by shelling out to <c>git</c> via
/// <see cref="IProcessRunner"/>. No LibGit2Sharp — this is a handful of porcelain commands,
/// and process invocation is already an established injectable seam in this codebase (see
/// SQLite/<see cref="System.IO.Abstractions.IFileSystem"/>).
/// </summary>
public sealed class GitDeployStateService : IDeployStateService
{
    private static readonly string[] PublishPrefixes = ["_posts/", "_drafts/", "assets/images/"];

    // The read-only status probes are cheap local reads and default to IProcessRunner's 5s
    // timeout. `commit`/`push` mutate the repo and, for `push` especially, can carry image
    // assets over the network — a generous timeout keeps a slow link from getting the transfer
    // killed mid-flight.
    private const int MutatingCommandTimeoutMs = 60000;

    private readonly IProcessRunner _runner;
    private readonly string _baseDirectory;
    private readonly ILogger<GitDeployStateService> _logger;

    public GitDeployStateService(IProcessRunner runner, IOptions<BlogHelperOptions> options, ILogger<GitDeployStateService> logger)
    {
        _runner = runner;
        _baseDirectory = options.Value.BaseDirectory;
        _logger = logger;
    }

    public DeployState GetDeployState() => Probe().State;

    public DeployResult Deploy(bool dryRun = true, string? message = null)
    {
        var (state, failedCommand) = Probe();

        if (!state.IsGitRepo)
            return new DeployResult(DeployOutcome.NotARepo, dryRun, [], null, false, null);

        // A broken `status`/`diff` means the picture we have of the repo can't be trusted —
        // surfacing NothingToDeploy or a bogus staged-file list here would be worse than
        // failing loudly. GetDeployState() itself only logs a warning and reports what it
        // knows (see Probe), since it has no failure outcome to return; Deploy does.
        if (failedCommand is not null)
            return new DeployResult(DeployOutcome.GitFailed, dryRun, [], null, false, failedCommand.StandardError);

        if (!state.HasUpstream)
            return new DeployResult(DeployOutcome.NoUpstream, dryRun, [], null, false, null);

        var stageable = state.UncommittedFiles.Where(IsPublishRelated).Distinct().ToList();

        if (stageable.Count == 0 && state.UnpushedCommits == 0)
            return new DeployResult(DeployOutcome.NothingToDeploy, dryRun, [], null, false, null);

        var commitMessage = stageable.Count > 0 ? message ?? GenerateCommitMessage(stageable) : null;

        if (dryRun)
            return new DeployResult(DeployOutcome.Deployed, true, stageable, commitMessage, false, null);

        if (stageable.Count > 0)
        {
            var add = RunGit(["add", "-A", "--", .. stageable]);
            if (add.ExitCode != 0)
            {
                _logger.LogError("git add failed: {Error}", add.StandardError);
                return new DeployResult(DeployOutcome.GitFailed, false, stageable, commitMessage, false, add.StandardError);
            }

            var commit = RunGit(["commit", "-m", commitMessage!], MutatingCommandTimeoutMs);
            if (commit.ExitCode != 0)
            {
                _logger.LogError("git commit failed: {Error}", commit.StandardError);
                return new DeployResult(DeployOutcome.GitFailed, false, stageable, commitMessage, false, commit.StandardError);
            }
        }

        var push = RunGit(["push"], MutatingCommandTimeoutMs);
        if (push.ExitCode != 0)
        {
            _logger.LogError("git push failed: {Error}", push.StandardError);
            return new DeployResult(DeployOutcome.GitFailed, false, stageable, commitMessage, false, push.StandardError);
        }

        _logger.LogInformation("Deployed {Count} staged file(s) to upstream", stageable.Count);
        return new DeployResult(DeployOutcome.Deployed, false, stageable, commitMessage, true, null);
    }

    /// <summary>
    /// Runs the read-only status commands and reports both the resulting <see cref="DeployState"/>
    /// and, if <c>status</c> or <c>diff</c> failed (non-zero exit or timeout), the failed
    /// <see cref="ProcessResult"/> so <see cref="Deploy"/> can refuse to act on an unreliable
    /// picture of the repo. <see cref="GetDeployState"/> deliberately discards that second
    /// value — it has no failure outcome to report, so it logs a warning and returns whatever
    /// it could determine (untrustworthy fields come back empty, exactly like <c>NotARepo</c>).
    /// </summary>
    private (DeployState State, ProcessResult? FailedCommand) Probe()
    {
        var revParse = RunGit(["rev-parse", "--is-inside-work-tree"]);
        if (revParse.ExitCode != 0 || revParse.TimedOut)
        {
            _logger.LogWarning("{Directory} is not a git repository, or git is unavailable", _baseDirectory);
            return (new DeployState(false, false, [], 0, [], []), null);
        }

        var status = RunGit(["status", "--porcelain=v1", "-z"]);
        if (status.ExitCode != 0 || status.TimedOut)
        {
            _logger.LogWarning("git status failed in {Directory}: {Error}", _baseDirectory, status.StandardError);
            return (new DeployState(true, false, [], 0, [], []), status);
        }

        var uncommittedFiles = ParsePorcelainStatus(status.StandardOutput);

        var revList = RunGit(["rev-list", "--count", "@{upstream}..HEAD"]);
        var hasUpstream = revList.ExitCode == 0 && !revList.TimedOut;

        var unpushedCommits = 0;
        IReadOnlyList<string> unpushedFiles = [];
        ProcessResult? failedCommand = null;

        if (hasUpstream)
        {
            unpushedCommits = int.TryParse(revList.StandardOutput.Trim(), out var count) ? count : 0;

            var diff = RunGit(["diff", "--name-only", "-z", "@{upstream}..HEAD"]);
            if (diff.ExitCode != 0 || diff.TimedOut)
            {
                _logger.LogWarning("git diff failed in {Directory}: {Error}", _baseDirectory, diff.StandardError);
                failedCommand = diff;
            }
            else
            {
                unpushedFiles = diff.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }
        }

        var pendingPostFiles = uncommittedFiles
            .Concat(unpushedFiles)
            .Where(IsPublishRelated)
            .Distinct()
            .ToList();

        var state = new DeployState(true, hasUpstream, uncommittedFiles, unpushedCommits, unpushedFiles, pendingPostFiles);
        return (state, failedCommand);
    }

    private ProcessResult RunGit(IReadOnlyList<string> arguments, int timeoutMs = 5000)
    {
        try
        {
            return _runner.Run("git", arguments, _baseDirectory, timeoutMs);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "git invocation failed: git {Arguments}", string.Join(' ', arguments));
            return new ProcessResult(-1, string.Empty, ex.Message, false);
        }
    }

    private static bool IsPublishRelated(string path) =>
        PublishPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal));

    private static string GenerateCommitMessage(IReadOnlyList<string> stagedFiles)
    {
        var postFiles = stagedFiles
            .Where(f => f.StartsWith("_posts/", StringComparison.Ordinal) || f.StartsWith("_drafts/", StringComparison.Ordinal))
            .Select(f => f.Split('/')[^1])
            .ToList();

        return postFiles.Count > 0
            ? $"publish: {string.Join(", ", postFiles)}"
            : "publish: blog content update";
    }

    /// <summary>
    /// Each <c>git status --porcelain=v1 -z</c> entry starts with a NUL-terminated <c>XY PATH</c>.
    /// Renames and copies give the destination first, then the source in a separate
    /// field without a status prefix. Only the destination is relevant for deployment.
    /// </summary>
    private static IReadOnlyList<string> ParsePorcelainStatus(string output)
    {
        var results = new List<string>();
        var fields = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);

        for (var i = 0; i < fields.Length; i++)
        {
            var entry = fields[i];
            if (entry.Length < 4) continue;

            results.Add(entry[3..]);

            if (entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C')
                i++; // Skip the source path, even if it looks like a status entry.
        }

        return results;
    }
}

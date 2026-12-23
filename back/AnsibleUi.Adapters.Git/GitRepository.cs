using System.Text.RegularExpressions;
using AnsibleUi.Abstractions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using Microsoft.Extensions.Options;

namespace AnsibleUi.Adapters.Git;

public sealed partial class GitRepository(
	IRemoteCommandExecutor commands,
	IOptions<GitRepositoryOptions> options) : IGitRepository
{
	private const int MaxCommits = 50;
	private const int MaxFiles = 500;
	private const int MaxDiff = 200_000;

	private readonly GitRepositoryOptions _options = options.Value;

	public async Task<string> GetRemoteRevisionAsync(CancellationToken ct = default)
	{
		var reference = $"refs/heads/{_options.Branch}";
		var result = await commands.ExecuteAsync(
			$"git ls-remote --exit-code {PosixShell.Quote(_options.Url)} {PosixShell.Quote(reference)}", ct);
		RequireSuccess(result, $"Remote branch '{_options.Branch}' is unavailable");
		return result.StandardOutput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
			?? throw new InvalidOperationException("Git server returned no revision");
	}

	public async Task SynchronizeAsync(CancellationToken ct = default)
	{
		var repository = PosixShell.Quote(_options.Path);
		var parent = PosixShell.Quote(PosixShell.Parent(_options.Path));
		var url = PosixShell.Quote(_options.Url);
		var branch = PosixShell.Quote(_options.Branch);
		var script =
			$"mkdir -p {parent} && " +
			$"if [ -d {repository}/.git ]; then " +
			$"cd {repository} && git remote set-url origin {url} && " +
			$"git fetch --prune origin {branch} && " +
			$"git checkout -B {branch} origin/{branch} && git reset --hard origin/{branch}; " +
			$"elif [ -d {repository} ] && [ -z \"$(ls -A {repository})\" ]; then " +
			$"git clone --single-branch --branch {branch} {url} {repository}; " +
			$"elif [ -e {repository} ]; then echo 'Repository path exists but is not a Git clone' >&2; exit 1; " +
			$"else git clone --single-branch --branch {branch} {url} {repository}; fi";

		RequireSuccess(await commands.ExecuteAsync(script, ct), "Failed to clone or reset the Ansible repository");
	}

	public async Task FetchAsync(CancellationToken ct = default)
	{
		var result = await commands.ExecuteAsync(
			$"git -C {PosixShell.Quote(_options.Path)} fetch --no-tags {PosixShell.Quote(_options.Url)} {PosixShell.Quote($"refs/heads/{_options.Branch}")}", ct);
		RequireSuccess(result, "Failed to fetch the Ansible repository");
	}

	public async Task<RevisionChanges?> CompareAsync(string known, string head, IReadOnlyCollection<string> watchedPaths, CancellationToken ct = default)
	{
		var git = $"git --literal-pathspecs -C {PosixShell.Quote(_options.Path)}";
		var from = PosixShell.Quote(RepositoryFiles.RequireRevision(known));
		var to = PosixShell.Quote(RepositoryFiles.RequireRevision(head));
		if (!(await commands.ExecuteAsync($"{git} cat-file -e {from}", ct)).Succeeded) return null;

		var tree = $"{git} diff-tree -r --no-renames --ignore-submodules=none";
		var names = await commands.ExecuteAsync($"{tree} -z --name-status {from} {to}", ct);
		RequireSuccess(names, "Could not compare the revisions");
		var fields = RemoteFiles.SplitNul(names.StandardOutput).ToArray();
		var all = fields.Chunk(2).Select(pair => new RevisionFile(pair[0], pair[1])).ToList();
		string[] paths = watchedPaths.Count == 0 ? [] : [.. watchedPaths, .. GitFiles(watchedPaths)];
		// A changed parent is a symlink, a submodule or a file: it redirects or removes the watched path.
		paths = [.. paths, .. all.Select(file => file.Path).Where(path => paths.Any(p => p.StartsWith(path + "/", StringComparison.Ordinal)))];
		var watched = all.Where(file => IsWatched(file.Path, paths)).ToList();

		var log = await commands.ExecuteAsync(
			$"{git} log --no-show-signature --max-count={MaxCommits + 1} --format=%H%x1f%an%x1f%aI%x1f%s {from}..{to}", ct);
		RequireSuccess(log, "Could not list the commits");
		var commits = log.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
			.Select(line => line.Split('\x1f', 4))
			.Select(part => new RevisionCommit(part[0], Shorten(part[1]), part[2], Shorten(part[3]))).ToList();

		var diff = "";
		if (watched.Count > 0)
		{
			var pathspec = paths.Length == 0 ? "" : " -- " + string.Join(' ', paths.Select(PosixShell.Quote));
			var patch = await commands.ExecuteAsync($"{tree} -p --no-ext-diff --no-textconv --no-color {from} {to}{pathspec}", ct);
			RequireSuccess(patch, "Could not read the changes");
			diff = VaultLine().Replace(patch.StandardOutput, "$1(Vault ciphertext)");
		}
		return new(commits.Take(MaxCommits).ToList(), watched.Take(MaxFiles).ToList(), all.Count - watched.Count,
			diff.Length > MaxDiff ? diff[..MaxDiff] : diff,
			commits.Count > MaxCommits || watched.Count > MaxFiles || diff.Length > MaxDiff);
	}

	/// <summary>Files outside the watched paths that change how Git writes them: attributes apply from every parent directory.</summary>
	private static IEnumerable<string> GitFiles(IEnumerable<string> watchedPaths) => watchedPaths
		.SelectMany(path => path.Select((character, index) => character == '/' ? path[..(index + 1)] + ".gitattributes" : null).OfType<string>())
		.Distinct().Prepend(".gitmodules").Prepend(".gitattributes");

	private static bool IsWatched(string path, string[] watchedPaths) =>
		watchedPaths.Length == 0 || watchedPaths.Any(watched => path == watched || path.StartsWith(watched + "/", StringComparison.Ordinal));

	private static string Shorten(string text) => text.Length > 200 ? text[..200] : text;

	/// <summary>Vault ciphertext stays on the Rebond. Only full lines of it are masked, so nothing else can hide in the diff.</summary>
	[GeneratedRegex(@"^([-+ ][ \t]*)[0-9a-f]{80}(?=\r?$)", RegexOptions.Multiline)]
	private static partial Regex VaultLine();

	public async Task<string> GetLocalRevisionAsync(CancellationToken ct = default)
	{
		var result = await commands.ExecuteAsync($"git -C {PosixShell.Quote(_options.Path)} rev-parse HEAD", ct);
		RequireSuccess(result, "The Ansible repository clone has no HEAD");
		return result.StandardOutput.Trim();
	}

	public async Task<bool> HasTrackedChangesAsync(CancellationToken ct = default)
	{
		var result = await commands.ExecuteAsync(
			$"git -C {PosixShell.Quote(_options.Path)} status --porcelain --untracked-files=no", ct);
		RequireSuccess(result, "Could not inspect the Ansible repository working tree");
		return !string.IsNullOrWhiteSpace(result.StandardOutput);
	}

	public async Task<bool> HasExpectedConfigurationAsync(CancellationToken ct = default)
	{
		var result = await commands.ExecuteAsync(
			$"git -C {PosixShell.Quote(_options.Path)} remote get-url origin && " +
			$"git -C {PosixShell.Quote(_options.Path)} symbolic-ref --short HEAD", ct);
		if (!result.Succeeded) return false;
		var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		return lines.Length == 2 && lines[0] == _options.Url && lines[1] == _options.Branch;
	}

	private static void RequireSuccess(AnsibleUi.Abstractions.Models.RemoteCommandResult result, string message)
	{
		if (!result.Succeeded) throw new InvalidOperationException($"{message}: {result.StandardError.Trim()}");
	}
}

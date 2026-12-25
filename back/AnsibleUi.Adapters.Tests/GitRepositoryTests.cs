using AnsibleUi.Adapters.Git;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace AnsibleUi.Adapters.Tests;

public sealed class GitRepositoryTests
{
	[Fact]
	public async Task Synchronize_resets_configured_branch_without_cleaning_untracked_files()
	{
		var commands = new FakeCommands();
		IGitRepository repository = new GitRepository(commands, Options.Create(new GitRepositoryOptions
		{
			Path = "/srv/ansible",
			Url = "ssh://git@example/ansible.git",
			Branch = "main"
		}));

		await repository.SynchronizeAsync(TestContext.Current.CancellationToken);

		var script = commands.Scripts.ShouldHaveSingleItem();
		script.ShouldContain("git remote set-url origin 'ssh://git@example/ansible.git'", Case.Sensitive);
		script.ShouldContain("git checkout -B 'main' origin/'main'", Case.Sensitive);
		script.ShouldContain("git reset --hard origin/'main'", Case.Sensitive);
		script.ShouldNotContain("git clean");
	}

	private const string Known = "1111111111111111111111111111111111111111";
	private const string Head = "2222222222222222222222222222222222222222";

	private static GitRepository Create(FakeCommands commands) => new(commands, Options.Create(new GitRepositoryOptions
	{
		Path = "/srv/it's", Url = "ssh://git@example/ansible.git", Branch = "main"
	}));

	[Fact]
	public async Task Fetch_downloads_the_branch_without_moving_the_checkout()
	{
		var commands = new FakeCommands();
		await Create(commands).FetchAsync(TestContext.Current.CancellationToken);
		commands.Scripts.ShouldBe(["git -C '/srv/it'\\''s' fetch --no-tags 'ssh://git@example/ansible.git' 'refs/heads/main'"]);
	}

	[Fact]
	public async Task Compare_separates_watched_files_and_masks_vault_ciphertext()
	{
		var commands = new FakeCommands();
		var cipher = new string('a', 80);
		commands.Outputs["cat-file"] = "";
		commands.Outputs["--name-status"] =
			"M\0ansible/site.yml\0A\0ansible-old/x\0M\0docs/a.md\0M\0.gitattributes\0M\0sub/.gitattributes\0M\0infra/.gitattributes\0";
		commands.Outputs[" log "] = $"{Head}\u001fAda\u001f2026-01-01T00:00:00Z\u001fUpdate site\n";
		commands.Outputs[" -p "] = $"diff --git a/ansible/site.yml\n $ANSIBLE_VAULT;1.1;AES256\n+{cipher}\r\n+- shell: id\n";

		var changes = (await Create(commands).CompareAsync(Known, Head, ["ansible", "infra/it's"], TestContext.Current.CancellationToken))!;

		changes.Files.ShouldBe([new("M", "ansible/site.yml"), new("M", ".gitattributes"), new("M", "infra/.gitattributes")]);
		changes.OtherFiles.ShouldBe(3);
		changes.Commits.ShouldBe([new(Head, "Ada", "2026-01-01T00:00:00Z", "Update site")]);
		changes.Truncated.ShouldBeFalse();
		changes.Diff.ShouldBe("diff --git a/ansible/site.yml\n $ANSIBLE_VAULT;1.1;AES256\n+(Vault ciphertext)\r\n+- shell: id\n");
		const string git = "git --literal-pathspecs -C '/srv/it'\\''s'";
		commands.Scripts.ShouldBe([
			$"{git} cat-file -e '{Known}'",
			$"{git} diff-tree -r --no-renames --ignore-submodules=none -z --name-status '{Known}' '{Head}'",
			$"{git} log --no-show-signature --max-count=51 --format=%H%x1f%an%x1f%aI%x1f%s '{Known}'..'{Head}'",
			$"{git} diff-tree -r --no-renames --ignore-submodules=none -p --no-ext-diff --no-textconv --no-color '{Known}' '{Head}' -- 'ansible' 'infra/it'\\''s' '.gitattributes' '.gitmodules' 'infra/.gitattributes'"
		]);
	}

	[Fact]
	public async Task Compare_watches_a_parent_replaced_by_a_symlink()
	{
		var commands = new FakeCommands();
		commands.Outputs["--name-status"] = "M\0env/inventory\0M\0env/other\0";
		var changes = (await Create(commands).CompareAsync(Known, Head, ["env/inventory/hosts"], TestContext.Current.CancellationToken))!;
		changes.Files.ShouldBe([new("M", "env/inventory")]);
		changes.OtherFiles.ShouldBe(1);
		commands.Scripts[^1].ShouldEndWith(" 'env/inventory/.gitattributes' 'env/inventory'");
	}

	[Fact]
	public async Task Compare_reports_truncation_and_an_unknown_base()
	{
		var commands = new FakeCommands();
		commands.Outputs["cat-file"] = "";
		commands.Outputs["--name-status"] = "M\0site.yml\0";
		commands.Outputs[" -p "] = new string('x', 200_001);
		var ct = TestContext.Current.CancellationToken;
		var changes = (await Create(commands).CompareAsync(Known, Head, [], ct))!;
		changes.Truncated.ShouldBeTrue();
		changes.Diff.Length.ShouldBe(200_000);
		commands.Scripts[^1].ShouldEndWith($"'{Known}' '{Head}'");

		commands.Failing = "cat-file";
		(await Create(commands).CompareAsync(Known, Head, [], ct)).ShouldBeNull();
		commands.Failing = "--name-status";
		await Should.ThrowAsync<InvalidOperationException>(() => Create(commands).CompareAsync(Known, Head, [], ct));
	}

	private sealed class FakeCommands : IRemoteCommandExecutor
	{
		public List<string> Scripts { get; } = [];
		public Dictionary<string, string> Outputs { get; } = [];
		public string? Failing { get; set; }
		public Task<RemoteCommandResult> ExecuteAsync(string script, CancellationToken ct = default)
		{
			Scripts.Add(script);
			var output = Outputs.FirstOrDefault(o => script.Contains(o.Key, StringComparison.Ordinal)).Value ?? "";
			var failed = Failing is not null && script.Contains(Failing, StringComparison.Ordinal);
			return Task.FromResult(new RemoteCommandResult(output, "", failed ? 1 : 0));
		}
	}
}

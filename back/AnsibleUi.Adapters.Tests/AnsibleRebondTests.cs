using AnsibleUi.Adapters.Ansible;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace AnsibleUi.Adapters.Tests;

public sealed class AnsibleRebondTests
{
	[Fact]
	public async Task Inventory_strips_hostvars_before_crossing_adapter_interface()
	{
		var commands = new FakeCommands("""
			{"_meta":{"hostvars":{"web-1":{"secret":"decrypted"}}},"web":{"hosts":["web-1"]},"ungrouped":{"hosts":[]}}
			""");
		IAnsibleRebond rebond = Create(commands);

		var inventory = await rebond.GetInventoryAsync(TestContext.Current.CancellationToken);

		inventory.Hosts.Select(host => host.Name).ShouldBe(["web-1"]);
		inventory.Groups.ShouldHaveSingleItem();
		inventory.Groups.ShouldNotContain(group => group.Name == "_meta");
	}

	[Fact]
	public async Task Inventory_host_facts_expose_allowlisted_values_only()
	{
		var commands = new FakeCommands("""
			web-1 | SUCCESS => {"ansible_facts":{"ansible_os_family":"Debian","ansible_distribution":"Debian","ansible_default_ipv4":{"address":"192.0.2.1"},"ansible_uptime_seconds":3600,"secret":"never"}}
			web-2 | UNREACHABLE! => {"changed":false,"unreachable":true}
			web-3 | FAILED! => {"failed":true,"msg":"Python interpreter missing"}
			""");
		IAnsibleRebond rebond = Create(commands);

		var facts = await rebond.GetInventoryHostFactsAsync(TestContext.Current.CancellationToken);

		facts.Count.ShouldBe(3);
		facts[0].ShouldSatisfyAllConditions(
			fact => fact.Status.ShouldBe("reachable"),
			fact => fact.Ip.ShouldBe("192.0.2.1"),
			fact => fact.Uptime.ShouldBe(TimeSpan.FromHours(1)));
		facts[1].Status.ShouldBe("unreachable");
		facts[2].ShouldSatisfyAllConditions(
			fact => fact.Status.ShouldBe("unknown"),
			fact => fact.Error.ShouldBe("Python interpreter missing"));
		commands.LastScript.ShouldContain("filter=ansible_os_family,ansible_distribution,ansible_default_ipv4,ansible_uptime_seconds", Case.Sensitive);
	}

	[Fact]
	public async Task Plain_text_unreachable_is_counted_without_exposing_ssh_diagnostics()
	{
		var rebond = Create(new FakeCommands("web-1 | UNREACHABLE!: Task failed: private diagnostic"));
		var facts = await rebond.GetInventoryHostFactsAsync(TestContext.Current.CancellationToken);

		facts.Single().Status.ShouldBe("unreachable");
		facts.Single().Error.ShouldBe("Host unreachable from the Rebond.");
	}

	[Fact]
	public async Task Fact_probe_binds_dash_prefixed_ssh_options_to_avoid_conflict_with_oneline_flag()
	{
		var commands = new FakeCommands("");
		var rebond = Create(commands, acceptNewSshHostKeys: true);
		await rebond.GetInventoryHostFactsAsync(TestContext.Current.CancellationToken);

		commands.LastScript.ShouldEndWith("--ssh-common-args='-o StrictHostKeyChecking=accept-new' -o", Case.Sensitive);
	}

	private static IAnsibleRebond Create(FakeCommands commands, bool acceptNewSshHostKeys = false) => new AnsibleRebond(commands,
		Options.Create(new AnsibleOptions
		{
			WorkingDirectory = "/srv/ansible",
			AcceptNewSshHostKeys = acceptNewSshHostKeys,
		}));

	private sealed class FakeCommands(string output) : IRemoteCommandExecutor
	{
		public string LastScript { get; private set; } = "";
		public string LastOutput => output;
		public RemoteCommandResult? Result { get; set; }
		public Task<RemoteCommandResult> ExecuteAsync(string script, CancellationToken ct = default)
		{
			LastScript = script;
			return Task.FromResult(Result ?? new RemoteCommandResult(output, "", 0));
		}
	}
}

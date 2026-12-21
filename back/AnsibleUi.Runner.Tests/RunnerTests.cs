using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Runner;
using Shouldly;
using Xunit;

namespace AnsibleUi.Runner.Tests;

public sealed class RunnerTests
{
	[Fact]
	public void Rejects_tampering_other_subjects_and_expired_orders()
	{
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var now = DateTimeOffset.UtcNow;
		var id = Guid.NewGuid();
		var order = new Manifest(id, "lab", "issuer", "operator", "revision", "playbooks/test.yml", new(), now.AddMinutes(2));
		var signed = SignedJob.Sign(order, key);
		signed.Verify(key, id, "lab", "issuer", "operator", now).ShouldBe(order);
		Should.Throw<InvalidDataException>(() => signed.Verify(key, id, "lab", "issuer", "someone", now));
		Should.Throw<InvalidDataException>(() => signed.Verify(key, id, "lab", "issuer", "operator", now.AddMinutes(3)));
		Should.Throw<InvalidDataException>(() => signed.Verify(key, Guid.NewGuid(), "lab", "issuer", "operator", now));
		signed.Payload[10] ^= 1;
		Should.Throw<InvalidDataException>(() => signed.Verify(key, id, "lab", "issuer", "operator", now));
	}

	[Fact]
	public void Crash_recovers_output_without_replaying_work()
	{
		var folder = Directory.CreateTempSubdirectory();
		try
		{
			var path = Path.Combine(folder.FullName, "runs.db");
			var id = Guid.NewGuid();
			var attempt = Guid.NewGuid();
			using (var journal = new Journal(path))
			{
				journal.Begin(id, attempt).ShouldBeTrue();
				journal.Append(id, 0, "started");
			}
			using var recovered = new Journal(path);
			recovered.Next(0).ShouldBe(new Progress(id, attempt, 0, "started"));
			recovered.Next(1)!.ExitCode.ShouldBe(-3);
			recovered.Acknowledge(id);
			recovered.Next(0).ShouldBeNull();
			recovered.Begin(id, Guid.NewGuid()).ShouldBeFalse();
		}
		finally { folder.Delete(true); }
	}

	[Fact]
	public void Pending_output_is_batched_and_an_orphan_finishes_without_a_restart()
	{
		using var journal = new Journal(":memory:");
		var id = Guid.NewGuid();
		journal.Begin(id, Guid.NewGuid()).ShouldBeTrue();
		for (var i = 0; i < 128; i++) journal.Append(id, i, new string('x', 1024));
		journal.InterruptOrphans();
		journal.Next(0)!.Rest!.Count.ShouldBe(63);
		journal.Next(64)!.Rest!.Count.ShouldBe(63);
		journal.Next(128)!.ExitCode.ShouldBe(-3);
	}

	[Fact]
	public void Local_policy_rejects_traversal_missing_limits_and_diff()
	{
		var folder = Directory.CreateTempSubdirectory();
		try
		{
			folder.CreateSubdirectory("playbooks");
			const string path = "playbooks/test.yml";
			File.WriteAllText(Path.Combine(folder.FullName, path), "");
			var config = new ConfigurationManager { ["AllowedPlaybooks:0"] = path };
			var job = new Manifest(Guid.NewGuid(), "lab", "issuer", "operator", "revision", path, new(), DateTimeOffset.UtcNow.AddMinutes(2));
			Should.Throw<InvalidDataException>(() => Execution.Prepare(job, config, folder.FullName));
			config["AllowedLimits:0"] = "";
			Execution.Prepare(job, config, folder.FullName).ArgumentList.Single().ShouldBe(path);
			Should.Throw<InvalidDataException>(() => Execution.Prepare(job with { Options = new() { Diff = true } }, config, folder.FullName));
			config["AllowedPlaybooks:1"] = "playbooks/../test.yml";
			Should.Throw<InvalidDataException>(() => Execution.Prepare(job with { Playbook = "playbooks/../test.yml" }, config, folder.FullName));
		}
		finally { folder.Delete(true); }
	}
}

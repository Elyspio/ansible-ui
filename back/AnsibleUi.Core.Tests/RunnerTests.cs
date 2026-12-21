using System.Security.Cryptography;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Runner;
using Shouldly;
using Xunit;

namespace AnsibleUi.Core.Tests;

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
}

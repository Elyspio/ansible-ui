using System.Diagnostics;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Runner;

/// <summary>Only local Git and inventory adapters construct these scripts. No script travels over HTTP.</summary>
public sealed class LocalCommands : IRemoteCommandExecutor
{
	public Task<RemoteCommandResult> ExecuteAsync(string script, CancellationToken ct = default) =>
		ExecuteStreamingAsync(script, _ => Task.CompletedTask, ct);

	public async Task<RemoteCommandResult> ExecuteStreamingAsync(string script, Func<string, Task> onOutput, CancellationToken ct = default)
	{
		var info = new ProcessStartInfo("/bin/sh")
		{
			ArgumentList = { "-c", script },
			RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
		};
		using var child = Process.Start(info)!;
		using var registration = ct.Register(() => { if (!child.HasExited) child.Kill(true); });
		var stdout = child.StandardOutput.ReadToEndAsync(ct);
		var stderr = child.StandardError.ReadToEndAsync(ct);
		await child.WaitForExitAsync(ct);
		await onOutput(await stdout);
		return new(await stdout, await stderr, child.ExitCode);
	}
}

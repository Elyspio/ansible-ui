using System.Diagnostics;
using AnsibleUi.Abstractions.Models;
using Microsoft.Extensions.Configuration;

namespace AnsibleUi.Runner;

public static class Execution
{
	public static ProcessStartInfo Prepare(Manifest job, IConfiguration config, string directory)
	{
		var path = job.Playbook;
		if (!Playbook.IsPlaybookPath(path) || path.Split('/').Any(s => s is "." or ".." or "") ||
		    path.Contains('\\') || !(config.GetSection("AllowedPlaybooks").Get<string[]>() ?? []).Contains(path))
			throw new InvalidDataException("Playbook not allowed");
		var file = new FileInfo(Path.Combine(directory, path));
		if (!file.Exists || file.LinkTarget != null) throw new InvalidDataException("Invalid file");
		for (var parent = file.Directory; parent != null; parent = parent.Parent)
		{
			if (parent.LinkTarget != null) throw new InvalidDataException("Symlink in playbook path");
			if (parent.FullName == Path.GetFullPath(config["GitRepository:Path"] ?? directory)) break;
		}

		var info = new ProcessStartInfo("ansible-playbook")
		{
			WorkingDirectory = directory, UseShellExecute = false, ArgumentList = { path },
			RedirectStandardOutput = true, RedirectStandardError = true
		};
		info.Environment["ANSIBLE_FORCE_COLOR"] = "True";
		var limit = job.Options.Limit;
		if (!(config.GetSection("AllowedLimits").Get<string[]>() ?? []).Contains(limit ?? ""))
			throw new InvalidDataException("Target pattern not allowed");
		if (!string.IsNullOrEmpty(limit))
		{
			if (limit.Contains('@') || string.IsNullOrWhiteSpace(limit)) throw new InvalidDataException();
			info.ArgumentList.Add("--limit=" + limit);
		}
		if (job.Options.Check) info.ArgumentList.Add("--check");
		if (job.Options.Diff)
		{
			if (!config.GetValue<bool>("AllowDiff")) throw new InvalidDataException("Diff disabled");
			info.ArgumentList.Add("--diff");
		}
		return info;
	}

	public static async Task<int> RunAsync(ProcessStartInfo info, Action<string> append, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		using var process = Process.Start(info)!;
		async Task ReadAsync(StreamReader stream)
		{
			try
			{
				while (await stream.ReadLineAsync() is { } line) append(line + "\n");
			}
			catch
			{
				if (!process.HasExited) process.Kill(true);
				throw;
			}
		}

		var output = Task.WhenAll(ReadAsync(process.StandardOutput), ReadAsync(process.StandardError));
		try { await process.WaitForExitAsync(ct); }
		catch (OperationCanceledException)
		{
			if (!process.HasExited)
			{
				using var interrupt = Process.Start("/bin/kill", $"-INT {process.Id}");
				if (!process.WaitForExit(10000)) process.Kill(true);
			}
			await output;
			return -2;
		}
		await output;
		return process.ExitCode;
	}
}

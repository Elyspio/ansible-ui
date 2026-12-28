using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Adapters.Ansible;
using AnsibleUi.Adapters.Git;
using AnsibleUi.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

var config = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(args.Single())).Build();
string Required(string name) => !string.IsNullOrWhiteSpace(config[name]) ? config[name]! : throw new InvalidDataException(name);
var endpoint = new Uri(Required("Endpoint").TrimEnd('/') + "/");
if (endpoint.Scheme != "https" && !(endpoint.IsLoopback && endpoint.Scheme == "http"))
	throw new InvalidDataException("HTTPS required");
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
	BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(45)
};
var token = File.ReadAllText(Required("TokenFile")).Trim();
if (token.Length < 32) throw new InvalidDataException("Invalid runner token");
http.DefaultRequestHeaders.Add("X-Runner-Token", token);
var audience = Required("Audience");
var issuer = Required("Issuer");
var subject = Required("Subject");
if (subject == ScheduleProfile.ServiceSubject) throw new InvalidDataException("Reserved subject");
var approved = Required("ApprovedRevision");
Environment.SetEnvironmentVariable("PYTHONDONTWRITEBYTECODE", "1");
using var publicKey = ECDsa.Create();
publicKey.ImportFromPem(File.ReadAllText(Required("PublicKeyFile")));
var statePath = Required("Journal");
using var exclusive = File.Open(statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
using var journal = new Journal(statePath);
var gitConfig = config.GetRequiredSection("GitRepository").Get<GitRepositoryOptions>()!;
var root = Path.GetFullPath(gitConfig.Path);
if (root != gitConfig.Path || root == "/" || string.IsNullOrWhiteSpace(gitConfig.Url) || string.IsNullOrWhiteSpace(gitConfig.Branch))
	throw new InvalidDataException("Use an absolute, dedicated Git checkout");
var directory = Path.GetFullPath(Required("WorkingDirectory"));
var relative = Path.GetRelativePath(root, directory);
if (relative.StartsWith("..") || Path.IsPathRooted(relative)) throw new InvalidDataException("Invalid working directory");
var commands = new LocalCommands();
var git = new GitRepository(commands, Options.Create(gitConfig));
var files = new RepositoryFiles(commands, Options.Create(gitConfig),
	Options.Create(new PublishedFilesOptions { AnsibleDirectory = relative == "." ? "" : relative }));
// Without this section the pin alone decides and no change is described to the API.
var approval = config.GetSection(ApprovalOptions.SectionName).Get<ApprovalOptions>()?.Validate();
// Record a changed pin even when Git is unreachable. Removing the section cancels earlier approvals for good.
if (journal.ApprovedRevision(approved) != approved && approval is null) journal.Approve(approved, approved, "config");
var gate = approval is null ? null : new RevisionGate(journal, approval, approved, audience, async (known, head, token) =>
{
	// Cloning would check out the unapproved revision.
	if (!Directory.Exists(Path.Combine(root, ".git"))) return null;
	await git.FetchAsync(token);
	return await git.CompareAsync(known, head, approval.WatchedPaths, token);
}, TimeProvider.System);
var schedules = new ScheduleGate(journal, approval, config.GetSection("Schedules").Get<ScheduleProfile[]>() ?? [],
	new(config.GetSection("AllowedPlaybooks").Get<string[]>() ?? [], config.GetSection("AllowedLimits").Get<string[]>() ?? []),
	audience, TimeProvider.System);
var ansible = new AnsibleRebond(commands, Options.Create(new AnsibleOptions { WorkingDirectory = directory }));
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
using var signal = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM,
	ctx => { ctx.Cancel = true; shutdown.Cancel(); });
var ct = shutdown.Token;
var publications = new PublicationSchedule(TimeProvider.System);

async Task<string> SynchronizeAsync()
{
	var head = await git.GetRemoteRevisionAsync(ct);
	var pending = gate is null ? null : await gate.CheckAsync(head, ct);
	if (pending is not null || (gate is null && head != approved))
	{
		using var rejected = pending is null
			? await http.PostAsync("unapproved", null, ct)
			: await http.PostAsJsonAsync("pending", pending, ct);
		rejected.EnsureSuccessStatusCode();
		throw new UnapprovedRevisionException();
	}
	if (!Directory.Exists(Path.Combine(root, ".git")) || await git.GetLocalRevisionAsync(ct) != head)
		await git.SynchronizeAsync(ct);
	if (await git.GetLocalRevisionAsync(ct) != head || !await git.HasExpectedConfigurationAsync(ct) ||
	    await git.HasTrackedChangesAsync(ct)) throw new InvalidDataException("Checkout differs from origin");
	var status = await commands.ExecuteAsync($"git -C {AnsibleUi.Abstractions.PosixShell.Quote(root)} status --porcelain --ignored", ct);
	if (!status.Succeeded || status.StandardOutput.Length > 0) throw new InvalidDataException("Checkout contains unexpected files");
	return head;
}

async Task ApproveAsync()
{
	using var response = await http.PostAsync("proof", null, ct);
	response.EnsureSuccessStatusCode();
	if (response.StatusCode == HttpStatusCode.NoContent) return;
	var decided = gate?.IsPending == true;
	gate?.TryApprove((await response.Content.ReadFromJsonAsync<RevisionProof>(ct))!);
	// Publish the approved revision, or the reason of the refusal, without waiting for the next check.
	publications.RequestRefresh(force: decided);
}

async Task ChangeScheduleAsync()
{
	using var response = await http.PostAsync("schedule-change", null, ct);
	response.EnsureSuccessStatusCode();
	// The next tick of the scheduler reports the result.
	if (response.StatusCode != HttpStatusCode.NoContent)
		schedules.TryApply((await response.Content.ReadFromJsonAsync<SignedScheduleChange>(ct))!);
}

async Task<Publication> CollectAsync(string revision)
{
	var inventory = await ansible.GetInventoryAsync(ct);
	var facts = (await ansible.GetInventoryHostFactsAsync(ct)).ToDictionary(x => x.Name);
	var hosts = inventory.Hosts.Select(h =>
	{
		facts.TryGetValue(h.Name, out var f);
		return h with { Ip = f?.Ip, Os = f?.Os, OsFamily = f?.OsFamily, Uptime = f?.Uptime,
			Status = f?.Status ?? "unknown", Error = f?.Error, LastChecked = DateTimeOffset.UtcNow,
			Groups = inventory.Groups.Where(g => g.Hosts.Contains(h.Name)).Select(g => g.Name).ToArray() };
	}).ToList();
	var playbooks = (await ansible.ListPlaybooksAsync(ct)).Where(p =>
		(config.GetSection("AllowedPlaybooks").Get<string[]>() ?? []).Contains(p.Path)).ToList();
	var published = new List<RepositoryFile>();
	foreach (var path in await files.ListFilesAsync(revision, ct))
	{
		var file = await files.ReadFileAsync(revision, path, ct);
		published.Add(file.IsVault ? file with { Content = null } : file);
	}
	return new Publication(new(revision, playbooks, inventory with { Hosts = hosts }), published);
}

async Task PublishAsync(Publication publication)
{
	using var response = await http.PostAsJsonAsync("publish", publication, ct);
	response.EnsureSuccessStatusCode();
}

async Task<Receipt> SendAsync(Progress item)
{
	using var response = await http.PostAsJsonAsync("progress", item, ct);
	response.EnsureSuccessStatusCode();
	return (await response.Content.ReadFromJsonAsync<Receipt>(ct))!;
}

var progress = new ProgressDelivery(journal, SendAsync, TimeProvider.System);

async Task ExecuteAsync(Assignment assignment)
{
	var id = assignment.Id;
	if (!journal.Begin(id, assignment.Attempt))
	{
		await SendAsync(new(id, assignment.Attempt, 0, Abort: true));
		await Task.Delay(Random.Shared.Next(500, 1500), ct);
		return;
	}
	using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
	var sequence = 0;
	var size = 0;
	void Append(string line)
	{
		lock (journal)
		{
			if (size >= 2_000_000) return;
			size += line.Length;
			journal.Append(id, sequence, size >= 2_000_000 ? "[runner] Output truncated.\n" : line);
			sequence++;
		}
	}
	Task? delivery = null;
	var exit = -1;
	try
	{
		var manifest = assignment.Job.Verify(publicKey, id, audience, issuer, subject, DateTimeOffset.UtcNow, allowSchedules: true);
		var profile = manifest.ScheduleId is null ? null : schedules.Profiles.Single(p => p.Id == manifest.ScheduleId);
		async Task ValidateAsync()
		{
			if (await SynchronizeAsync() != manifest.Revision || manifest.Expires <= DateTimeOffset.UtcNow)
				throw new InvalidDataException("Stale revision or approval");
			profile?.Check(manifest, DateTimeOffset.UtcNow);
		}
		await ValidateAsync();
		var info = Execution.Prepare(manifest, config, directory);
		var receipt = await progress.StartAsync(id, assignment.Attempt, manifest.Expires, ValidateAsync, ct);
		if (!receipt.Started || receipt.Finished || receipt.Cancel)
		{
			await SendAsync(new(id, assignment.Attempt, 0, Abort: true));
			exit = -3;
		}
		else if (manifest.Expires <= DateTimeOffset.UtcNow) throw new InvalidDataException("Expired approval");
		else
		{
			profile?.Check(manifest, DateTimeOffset.UtcNow);
			using var timeout = new CancellationTokenSource();
			using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, timeout.Token);
			if (profile != null) timeout.CancelAfter(TimeSpan.FromMinutes(profile.TimeoutMinutes));
			delivery = progress.FlushAsync(cancel, ct);
			exit = await Execution.RunAsync(info, Append, execution.Token);
			if (exit == -2 && timeout.IsCancellationRequested && !cancel.IsCancellationRequested)
			{
				Append($"[runner] Schedule timed out after {profile!.TimeoutMinutes} minutes.\n");
				exit = -1;
			}
		}
	}
	catch (Microsoft.Data.Sqlite.SqliteException) { exit = -3; throw; }
	catch (Exception ex)
	{
		Append($"[runner] Execution refused or stopped ({ex.GetType().Name}).\n");
		if (ct.IsCancellationRequested) exit = -3;
	}
	finally
	{
		try { journal.Finish(id, ct.IsCancellationRequested ? -3 : exit); }
		catch { shutdown.Cancel(); throw; }
		finally
		{
			try { if (delivery != null) await delivery; }
			catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
		}
	}
	// Delivery only returns normally for a terminal receipt. Both output readers
	// have stopped and Finish is durable before we discard the buffered output.
	if (delivery?.IsCompletedSuccessfully == true) journal.Acknowledge(id);
	else await progress.FlushAsync(null, ct);
}

async Task HeartbeatAsync()
{
	using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
	try
	{
		do
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
			timeout.CancelAfter(TimeSpan.FromSeconds(10));
			try
			{
				using var response = await http.PostAsync("heartbeat", null, timeout.Token);
				response.EnsureSuccessStatusCode();
			}
			catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
			{
				Console.Error.WriteLine($"Heartbeat unavailable ({ex.GetType().Name}).");
			}
		} while (await timer.WaitForNextTickAsync(ct));
	}
	catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
}

var scheduler = new RunScheduler(() => schedules.State, audience, http, TimeProvider.System);
var heartbeat = HeartbeatAsync();
while (!ct.IsCancellationRequested)
{
	try
	{
		await progress.FlushAsync(null, ct);
		await publications.TryPublishAsync(SynchronizeAsync, CollectAsync, PublishAsync, ct);
		await scheduler.TickAsync(ct);
		using var response = await http.PostAsync("acquire", null, ct);
		if (response.StatusCode == HttpStatusCode.NoContent)
		{
			if (response.Headers.Contains("X-Approval")) await ApproveAsync();
			else if (response.Headers.Contains("X-Schedule-Change")) await ChangeScheduleAsync();
			else if (response.Headers.Contains("X-Refresh") && !publications.RequestRefresh())
				await Task.Delay(5000, ct);
			continue;
		}
		response.EnsureSuccessStatusCode();
		await ExecuteAsync((await response.Content.ReadFromJsonAsync<Assignment>(ct))!);
	}
	catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
	catch (Microsoft.Data.Sqlite.SqliteException) { throw; }
	catch (Exception ex)
	{
		Console.Error.WriteLine($"Runner unavailable ({ex.GetType().Name}): {ex.Message.Split('\n')[0]}");
		try { await Task.Delay(5000, ct); }
		catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
	}
}

await heartbeat;

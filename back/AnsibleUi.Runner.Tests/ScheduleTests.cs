using AnsibleUi.Abstractions.Models;
using System.Net;
using System.Net.Http.Json;
using Shouldly;
using Xunit;

namespace AnsibleUi.Runner.Tests;

public sealed class ScheduleTests
{
	private readonly ScheduleProfile _profile = new()
	{
		Id = "audit", Playbook = "audit.yml", Limit = "web",
		EveryHours = 2, OffsetMinutes = 5
	};

	private sealed class Clock : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddMinutes(5);
		public override DateTimeOffset GetUtcNow() => Now;
	}

	private sealed class Handler : HttpMessageHandler
	{
		public List<Guid> Requests { get; } = [];
		public List<ScheduleState> Reports { get; } = [];
		public HttpStatusCode ReportStatus { get; set; } = HttpStatusCode.OK;
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
		{
			if (request.RequestUri!.AbsolutePath == "/schedules")
			{
				Reports.Add((await request.Content!.ReadFromJsonAsync<ScheduleState>(ct))!);
				return new(ReportStatus);
			}
			Requests.Add((await request.Content!.ReadFromJsonAsync<ScheduleRequest>(ct))!.RunId);
			if (Requests.Count == 1) throw new HttpRequestException();
			return new(Requests.Count == 2 ? HttpStatusCode.NotFound : HttpStatusCode.NoContent);
		}
	}

	[Fact]
	public async Task Tick_survives_unavailable_replica_and_skips_old_slots()
	{
		var ct = TestContext.Current.CancellationToken;
		var clock = new Clock();
		using var handler = new Handler();
		using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
		var scheduler = new RunScheduler(() => new(1, [_profile]), "test", http, clock);
		for (var i = 0; i < 4; i++) await scheduler.TickAsync(ct);
		handler.Requests.Count.ShouldBe(3);
		handler.Requests.Distinct().Count().ShouldBe(1);
		clock.Now = clock.Now.AddHours(8).AddMinutes(30);
		await scheduler.TickAsync(ct);
		handler.Requests.Count.ShouldBe(3);
		clock.Now = clock.Now.AddMinutes(90);
		await scheduler.TickAsync(ct);
		handler.Requests.Count.ShouldBe(4);
		handler.Requests.Last().ShouldNotBe(handler.Requests.First());
	}

	[Fact]
	public async Task Changes_are_reported_before_the_new_schedule_is_submitted()
	{
		var ct = TestContext.Current.CancellationToken;
		var clock = new Clock();
		using var handler = new Handler { ReportStatus = HttpStatusCode.NotFound };
		using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
		var state = new ScheduleState(1, [_profile]);
		var scheduler = new RunScheduler(() => state, "test", http, clock);
		await scheduler.TickAsync(ct);
		handler.Requests.ShouldBeEmpty();

		handler.ReportStatus = HttpStatusCode.OK;
		for (var i = 0; i < 4; i++) await scheduler.TickAsync(ct);
		(handler.Reports.Count, handler.Requests.Count).ShouldBe((2, 3));

		state = new(2, []);
		await scheduler.TickAsync(ct);
		handler.Reports.Last().Version.ShouldBe(2);
		handler.Requests.Count.ShouldBe(3);
		clock.Now = clock.Now.AddMinutes(2);
		await scheduler.TickAsync(ct);
		handler.Reports.Count.ShouldBe(4);
	}

	[Fact]
	public void Only_current_slot_and_exact_local_settings_are_accepted()
	{
		var slot = DateTimeOffset.UnixEpoch.AddHours(2).AddMinutes(5);
		_profile.Validate();
		_profile.Slot(slot.AddTicks(-1)).ShouldBe(slot.AddHours(-2));
		var id = _profile.RunId("test", slot);
		var job = new Manifest(id, "test", "issuer", ScheduleProfile.ServiceSubject, new string('a', 40),
			_profile.Playbook, new() { Limit = "web" }, slot.AddHours(1), _profile.Id);
		_profile.Check(job, slot);
		_profile.Check(job, slot.AddMinutes(30).AddTicks(-1));
		Should.Throw<InvalidDataException>(() => _profile.Check(job, slot.AddMinutes(30)));
		Should.Throw<InvalidDataException>(() => _profile.Check(job, slot.AddHours(2)));
		Should.Throw<InvalidDataException>(() => _profile.Check(job with { Options = new() }, slot));
		Should.Throw<InvalidDataException>(() => (_profile with { TimeoutMinutes = 21 }).Check(job, slot));
		Should.Throw<InvalidDataException>(() => (_profile with { EveryHours = 0 }).Validate());
		Should.Throw<InvalidDataException>(() => (_profile with { OffsetMinutes = 120 }).Validate());
	}
}

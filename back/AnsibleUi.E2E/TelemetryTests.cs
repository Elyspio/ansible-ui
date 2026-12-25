using System.Collections.Concurrent;
using System.Diagnostics;
using AnsibleUi.ServiceDefaults;
using AnsibleUi.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace AnsibleUi.E2E;

public sealed class TelemetryTests(MongoCoordinationTests.MongoFixture mongo) : IClassFixture<MongoCoordinationTests.MongoFixture>
{
	[Fact]
	public async Task Api_traces_include_database_calls_and_mark_http_failures()
	{
		var ct = TestContext.Current.CancellationToken;
		var builder = WebApplication.CreateBuilder();
		builder.AddServiceDefaults();
		builder.Services.AddApiTelemetry();
		var spans = new CapturedSpans();
		builder.Services.AddOpenTelemetry().WithTracing(t => t.AddProcessor(spans));
		await using var app = builder.Build();
		app.Urls.Add("http://127.0.0.1:0");
		var collection = mongo.Client.GetDatabase("telemetry").GetCollection<BsonDocument>("runner_state");
		app.MapGet("/api/test/{status:int}", async (int status, CancellationToken token) =>
		{
			await collection.Find(new BsonDocument("_id", "current")).FirstOrDefaultAsync(token);
			return Results.StatusCode(status);
		});
		await app.StartAsync(ct);
		using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
		foreach (var status in new[] { 409, 500, 200, 304 })
		{
			using var response = await client.GetAsync($"/api/test/{status}", ct);
			((int)response.StatusCode).ShouldBe(status);
		}
		await app.StopAsync(ct);

		var requests = spans.Items.Where(a => a.Kind == ActivityKind.Server && a.DisplayName.Contains("/api/test/")).ToArray();
		requests.Length.ShouldBe(4);
		foreach (var request in requests)
		{
			var status = Convert.ToInt32(request.GetTagItem("http.response.status_code"));
			request.Status.ShouldBe(status >= 400 ? ActivityStatusCode.Error : ActivityStatusCode.Unset);
			var calls = spans.Items.Where(a => a.Source.Name == MongoTelemetry.ActivitySourceName && a.ParentSpanId == request.SpanId);
			calls.ShouldNotBeEmpty();
			foreach (var call in calls) call.GetTagItem("db.query.text").ShouldBeNull();
		}
	}

	private sealed class CapturedSpans : BaseProcessor<Activity>
	{
		public ConcurrentQueue<Activity> Items { get; } = new();
		public override void OnEnd(Activity data) => Items.Enqueue(data);
	}
}

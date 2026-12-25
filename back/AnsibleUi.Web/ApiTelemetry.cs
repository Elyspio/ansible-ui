using System.Diagnostics;
using MongoDB.Driver;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Trace;

namespace AnsibleUi.Web;

public static class ApiTelemetry
{
	public static void AddApiTelemetry(this IServiceCollection services)
	{
		services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(MongoTelemetry.ActivitySourceName));
		services.Configure<AspNetCoreTraceInstrumentationOptions>(options =>
		{
			// Server instrumentation leaves 4xx unset, including rejected publications and runs.
			options.EnrichWithHttpResponse = (activity, response) =>
			{
				if (response.StatusCode >= 400 && response.HttpContext.Request.Path.StartsWithSegments("/api"))
					activity.SetStatus(ActivityStatusCode.Error);
			};
		});
	}
}

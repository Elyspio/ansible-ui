using AnsibleUi.Abstractions.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace AnsibleUi.Sockets.Injections;

public static class SocketsModule
{
	public static IServiceCollection AddAnsibleUiSockets(this IServiceCollection services, IConfiguration config)
	{
		var signalR = services.AddSignalR();
		// Several API replicas: a Run executes on one of them while its watchers may be connected to
		// another, so every broadcast and group message goes through Redis. A connection string with
		// serviceName=<master> and Sentinel endpoints follows Sentinel failovers. Without one, single replica.
		var redis = config.GetConnectionString("Redis");
		if (!string.IsNullOrWhiteSpace(redis))
			signalR.AddStackExchangeRedis(redis, options =>
			{
				options.Configuration.ChannelPrefix = RedisChannel.Literal("ansible-ui");
				// Detect in seconds a Redis that vanished without closing its connections.
				options.Configuration.KeepAlive = 5;
				options.Configuration.AsyncTimeout = 2000;
				// SignalR subscribes once, on its first connection. Given one that is not established yet, the
				// instance would send but never receive; a failed connection is tried again by the next message.
				options.Configuration.AbortOnConnectFail = true;
			});
		services.AddSingleton<IRealtimeNotifier, RealtimeNotifier>();
		return services;
	}
}

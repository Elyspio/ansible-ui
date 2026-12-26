using System.Text.RegularExpressions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Adapters.MongoDB.Coordination;
using AnsibleUi.Adapters.MongoDB.Mongo;
using AnsibleUi.Adapters.MongoDB.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace AnsibleUi.Adapters.MongoDB.Injections;

public static class DbModule
{
	public static IServiceCollection AddAnsibleUiDb(this IServiceCollection services, IConfiguration config)
	{
		MongoMappings.Register();

		var conn = config.GetConnectionString("MongoDB") ?? "mongodb://localhost:27017";
		var url = MongoUrl.Create(conn);
		var dbName = !string.IsNullOrWhiteSpace(url.DatabaseName)
			? url.DatabaseName
			: config["Mongo:Database"] ?? "ansible-ui";

		services.AddSingleton<IMongoClient>(_ => new MongoClient(CreateSettings(conn)));
		services.AddSingleton(sp => sp.GetRequiredService<IMongoClient>().GetDatabase(dbName));

		services.AddSingleton<IRunRepository, RunRepository>();
		// Shared by every API replica: published repository state and cross-replica locks.
		services.AddSingleton<IRepositoryStateStore, RepositoryStateStore>();
		services.AddSingleton<IDistributedLock, MongoDistributedLock>();

		return services;
	}

	/// <summary>
	///     The driver waits forever for an answer by default: a primary cut from the network would hold requests
	///     until TCP gives up. A value in the connection string wins.
	/// </summary>
	public static MongoClientSettings CreateSettings(string connectionString)
	{
		var settings = MongoClientSettings.FromConnectionString(connectionString);
		if (!HasOption("socketTimeout")) settings.SocketTimeout = TimeSpan.FromSeconds(10);
		if (!HasOption("connectTimeout")) settings.ConnectTimeout = TimeSpan.FromSeconds(10);
		return settings;

		bool HasOption(string name) => Regex.IsMatch(connectionString, $"[?&;]{name}(MS)?=", RegexOptions.IgnoreCase);
	}
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Testcontainers.MongoDb;
using Testcontainers.Redis;

namespace AnsibleUi.E2E;

/// <summary>
///     MongoDB of one fixture: a container, or a local mongod with E2E_LOCAL_SERVERS=true. CI jobs have no Docker API.
/// </summary>
public sealed class TestMongo : IAsyncDisposable
{
	private readonly MongoDbContainer? _container = LocalServer.Enabled ? null : new MongoDbBuilder("mongo:8.0").Build();
	private LocalServer? _server;
	public string ConnectionString { get; private set; } = "";

	public async Task StartAsync()
	{
		if (_container is not null)
		{
			await _container.StartAsync();
			ConnectionString = _container.GetConnectionString();
			return;
		}
		_server = await LocalServer.StartAsync("mongod", (port, directory) =>
			["--port", $"{port}", "--bind_ip", "127.0.0.1", "--nounixsocket", "--dbpath", directory, "--logpath", Path.Combine(directory, "mongod.log"), "--wiredTigerCacheSizeGB", "0.3"]);
		ConnectionString = $"mongodb://127.0.0.1:{_server.Port}";
	}

	public async ValueTask DisposeAsync()
	{
		if (_container is not null) await _container.DisposeAsync();
		if (_server is not null) await _server.DisposeAsync();
	}
}

/// <summary>Redis of one fixture, started like <see cref="TestMongo" />. Paused, it keeps its connections but answers nothing.</summary>
public sealed class TestRedis : IAsyncDisposable
{
	private readonly RedisContainer? _container = LocalServer.Enabled ? null : new RedisBuilder("redis:8.2").Build();
	private LocalServer? _server;
	public string ConnectionString { get; private set; } = "";

	public async Task StartAsync()
	{
		if (_container is not null)
		{
			await _container.StartAsync();
			// Not readable while the container is paused.
			ConnectionString = _container.GetConnectionString();
			return;
		}
		_server = await LocalServer.StartAsync("redis-server", (port, directory) =>
			["--port", $"{port}", "--bind", "127.0.0.1", "--save", "", "--dir", directory, "--logfile", Path.Combine(directory, "redis.log")]);
		ConnectionString = $"127.0.0.1:{_server.Port}";
	}

	public Task PauseAsync(CancellationToken ct) => _container?.PauseAsync(ct) ?? _server!.SignalAsync("STOP", ct);

	public Task UnpauseAsync(CancellationToken ct) => _container?.UnpauseAsync(ct) ?? _server!.SignalAsync("CONT", ct);

	public async ValueTask DisposeAsync()
	{
		if (_container is not null) await _container.DisposeAsync();
		if (_server is not null) await _server.DisposeAsync();
	}
}

/// <summary>Server process on a free loopback port, with its own temporary directory.</summary>
internal sealed class LocalServer : IAsyncDisposable
{
	private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ansible-ui-e2e-");
	private readonly Process _process;

	private LocalServer(string command, Func<int, string, string[]> arguments)
	{
		Port = FreePort();
		_process = Process.Start(command, arguments(Port, _directory.FullName));
	}

	public static bool Enabled { get; } = Environment.GetEnvironmentVariable("E2E_LOCAL_SERVERS") == "true";
	public int Port { get; }

	public static async Task<LocalServer> StartAsync(string command, Func<int, string, string[]> arguments)
	{
		var server = new LocalServer(command, arguments);
		var elapsed = Stopwatch.StartNew();
		while (true)
		{
			try
			{
				using var client = new TcpClient();
				await client.ConnectAsync(IPAddress.Loopback, server.Port);
				return server;
			}
			catch (SocketException) when (!server._process.HasExited && elapsed.Elapsed < TimeSpan.FromSeconds(30))
			{
				await Task.Delay(100);
			}
			catch
			{
				await server.DisposeAsync();
				throw;
			}
		}
	}

	public async Task SignalAsync(string signal, CancellationToken ct)
	{
		using var kill = Process.Start("kill", [$"-{signal}", $"{_process.Id}"]);
		await kill.WaitForExitAsync(ct);
		kill.ExitCode.ShouldBe(0);
	}

	public static int FreePort()
	{
		using var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		return ((IPEndPoint)listener.LocalEndpoint).Port;
	}

	public async ValueTask DisposeAsync()
	{
		if (!_process.HasExited) _process.Kill();
		await _process.WaitForExitAsync();
		_process.Dispose();
		_directory.Delete(true);
	}
}

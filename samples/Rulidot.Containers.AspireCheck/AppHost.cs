// An AppHost that checks itself: it starts Redis, PostgreSQL, nginx, a process on the host and two containers that
// reach the others by name, on the container runtime DCP finds (the docker CLI, pointed at `rulic daemon`), checks
// each one, prints [check] lines and stops. It exits non-zero when a check fails.
//
//   rulic daemon &
//   export DOCKER_HOST=unix://$HOME/.local/share/rulidot/containers/run/docker.sock
//   export ASPIRE_CONTAINER_RUNTIME=docker ASPIRE_ENABLE_CONTAINER_TUNNEL=false
//   aspire run          # or: dotnet run -- --DcpPublisher:CliPath=<the Aspire CLI's dcp>
using System.Diagnostics;
using Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;

var stopwatch = Stopwatch.StartNew();
var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = args, DisableDashboard = true });

var cache = builder.AddRedis("cache").WithImageTag("7-alpine");
var postgres = builder.AddPostgres("pg").WithImageTag("17-alpine");
var database = postgres.AddDatabase("appdb");
var web = builder.AddContainer("web", "nginx", "alpine").WithHttpEndpoint(targetPort: 80, name: "http");

// A container that reaches Redis by its resource name (cache.dev.internal), as Aspire's containers do. Aspire serves
// Redis over TLS when a developer certificate exists (CACHE_URI is then rediss://), so redis-cli follows the URI.
builder.AddContainer("probe", "redis", "7-alpine")
    .WithReference(cache)
    .WaitFor(cache)
    .WithEntrypoint("sh")
    .WithArgs("-c", """
        case "$CACHE_URI" in rediss:*) tls="--tls --insecure" ;; *) tls="" ;; esac
        while true; do
          reply=$(redis-cli $tls -h "$CACHE_HOST" -p "$CACHE_PORT" -a "$CACHE_PASSWORD" --no-auth-warning ping 2>&1)
          echo "$CACHE_HOST: $reply"
          [ "$reply" = PONG ] && echo "reached $CACHE_HOST"
          sleep 2
        done
        """);

// A process on the host, and a container that calls it through host.docker.internal (the container tunnel is off).
var hostweb = builder.AddExecutable("hostweb", "sh", ".", "-c",
        "d=$(mktemp -d) && echo from-the-host > $d/index.html && exec python3 -m http.server $PORT --bind 127.0.0.1 -d $d")
    .WithHttpEndpoint(env: "PORT", name: "http");
builder.AddContainer("caller", "alpine", "latest")
    .WithEnvironment("HOSTWEB", hostweb.GetEndpoint("http"))
    .WaitFor(hostweb)
    .WithEntrypoint("sh")
    .WithArgs("-c", "echo \"calling $HOSTWEB\"; until wget -qO- $HOSTWEB/; do sleep 1; done; exec sleep 3600");

await using var app = builder.Build();
await app.StartAsync();
var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));

foreach (string name in (string[])["cache", "pg", "appdb", "web", "probe", "hostweb", "caller"])
{
    await notifications.WaitForResourceAsync(name, KnownResourceStates.Running, timeout.Token);
    Check($"{name} running");
}
await notifications.WaitForResourceHealthyAsync("cache", timeout.Token);
await notifications.WaitForResourceHealthyAsync("appdb", timeout.Token);
Check("cache and appdb healthy");

string redisConnection = (await cache.Resource.ConnectionStringExpression.GetValueAsync(timeout.Token))!;
await using (var redis = await ConnectionMultiplexer.ConnectAsync(redisConnection))
{
    await redis.GetDatabase().StringSetAsync("k", "v42");
    string? value = await redis.GetDatabase().StringGetAsync("k");
    Check($"redis: k = {value}", value == "v42");
}

string postgresConnection = (await database.Resource.ConnectionStringExpression.GetValueAsync(timeout.Token))!;
await using (var connection = new NpgsqlConnection(postgresConnection))
{
    await connection.OpenAsync(timeout.Token);
    await using var command = new NpgsqlCommand("select current_database() || ' ' || version()", connection);
    string version = (string)(await command.ExecuteScalarAsync(timeout.Token))!;
    Check($"postgres: {version[..Math.Min(version.Length, 48)]}", version.StartsWith("appdb PostgreSQL 17"));
}

using (var http = new HttpClient())
{
    string url = web.GetEndpoint("http").Url;
    string page = await http.GetStringAsync(url, timeout.Token);
    Check($"web at {url}", page.Contains("Welcome to nginx"));
}

// What the containers saw, read through the docker CLI as DCP reads it.
await WaitForLogAsync("probe", "reached cache.dev.internal");
await WaitForLogAsync("caller", "from-the-host");
Console.WriteLine(await DockerAsync("""ps --filter label=com.microsoft.developer.usvc-dev.group-version --format "{{.Names}}\t{{.Networks}}\t{{.Ports}}" """));

Check("done");
await app.StopAsync();

void Check(string what, bool passed = true)
{
    Console.WriteLine($"[check] {what} ({stopwatch.Elapsed.TotalSeconds:F1}s)");
    if (!passed) throw new InvalidOperationException($"Check failed: {what}");
}

async Task WaitForLogAsync(string resource, string text)
{
    string log = "";
    for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(60); await Task.Delay(1000, timeout.Token))
    {
        string id = (await DockerAsync($"ps -q --filter name={resource}-")).Trim();
        log = id.Length > 0 ? await DockerAsync($"logs {id}") : "(no container)";
        if (log.Contains(text))
        {
            Check($"{resource} logged \"{text}\"");
            return;
        }
    }
    Console.WriteLine(log);
    Check($"{resource} logged \"{text}\"", passed: false);
}

async Task<string> DockerAsync(string arguments)
{
    using var docker = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
    Task<string> error = docker.StandardError.ReadToEndAsync(timeout.Token);
    string output = await docker.StandardOutput.ReadToEndAsync(timeout.Token);
    await docker.WaitForExitAsync(timeout.Token);
    return output + await error;
}

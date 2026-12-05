// A minimal ASP.NET Core app (Kestrel) for the guest: the integration tests reach it from the host through a
// forwarded port. ASPNETCORE_URLS chooses where it listens (http://127.0.0.1:5000 by default).
using System.Runtime.InteropServices;

var started = DateTime.UtcNow;
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
if (string.IsNullOrEmpty(builder.Configuration["urls"])) builder.WebHost.UseUrls("http://127.0.0.1:5000");
var app = builder.Build();

app.MapGet("/", () => $"Hello from ASP.NET Core on {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.RuntimeIdentifier})\n");
app.MapPost("/echo", async (HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body);
    string body = await reader.ReadToEndAsync();
    return Results.Text($"{body.Length}:{new string([.. body.Reverse()])}");
});
app.MapGet("/sum/{n:int}", (int n) => Results.Json(new SumResult(n, Enumerable.Range(1, n).Sum(x => (long)x))));
app.MapPost("/quit", (IHostApplicationLifetime life) =>
{
    life.StopApplication();
    return "bye\n";
});
app.Lifetime.ApplicationStarted.Register(() =>
    Console.WriteLine($"listening on {string.Join(", ", app.Urls)} after {(DateTime.UtcNow - started).TotalMilliseconds:F0} ms"));
app.Run();

internal sealed record SumResult(int N, long Sum);

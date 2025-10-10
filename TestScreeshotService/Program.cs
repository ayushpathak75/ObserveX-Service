using Serilog;
using Microsoft.Extensions.Hosting;
using TestScreeshotService;

var builder = Host.CreateApplicationBuilder(args);

// bootstrap Serilog from appsettings.json
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .CreateLogger();

builder.Logging.ClearProviders();
builder.Logging.AddSerilog();

builder.Services.AddHostedService<ScreenshotWorker>();

// Optional: enable only if you WILL install as a Windows Service
// builder.Host.UseWindowsService();

var host = builder.Build();
try
{
    Log.Information("Starting");
    await host.RunAsync();
}
finally
{
    Log.Information("Stopping");
    Log.CloseAndFlush();
}

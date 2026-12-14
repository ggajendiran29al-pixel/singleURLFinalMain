using System.Linq;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Isolated worker entry point (.NET 10). Replaces the in-process host startup.
var host = new HostBuilder()
    // ASP.NET Core integration keeps the webhook's HttpRequest / IActionResult signature
    .ConfigureFunctionsWebApplication()
    .ConfigureServices(services =>
    {
        // Adaptive sampling is on by default and silently drops trace lines: a UAT run
        // announced 6 assets but logged only 4 and lost its closing lines, which made a
        // skipped step indistinguishable from a dropped log. Volume here is low, so keep
        // every line.
        services.AddApplicationInsightsTelemetryWorkerService(options =>
            options.EnableAdaptiveSampling = false);
        services.ConfigureFunctionsApplicationInsights();
    })
    .ConfigureLogging(logging =>
    {
        // In the isolated model host.json no longer filters logs written by this code.
        // The Application Insights provider adds a default rule that keeps only Warning
        // and above, which would drop every Information line this app relies on for
        // diagnosis (job owner resolution, claims, build marker). Remove that rule so
        // Information from our code reaches Application Insights.
        logging.Services.Configure<LoggerFilterOptions>(options =>
        {
            LoggerFilterRule defaultRule = options.Rules.FirstOrDefault(rule =>
                rule.ProviderName ==
                "Microsoft.Extensions.Logging.ApplicationInsights.ApplicationInsightsLoggerProvider");

            if (defaultRule != null)
                options.Rules.Remove(defaultRule);
        });
    })
    .Build();

host.Run();

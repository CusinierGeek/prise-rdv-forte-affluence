using Rentree.Core;

// Azure worker: consumes the Service Bus queue (per-interviewer sessions), drains the outbox and schedules
// reconciliations. Deployed as a separate Container App, scaled by KEDA on queue length:
// a spike of Outlook writes never affects the candidate API's latency.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddRentreeCore(builder.Configuration);
builder.Services.AddRentreeWorkers(builder.Configuration);
builder.Build().Run();

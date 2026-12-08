using Rentree.Core;

// Worker Azure : consomme la file Service Bus (sessions par intervieweur), vide l'outbox et planifie
// les réconciliations. Déployé comme Container App distincte, mise à l'échelle par KEDA selon la
// longueur de la file : un pic d'écritures Outlook n'affecte jamais la latence de l'API candidate.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddRentreeCore(builder.Configuration);
builder.Services.AddRentreeWorkers(builder.Configuration);
builder.Build().Run();

using BuildingBlocks.Observability;
using Search.Application;
using Search.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// No public endpoints yet: authentication and Swagger come with the search API (F04 section 4).
builder.AddObservability("search");
builder.Services.AddSearchApplication();
builder.Services.AddSearchInfrastructure(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));

var app = builder.Build();

app.UseExceptionHandler();
app.MapObservability();

app.Run();

public partial class Program;

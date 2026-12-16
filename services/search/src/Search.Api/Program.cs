using BuildingBlocks.Observability;
using Microsoft.OpenApi.Models;
using Search.Api;
using Search.Application;
using Search.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.AddObservability("search");
builder.Services.AddSearchApplication();
builder.Services.AddSearchInfrastructure(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new OpenApiInfo { Title = "Search API", Version = "v1" }));

var app = builder.Build();

app.UseExceptionHandler();
app.UseSwagger();
app.UseSwaggerUI();

app.MapObservability();
app.MapSearchEndpoints(); // public and anonymous: the gateway adds no authentication to /api/v1/search/**

app.Run();

public partial class Program;

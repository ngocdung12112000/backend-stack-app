using System.Text.Json.Serialization;
using BuildingBlocks.Observability;
using BuildingBlocks.Security;
using Inventory.Api;
using Inventory.Application;
using Inventory.Infrastructure;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

builder.AddObservability("inventory");
builder.Services.AddJwtValidation(builder.Configuration);
builder.Services.AddInventoryInfrastructure(builder.Configuration);
builder.Services.AddInventoryApplication();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddGrpc();
// Enums travel as their names. Both option types are needed: minimal APIs serialize with one, Swagger reads the other.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new OpenApiInfo { Title = "Inventory API", Version = "v1" });
    o.CustomSchemaIds(t => t.Name.Split('`')[0] + string.Join("", t.GenericTypeArguments.Select(a => a.Name)));
});
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));

var app = builder.Build();

// `dotnet Inventory.Api.dll migrate` applies EF migrations (the Kubernetes migration Job).
if (args.FirstOrDefault() == "migrate")
{
    await Inventory.Infrastructure.DependencyInjection.MigrateAsync(app.Services);
    return;
}

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
    await Inventory.Infrastructure.DependencyInjection.MigrateAsync(app.Services);

app.UseExceptionHandler();
app.UseSwagger();
app.UseSwaggerUI();
app.UseAuthentication();
app.UseAuthorization();

app.MapObservability();
app.MapInventoryEndpoints();
app.MapGrpcService<InventoryGrpcService>();

app.Run();

public partial class Program;

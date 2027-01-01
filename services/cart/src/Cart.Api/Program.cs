using System.Text.Json.Serialization;
using BuildingBlocks.Observability;
using BuildingBlocks.Security;
using Cart.Api;
using Cart.Application;
using Cart.Infrastructure;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

builder.AddObservability("cart", CartMetrics.MeterName);
builder.Services.AddJwtValidation(builder.Configuration);
builder.Services.AddCartInfrastructure(builder.Configuration);
builder.Services.AddCartApplication();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
// Enums travel as their names. Both option types are needed: minimal APIs serialize with one, Swagger reads the other.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new OpenApiInfo { Title = "Cart API", Version = "v1" });
    o.CustomSchemaIds(t => t.Name.Split('`')[0] + string.Join("", t.GenericTypeArguments.Select(a => a.Name)));
});
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));

var app = builder.Build();

app.UseExceptionHandler();
app.UseSwagger();
app.UseSwaggerUI();
app.UseAuthentication();
app.UseAuthorization();

app.MapObservability();
app.MapCartEndpoints();

app.Run();

public partial class Program;

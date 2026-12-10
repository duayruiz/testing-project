var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

// APP_VERSION is set by the deploy step to the image tag. Anything else is a local run.
app.MapGet("/version", () =>
{
    var version = Environment.GetEnvironmentVariable("APP_VERSION");
    return string.IsNullOrWhiteSpace(version) ? "dev" : version;
});

app.Run();

// lets the test project reference Program through WebApplicationFactory
public partial class Program { }

class   Ugly {public int X;}

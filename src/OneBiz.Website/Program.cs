var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddOrchardCms();

var app = builder.Build();

app.MapDefaultEndpoints();
app.UseOrchardCore();

app.Run();

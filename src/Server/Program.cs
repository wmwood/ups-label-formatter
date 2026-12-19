var builder = WebApplication.CreateBuilder(args);
// The batch slice registers its services and the three processing slices here.
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok" }));
// The batch slice maps upload, status, clear and download endpoints here.
app.Run();

public partial class Program;

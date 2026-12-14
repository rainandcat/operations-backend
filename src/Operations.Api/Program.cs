using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Operations.Data;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddCheck<DatabaseReady>("operations");
builder.Services.AddDbContext<OperationsDb>(options =>
    options.UseSqlServer(OperationsDb.ConnectionString(builder.Configuration)));
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
var auth = builder.Services.AddAuthentication();
foreach (var scheme in new[] { "client", "manager" })
{
    auth.AddCookie(scheme, options =>
    {
        options.Cookie.Name = "__Host-operations-" + scheme;
        options.Cookie.Path = "/";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.Events.OnRedirectToLogin = ctx => Error(401, "UNAUTHORIZED").ExecuteAsync(ctx.HttpContext);
        options.Events.OnRedirectToAccessDenied = ctx => Error(403, "FORBIDDEN").ExecuteAsync(ctx.HttpContext);
    });
}
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("client", p => p.AddAuthenticationSchemes("client").RequireRole("member"))
    .AddPolicy("manager", p => p.AddAuthenticationSchemes("manager").RequireRole("operator", "reviewer"))
    .AddPolicy("review_cases", p => p.AddAuthenticationSchemes("manager").RequireRole("reviewer"));
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.Name = "__Host-operations-csrf";
    options.Cookie.Path = "/";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
if (args is ["--migrate"] or ["--seed"] or ["--migration-script"])
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<OperationsDb>();
    if (args[0] == "--migrate") await db.Database.MigrateAsync();
    else if (args[0] == "--seed")
        await DemoSeed.Run(db, scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>(), app.Configuration);
    else Console.Write(db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent));
    return;
}
var forwarding = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto };
foreach (var proxy in app.Configuration.GetSection("Operations:TrustedProxies").GetChildren())
{
    if (!IPAddress.TryParse(proxy.Value, out var address))
        throw new InvalidOperationException("Operations:TrustedProxies entries must be IP addresses.");
    forwarding.KnownProxies.Add(address);
}
app.UseForwardedHeaders(forwarding);
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.UseExceptionHandler(handler => handler.Run(ctx => Error(500, "UNAVAILABLE").ExecuteAsync(ctx)));
app.UseStatusCodePages(async page =>
{
    var status = page.HttpContext.Response.StatusCode;
    await Error(status, status == 400 ? "VALIDATION_ERROR" : "UNAVAILABLE").ExecuteAsync(page.HttpContext);
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready");
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "Operations v1"));
}

var client = app.MapGroup("/api/v1/client").RequireAuthorization("client");
var manager = app.MapGroup("/api/v1/manager").RequireAuthorization("manager");
MapSession(client, "client");
MapSession(manager, "manager");
Reads.Map(client, manager);

manager.MapPost("/reviews/{id}/decision", async (string id, Decision body, HttpContext context,
    IAntiforgery csrf, OperationsDb db, CancellationToken ct) =>
{
    if (!await csrf.IsRequestValidAsync(context)) return Error(400, "VALIDATION_ERROR");
    var status = body.Value switch
    {
        "approve" => "approved", "request_info" => "needs_info", "reject" => "rejected", _ => null
    };
    if (status is null) return Error(400, "VALIDATION_ERROR");

    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    var now = DateTimeOffset.UtcNow;
    var reviewer = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
    var changed = await db.ReviewCases.Where(r => r.Id == id && r.Status == "pending").ExecuteUpdateAsync(
        setters => setters.SetProperty(r => r.Status, status)
            .SetProperty(r => r.ReviewerId, reviewer).SetProperty(r => r.ReviewedAt, now), ct);
    if (changed == 0)
        return await db.ReviewCases.AnyAsync(r => r.Id == id, ct)
            ? Error(409, "CONFLICT") : Error(404, "NOT_FOUND");

    var eventId = Guid.NewGuid();
    db.OutboxEvents.Add(new OutboxEvent
    {
        Id = eventId, ReviewCaseId = id, Kind = ReviewDecided.Kind, CreatedAt = now
    });
    var row = await db.ReviewCases.SingleAsync(r => r.Id == id, ct);
    var outcome = status switch
    {
        "approved" => "approved",
        "needs_info" => "returned for additional information",
        _ => "rejected"
    };
    db.Notifications.Add(new Notification($"N-{eventId:N}", row.CustomerId, "account",
        "Review decision", $"Your case {row.Id} was {outcome}.", now, null));
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
    app.Logger.LogInformation("Committed review {CaseId} as {Status} with event {EventId}", id, status, eventId);
    return Reads.Ok(Reads.Review(row), now);
}).RequireAuthorization("review_cases");
await app.RunAsync();

static IResult Error(int status, string code) => Results.Json(new { code }, statusCode: status);

static void MapSession(RouteGroupBuilder area, string scheme)
{
    var session = area.MapGroup("/session");
    session.MapGet("/antiforgery", async (HttpContext context, IAntiforgery csrf) =>
    {
        var authentication = await context.AuthenticateAsync(scheme);
        if (authentication.Succeeded) context.User = authentication.Principal!;
        return Reads.Ok(new { token = csrf.GetAndStoreTokens(context).RequestToken });
    }).AllowAnonymous();

    session.MapPost("", async (HttpContext context, LoginRequest request, IAntiforgery csrf,
        OperationsDb db, IPasswordHasher<User> hasher, CancellationToken ct) =>
    {
        var authentication = await context.AuthenticateAsync(scheme);
        if (authentication.Succeeded) context.User = authentication.Principal!;
        if (!await csrf.IsRequestValidAsync(context) || string.IsNullOrWhiteSpace(request.Login) ||
            request.Login.Length > 256 || string.IsNullOrEmpty(request.Password) || request.Password.Length > 512)
            return Error(400, "VALIDATION_ERROR");

        var login = request.Login.Trim().ToUpperInvariant();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Login == login &&
            (scheme == "client" ? u.Role == "member" : u.Role == "operator" || u.Role == "reviewer"), ct);
        if (user is null || hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password)
            == PasswordVerificationResult.Failed)
            return Error(401, "UNAUTHORIZED");

        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, user.Id), new Claim(ClaimTypes.Name, user.DisplayName),
            new Claim(ClaimTypes.Role, user.Role)], scheme));
        await context.SignInAsync(scheme, principal);
        return await Reads.Session(principal, scheme, db, ct);
    }).AllowAnonymous().RequireRateLimiting("login");

    session.MapGet("", (HttpContext context, OperationsDb db, CancellationToken ct) =>
    {
        return Reads.Session(context.User, scheme, db, ct);
    });
    session.MapDelete("", async (HttpContext context, IAntiforgery csrf) =>
    {
        if (!await csrf.IsRequestValidAsync(context)) return Error(400, "VALIDATION_ERROR");
        await context.SignOutAsync(scheme);
        return Results.NoContent();
    });
}

sealed record LoginRequest(string Login, string Password);
sealed record Decision([property: System.Text.Json.Serialization.JsonPropertyName("decision")] string Value);

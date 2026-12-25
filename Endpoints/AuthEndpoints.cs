using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;
using YuSwitch.Services;

namespace YuSwitch.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/client/auth");
        g.MapPost("/register", Register);
        g.MapPost("/login", Login);
        g.MapPost("/logout", Logout);
        g.MapGet("/me", Me);
        g.MapGet("/credits", Credits);
        g.MapPost("/api-keys", CreateKey);
        app.MapGet("/client/account", Me);
        app.MapGet("/client/usage-logs", UsageLogs);
        app.MapGet("/client/models", Models);
        return app;
    }

    private static async Task<IResult> Register(RegisterBody body, UserService users, CancellationToken ct)
    {
        try { var u = await users.RegisterAsync(body.Email, body.Password, ct); return Results.Created("/auth/me", new { id = u.Id, email = u.Email }); }
        catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
    }
    private static async Task<IResult> Login(LoginBody body, UserService users, HttpContext ctx, CancellationToken ct)
    {
        var result = await users.LoginAsync(body.Email, body.Password, ctx.Connection.RemoteIpAddress?.ToString(), ct);
        if (result is null) return Results.Unauthorized();
        ctx.Response.Cookies.Append("ys_session", result.Value.Token, new CookieOptions { HttpOnly = true, Secure = ctx.Request.IsHttps, SameSite = SameSiteMode.Lax, Expires = DateTimeOffset.UtcNow.AddDays(30) });
        return Results.Ok(new { user = new { id = result.Value.User.Id, email = result.Value.User.Email }, expiresIn = 2592000 });
    }
    private static async Task<IResult> Logout(UserService users, HttpContext ctx, CancellationToken ct)
    { await users.RevokeAsync(ctx.Request.Cookies["ys_session"], ct); ctx.Response.Cookies.Delete("ys_session"); return Results.NoContent(); }
    private static async Task<IResult> Me(UserService users, HttpContext ctx, CancellationToken ct)
    { var u = await Current(users, ctx, ct); return u is null ? Results.Unauthorized() : Results.Ok(new { id = u.Id, email = u.Email, username = u.Username, balance = u.Balance, totalSpent = u.TotalSpent, status = u.Status, emailVerified = u.EmailVerified }); }
    private static async Task<IResult> Credits(UserService users, IDbContextFactory<AppDbContext> dbf, HttpContext ctx, CancellationToken ct)
    { var u = await Current(users, ctx, ct); if (u is null) return Results.Unauthorized(); await using var db = await dbf.CreateDbContextAsync(ct); var rows = await db.CreditLedger.Where(x => x.UserId == u.Id).OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(ct); return Results.Ok(new { balanceCents = rows.Sum(x => x.AmountCents), entries = rows }); }
    private static async Task<IResult> CreateKey(UserService users, IDbContextFactory<AppDbContext> dbf, HttpContext ctx, CancellationToken ct)
    { var u = await Current(users, ctx, ct); if (u is null) return Results.Unauthorized(); await using var db = await dbf.CreateDbContextAsync(ct); var raw = "sk-user-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(); var k = new ApiKeyEntity { Name = u.Email, KeyValue = raw, UserId = u.Id, Enabled = true }; db.ApiKeys.Add(k); await db.SaveChangesAsync(ct); return Results.Ok(new { id = k.Id, key = raw }); }
    private static async Task<UserEntity?> Current(UserService users, HttpContext ctx, CancellationToken ct) => await users.ResolveAsync(ctx.Request.Cookies["ys_session"] ?? ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase), ct);
    private sealed record RegisterBody(string Email, string Password);
    private sealed record LoginBody(string Email, string Password);
    private static async Task<IResult> UsageLogs(UserService users, IDbContextFactory<AppDbContext> dbf, HttpContext ctx, int limit = 50, int offset = 0, CancellationToken ct = default)
    { var u = await Current(users, ctx, ct); if (u is null) return Results.Unauthorized(); limit = Math.Clamp(limit, 1, 100); await using var db = await dbf.CreateDbContextAsync(ct); var q = db.UsageLogs.AsNoTracking().Where(x => x.UserId == u.Id); var total = await q.CountAsync(ct); var rows = await q.OrderByDescending(x => x.Timestamp).Skip(Math.Max(0, offset)).Take(limit).Select(x => new { x.Timestamp, x.Model, x.PromptTokens, x.CompletionTokens, x.TotalTokens, x.Cost, x.Success, x.StatusCode, x.BillingStatus }).ToListAsync(ct); return Results.Ok(new { total, items = rows }); }
    private static async Task<IResult> Models(ConfigService config)
    { var items = config.Snapshot.Models.Where(x => x.Enabled).GroupBy(x => x.ModelName, StringComparer.OrdinalIgnoreCase).Select(g => { var x = g.First(); return new { id = x.ModelName, inputPricePer1M = x.InputPricePer1M, outputPricePer1M = x.OutputPricePer1M, cacheReadPricePer1M = x.CacheReadPricePer1M, currency = x.Currency, vision = x.SupportsVision, tools = x.SupportsTools, reasoning = x.SupportsReasoning, embeddings = x.SupportsEmbeddings }; }); return Results.Ok(new { data = items }); }
}

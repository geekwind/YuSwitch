using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.FileProviders;
using YuSwitch.Components.Public;
using YuSwitch.Services;

namespace YuSwitch.Endpoints;

internal static class PortalEndpoints
{
    private const string Cookie = "ys_session";

    public static void MapPortal(this IEndpointRouteBuilder app)
    {
        var assets = new ManifestEmbeddedFileProvider(typeof(PortalEndpoints).Assembly, "portal");
        IResult Asset(HttpContext ctx, string file)
        {
            if (file.IndexOfAny(['/', '\\']) >= 0) return Results.NotFound();
            var mime = Path.GetExtension(file) switch
            {
                ".js" or ".mjs" => "text/javascript",
                ".wasm" => "application/wasm",
                ".dat" => "application/octet-stream",
                ".json" => "application/json",
                _ => null
            };
            if (mime is null) return Results.NotFound();
            var path = "_framework/" + file;
            var asset = assets.GetFileInfo(path);
            if (!asset.Exists) return Results.NotFound();
            ctx.Response.Headers.Vary = "Accept-Encoding";
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            if (ctx.Request.GetTypedHeaders().AcceptEncoding?.Any(x =>
                x.Value.Equals("br", StringComparison.OrdinalIgnoreCase) && x.Quality != 0) == true
                && assets.GetFileInfo(path + ".br") is { Exists: true } compressed)
            {
                ctx.Response.Headers.ContentEncoding = "br";
                asset = compressed;
            }
            return Results.Stream(asset.CreateReadStream(), mime);
        }
        app.MapGet("/portal/_framework/{file}", Asset);
        app.MapGet("/portal/_content/AntDesign/{file}", Asset);

        async Task<IResult> Page(HttpContext ctx, UserService users, AppSettingsService settings, CancellationToken ct)
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var user = await users.ResolveAsync(ctx.Request.Cookies[Cookie], ct);
            if (user is null)
                return LoginPageResult(settings, ctx.Request.Path.StartsWithSegments("/portal/register"));
            return Results.Stream(assets.GetFileInfo("index.html").CreateReadStream(), "text/html; charset=utf-8");
        }

        app.MapGet("/portal", Page);
        app.MapGet("/portal/{**slug}", Page);
        app.MapPost("/portal/login", Submit);
        app.MapPost("/portal/register", Submit);
    }

    private static IResult LoginPageResult(AppSettingsService settings, bool signup, string? error = null) =>
        new RazorComponentResult<LoginPage>(new { Brand = settings.AppName, Alternate = signup, Error = error });

    private static async Task<IResult> Submit(HttpContext ctx, UserService users, AppSettingsService settings,
        IAntiforgery antiforgery, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!ctx.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(ctx))
            return Results.BadRequest("登录表单已失效，请刷新页面重试。");

        var signup = ctx.Request.Path.StartsWithSegments("/portal/register");
        var form = await ctx.Request.ReadFormAsync(ct);
        var account = form["account"].ToString().Trim();
        var password = form["password"].ToString();
        if (signup)
        {
            try { await users.RegisterAsync(account, password, ct); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return LoginPageResult(settings, true, ex.Message);
            }
        }

        var login = await users.LoginAsync(account, password, ctx.Connection.RemoteIpAddress?.ToString(), ct);
        if (login is null) return LoginPageResult(settings, false, "账号或密码错误，或账号已停用。");
        SetSession(ctx, login.Value.Token);
        return Results.Redirect("/portal");
    }

    internal static void SetSession(HttpContext ctx, string token) =>
        ctx.Response.Cookies.Append(Cookie, token, new CookieOptions
        {
            HttpOnly = true, Secure = ctx.Request.IsHttps, SameSite = SameSiteMode.Lax,
            Path = "/", Expires = DateTimeOffset.UtcNow.AddDays(30)
        });
}

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YuSwitch.Services;

namespace YuSwitch.Middleware;

/// <summary>
/// Guards the whole management surface — /admin/*, the Blazor UI pages and the
/// /_blazor circuit — against remote access. Gateway API paths (/v1 etc.) are
/// exempt (ApiKeyAuthMiddleware owns those) and so is /health.
///
/// - Loopback requests always pass: the zero-friction single-user desktop
///   experience. This also covers the server's own Blazor-circuit HttpClient,
///   which calls /admin back over localhost.
/// - Remote requests with no admin token configured are rejected (fail
///   closed) with a hint to set a token from localhost first.
/// - Remote requests with a token configured must present it via the
///   X-Admin-Token header, Authorization: Bearer, ?admin_token= query, or the
///   eg_admin cookie. The query form is a one-shot bootstrap that plants the
///   cookie, so browser navigation and the SignalR circuit then carry it.
///
/// Deliberately lightweight — a shared secret for a single-user tool, not
/// multi-user auth. Public exposure should still sit behind a TLS proxy.
/// </summary>
public class AdminAuthMiddleware
{
    public const string CookieName = "eg_admin";
    public const string SessionCookieName = "eg_admin_session";
    public const string HeaderName = "X-Admin-Token";
    public const string SessionHeaderName = "X-Admin-Session";
    public const string QueryName = "admin_token";

    private readonly RequestDelegate _next;
    private readonly AppSettingsService _settings;
    private readonly UserService? _users;

    public AdminAuthMiddleware(RequestDelegate next, AppSettingsService settings, UserService? users = null)
    {
        _next = next; _settings = settings; _users = users;
    }

    private UserService? ResolveUserService(HttpContext ctx) =>
        _users ?? ctx.RequestServices?.GetService<UserService>();

    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "";

        // Cross-site guard (drive-by localhost / CSRF). A page open in the
        // operator's browser on ANOTHER origin must never reach the admin
        // surface — even though its requests come from loopback (the browser
        // is local, so the loopback bypass below would otherwise wave them
        // through). Browsers mark such requests Sec-Fetch-Site: cross-site;
        // older ones send an Origin whose host differs from ours. Requests
        // with neither header (curl, scripts, same-origin navigation) pass.
        if (IsCrossSiteBrowserRequest(ctx))
        {
            await Reject(ctx, 403, path, "已拒绝跨站请求：管理界面不接受来自其他网站的浏览器请求。");
            return;
        }

        // Dedicated admin login/logout handlers (must run after cross-site guard).
        if (path.Equals("/admin/login", StringComparison.OrdinalIgnoreCase))
        {
            if (HttpMethods.IsPost(ctx.Request.Method))
            {
                await HandleAdminLoginPost(ctx);
                return;
            }
            await ServeAdminLoginPage(ctx, 200, null);
            return;
        }
        if (path.Equals("/admin/logout", StringComparison.OrdinalIgnoreCase))
        {
            var users = ResolveUserService(ctx);
            var sessTok = ctx.Request.Cookies[SessionCookieName] ?? ctx.Request.Headers[SessionHeaderName].FirstOrDefault();
            if (users is not null && !string.IsNullOrWhiteSpace(sessTok))
                await users.RevokeAsync(sessTok, ctx.RequestAborted);
            ctx.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });
            ctx.Response.Cookies.Delete(SessionCookieName, new CookieOptions { Path = "/" });
            if (HttpMethods.IsPost(ctx.Request.Method))
            {
                ctx.Response.StatusCode = 204;
                return;
            }
            ctx.Response.Redirect("/admin/login");
            return;
        }

        // Gateway API and health probes are not admin surface.
        if (IsExemptPath(path)) { await _next(ctx); return; }

        // Loopback = the local user (or the server calling itself). Zero friction.
        if (IsLoopback(ctx)) { await _next(ctx); return; }

        var userSvc = ResolveUserService(ctx);
        var hasAdminUser = userSvc is not null && await userSvc.HasActiveAdminAsync(ctx.RequestAborted);
        var token = _settings.AdminToken;
        if (!hasAdminUser && string.IsNullOrEmpty(token))
        {
            await Reject(ctx, 403, path,
                "远程访问已禁用：请先在本机创建管理员账号，或在「设置」中配置管理令牌 (admin token)。");
            return;
        }

        // 1. Account + password session auth (primary)
        var sessionTok = ctx.Request.Headers[SessionHeaderName].FirstOrDefault()
            ?? ctx.Request.Cookies[SessionCookieName];
        if (userSvc is not null && !string.IsNullOrWhiteSpace(sessionTok))
        {
            var adminUser = await userSvc.ResolveAsync(sessionTok, ctx.RequestAborted);
            if (adminUser is { Enabled: true, Status: "active", IsAdmin: true })
            {
                ctx.Items["AdminUser"] = adminUser;
                await _next(ctx);
                return;
            }
        }

        // 2. Fallback admin token auth (automated scripts / API callers)
        var supplied = ctx.Request.Headers[HeaderName].FirstOrDefault()
            ?? BearerToken(ctx.Request.Headers.Authorization.ToString())
            ?? (ctx.Request.Query.TryGetValue(QueryName, out var q) ? q.ToString() : null)
            ?? ctx.Request.Cookies[CookieName];

        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(supplied) || !FixedTimeEquals(supplied, token))
        {
            if (!path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith("/_blazor", StringComparison.OrdinalIgnoreCase))
            {
                var errMsg = (!string.IsNullOrEmpty(supplied) || !string.IsNullOrEmpty(sessionTok))
                    ? "登录已失效或凭据不正确，请重新登录。"
                    : null;
                await ServeAdminLoginPage(ctx, 401, errMsg);
                return;
            }
            await Reject(ctx, 401, path,
                "需要管理员登录：请先登录管理员账号，或携带 X-Admin-Token 请求头。");
            return;
        }

        // Valid token via query → plant the cookie so subsequent navigation and
        // the SignalR circuit authenticate without the query string.
        if (ctx.Request.Query.ContainsKey(QueryName) && ctx.Request.Cookies[CookieName] != supplied)
        {
            ctx.Response.Cookies.Append(CookieName, supplied, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                // HTTPS (TLS-terminating proxy) → Secure; plain HTTP dev → omit
                // or the browser would drop the cookie entirely.
                Secure = ctx.Request.IsHttps,
            });
        }

        await _next(ctx);
    }

    // /v1*, /chat/completions, /messages, /responses are the gateway data
    // plane (ApiKeyAuthMiddleware gates them); /health serves probes;
    // /portal* and /client/* serve the client self-service portal.
    private static bool IsExemptPath(string path) =>
        path.Equals("/portal", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/portal/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/client/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/auth", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/v2/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/v1beta/", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/rerank", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/chat/completions", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/messages", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/responses", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/health", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoopback(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip &&
        (IPAddress.IsLoopback(ip) || (ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4())));

    /// <summary>True for browser requests initiated by a different site:
    /// Sec-Fetch-Site: cross-site (all modern browsers), or an Origin header
    /// whose host:port isn't the request's own Host. "same-site"/"same-origin"
    /// and header-less requests (curl, scripts) are not browser cross-site.</summary>
    private static bool IsCrossSiteBrowserRequest(HttpContext ctx)
    {
        if (ctx.Request.Headers.TryGetValue("Sec-Fetch-Site", out var sfs) &&
            sfs.ToString().Equals("cross-site", StringComparison.OrdinalIgnoreCase))
            return true;

        var origin = ctx.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return false;
        return Uri.TryCreate(origin, UriKind.Absolute, out var o)
            && !string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    private static string? BearerToken(string auth) =>
        auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? auth["Bearer ".Length..].Trim()
            : null;

    /// <summary>Constant-time comparison so the token can't be guessed byte-by-byte.</summary>
    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private async Task HandleAdminLoginPost(HttpContext ctx)
    {
        var userSvc = ResolveUserService(ctx);
        var hasAdminUser = userSvc is not null && await userSvc.HasActiveAdminAsync(ctx.RequestAborted);
        var configuredToken = _settings.AdminToken;
        if (!hasAdminUser && string.IsNullOrEmpty(configuredToken))
        {
            await Reject(ctx, 403, ctx.Request.Path.Value ?? "/admin/login",
                "远程访问已禁用：请先在本机创建管理员账号，或在「设置」中配置管理令牌 (admin token)。");
            return;
        }

        string account = "", password = "", suppliedToken = "";
        if (ctx.Request.HasFormContentType)
        {
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            account = form["account"].ToString().Trim();
            if (string.IsNullOrEmpty(account)) account = form["username"].ToString().Trim();
            password = form["password"].ToString();
            suppliedToken = form["token"].ToString().Trim();
        }
        else
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var r = doc.RootElement;
                if (r.TryGetProperty("account", out var aEl) && aEl.ValueKind == JsonValueKind.String) account = aEl.GetString()?.Trim() ?? "";
                if (string.IsNullOrEmpty(account) && r.TryGetProperty("username", out var uEl) && uEl.ValueKind == JsonValueKind.String) account = uEl.GetString()?.Trim() ?? "";
                if (string.IsNullOrEmpty(account) && r.TryGetProperty("email", out var eEl) && eEl.ValueKind == JsonValueKind.String) account = eEl.GetString()?.Trim() ?? "";
                if (r.TryGetProperty("password", out var pEl) && pEl.ValueKind == JsonValueKind.String) password = pEl.GetString() ?? "";
                if (r.TryGetProperty("token", out var tEl) && tEl.ValueKind == JsonValueKind.String) suppliedToken = tEl.GetString()?.Trim() ?? "";
            }
            catch { }
        }

        // Mode A: Account + Password login (primary)
        if (!string.IsNullOrEmpty(account) || !string.IsNullOrEmpty(password))
        {
            if (userSvc is null || string.IsNullOrEmpty(account) || string.IsNullOrEmpty(password))
            {
                if (ctx.Request.HasFormContentType)
                    await ServeAdminLoginPage(ctx, 401, "请输入管理员账号和密码。");
                else
                    await Reject(ctx, 401, "/admin/login", "请输入管理员账号和密码");
                return;
            }

            var ip = ctx.Connection.RemoteIpAddress?.ToString();
            var loginRes = await userSvc.LoginAsync(account, password, ip, ctx.RequestAborted);
            if (loginRes is null)
            {
                if (ctx.Request.HasFormContentType)
                    await ServeAdminLoginPage(ctx, 401, "账号或密码错误，或账号已停用。");
                else
                    await Reject(ctx, 401, "/admin/login", "账号或密码错误，或账号已停用");
                return;
            }
            var (adminUser, sessToken) = loginRes.Value;
            if (!adminUser.IsAdmin || adminUser.Status != "active")
            {
                await userSvc.RevokeAsync(sessToken, ctx.RequestAborted);
                var msg = adminUser.IsAdmin ? "该管理员账号当前非 active 状态。" : "该账号为普通用户，不具备管理权限（请前往 /portal 登录）。";
                if (ctx.Request.HasFormContentType)
                    await ServeAdminLoginPage(ctx, 403, msg);
                else
                    await Reject(ctx, 403, "/admin/login", msg);
                return;
            }

            ctx.Response.Cookies.Append(SessionCookieName, sessToken, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                Expires = DateTimeOffset.UtcNow.AddDays(30),
                Secure = ctx.Request.IsHttps,
            });
            if (ctx.Request.HasFormContentType)
            {
                ctx.Response.Redirect("/");
            }
            else
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    ok = true,
                    user = new { id = adminUser.Id, email = adminUser.Email, username = adminUser.Username, role = adminUser.Role },
                }));
            }
            return;
        }

        // Mode B: Admin Token login (compatibility fallback for automation / legacy token)
        if (string.IsNullOrEmpty(configuredToken) || string.IsNullOrEmpty(suppliedToken) || !FixedTimeEquals(suppliedToken, configuredToken))
        {
            if (ctx.Request.HasFormContentType)
                await ServeAdminLoginPage(ctx, 401, "账号密码或管理令牌错误，请重试。");
            else
                await Reject(ctx, 401, "/admin/login", "管理凭据错误");
            return;
        }

        ctx.Response.Cookies.Append(CookieName, suppliedToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Secure = ctx.Request.IsHttps,
        });

        if (ctx.Request.HasFormContentType)
        {
            ctx.Response.Redirect("/");
        }
        else
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"ok\":true}");
        }
    }

    private async Task ServeAdminLoginPage(HttpContext ctx, int status, string? error)
    {
        var userSvc = ResolveUserService(ctx);
        var hasAdminUser = userSvc is not null && await userSvc.HasActiveAdminAsync(ctx.RequestAborted);
        var tokenConfigured = !string.IsNullOrEmpty(_settings.AdminToken);

        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        var appName = WebUtility.HtmlEncode(_settings.AppName);
        var errBlock = string.IsNullOrEmpty(error)
            ? ""
            : $"<div class=\"err\">{WebUtility.HtmlEncode(error)}</div>";

        var accountForm = hasAdminUser
            ? "<form method=\"post\" action=\"/admin/login\" id=\"accForm\">" +
              "<label for=\"acc\">管理员账号（用户名 / 邮箱）</label>" +
              "<input id=\"acc\" name=\"account\" type=\"text\" placeholder=\"admin 或 admin@yuswitch.local\" autocomplete=\"username\" autofocus required />" +
              "<label for=\"pwd\">登录密码</label>" +
              "<input id=\"pwd\" name=\"password\" type=\"password\" placeholder=\"输入密码\" autocomplete=\"current-password\" required />" +
              "<button type=\"submit\">账号密码登录</button>" +
              "</form>"
            : "";

        var tokenForm = tokenConfigured
            ? (hasAdminUser
                ? "<details class=\"alt\"><summary>使用管理令牌 (Admin Token) 登录</summary>" +
                  "<form method=\"post\" action=\"/admin/login\" style=\"margin-top:12px\">" +
                  "<label for=\"tok\">管理员令牌 (Admin Token)</label>" +
                  "<input id=\"tok\" name=\"token\" type=\"password\" placeholder=\"输入管理令牌\" required />" +
                  "<button type=\"submit\" class=\"btn-sec\">令牌登录</button>" +
                  "</form></details>"
                : "<form method=\"post\" action=\"/admin/login\">" +
                  "<label for=\"tok\">管理员令牌 (Admin Token)</label>" +
                  "<input id=\"tok\" name=\"token\" type=\"password\" placeholder=\"输入管理令牌\" autofocus required />" +
                  "<button type=\"submit\">登录管理后台</button>" +
                  "</form>")
            : "";

        var formOrNotice = (!hasAdminUser && !tokenConfigured)
            ? "<div class=\"err\">尚未配置管理员账号或管理令牌，请先在本机访问控制台。</div>"
            : accountForm + tokenForm;

        await ctx.Response.WriteAsync(
            "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">" +
            $"<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>{appName} · 管理员登录</title>" +
            "<style>" +
            "body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#0d1117;color:#e6edf3;font-family:system-ui,-apple-system,sans-serif;padding:20px}" +
            ".card{width:100%;max-width:410px;background:#161b22;border:1px solid #30363d;border-radius:12px;padding:28px;box-sizing:border-box}" +
            "h1{margin:0 0 6px;font-size:20px}p.sub{margin:0 0 20px;color:#8b949e;font-size:13px}" +
            "label{display:block;font-size:13px;color:#8b949e;margin-bottom:6px}" +
            "input{width:100%;box-sizing:border-box;padding:10px 12px;border-radius:8px;border:1px solid #30363d;background:#0d1117;color:#e6edf3;font-size:14px;margin-bottom:14px}" +
            "input:focus{outline:none;border-color:#58a6ff}" +
            "button{width:100%;padding:10px;border:0;border-radius:8px;background:#2563eb;color:#fff;font-size:14px;font-weight:600;cursor:pointer}" +
            "button:hover{background:#1d4ed8}" +
            "button.btn-sec{background:#21262d;border:1px solid #30363d;color:#e6edf3}button.btn-sec:hover{background:#30363d}" +
            ".alt{margin-top:16px;padding-top:12px;border-top:1px dashed #30363d;font-size:12.5px;color:#8b949e}.alt summary{cursor:pointer}" +
            ".err{background:#451a1d;border:1px solid #8e2a30;color:#fca5a5;padding:9px 12px;border-radius:8px;font-size:13px;margin-bottom:14px}" +
            ".foot{margin-top:18px;padding-top:14px;border-top:1px solid #30363d;display:flex;justify-content:space-between;font-size:12.5px;color:#8b949e}" +
            ".foot a{color:#58a6ff;text-decoration:none}.foot a:hover{text-decoration:underline}" +
            "</style></head><body><div class=\"card\">" +
            $"<h1>{appName}</h1><p class=\"sub\">管理员控制台登录</p>" +
            errBlock + formOrNotice +
            "<div class=\"foot\"><span>普通用户？</span><a href=\"/portal\">前往用户自助门户 →</a></div>" +
            "</div></body></html>");
    }

    private static async Task Reject(HttpContext ctx, int status, string path, string message)
    {
        ctx.Response.StatusCode = status;
        if (path.StartsWith("/admin"))
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error = message }));
        }
        else
        {
            // Browser navigation → a minimal readable page instead of raw JSON.
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(
                $"<!doctype html><html><head><meta charset=\"utf-8\"><title>YuSwitch</title></head>" +
                $"<body style=\"font-family:system-ui;max-width:40em;margin:4em auto;line-height:1.6\">" +
                $"<h2>访问受限</h2><p>{WebUtility.HtmlEncode(message)}</p></body></html>");
        }
    }
}


namespace YuSwitch.Endpoints;

internal static class PortalHtml
{
    // The portal uses the client cookie only. Do not grant it a Blazor admin circuit.
    public static string Page(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = context.Request.Cookies.ContainsKey("ys_session") ? "yes" : "no";
        return $$"""
            <!doctype html>
            <html lang="zh-CN">
            <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <title>用户门户 · YuSwitch</title>
                <link rel="stylesheet" href="/js/public.css">
                <link rel="stylesheet" href="/table-headers.css?v=1">
                <script defer src="/js/public.js"></script>
            </head>
            <body>
                <main id="public-root" data-page="portal" data-session="{{session}}">
                    <noscript>请启用 JavaScript 以使用用户门户。</noscript>
                </main>
            </body>
            </html>
            """;
    }
}

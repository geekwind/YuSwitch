using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Http;

namespace Portal;

public record PortalAction(HttpMethod Method, string Path, HttpContent? Body, string Success);

internal sealed class ClientApi(HttpClient http, NavigationManager nav)
{
    public int? UserId { get; set; }

    public async Task<T> Get<T>(string path, JsonTypeInfo<T> type, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await Send(request, ct);
        return await response.Content.ReadFromJsonAsync(type, ct)
            ?? throw new InvalidDataException("服务返回了无效数据");
    }

    public async Task Write(HttpMethod method, string path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        using var response = await Send(request, CancellationToken.None);
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct)
    {
        // If another tab changed the cookie, do not act on the newly signed-in account.
        if (UserId is int id)
            request.Headers.Add("X-Portal-User", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.SetBrowserRequestCache(BrowserRequestCache.NoStore);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.SameOrigin);
        var response = await http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                nav.NavigateTo("/portal", forceLoad: true, replace: true);
                throw new InvalidOperationException("登录已失效，请重新登录");
            }
            string? error = null;
            try { error = (await response.Content.ReadFromJsonAsync(PortalJson.Default.ApiError, ct))?.Error; }
            catch (JsonException) { }
            throw new InvalidOperationException(error ?? $"请求失败 (HTTP {(int)response.StatusCode})");
        }
    }
}

internal static class Display
{
    public static string Money(decimal? value, string unit = "¥") =>
        value.HasValue ? unit + value.Value.ToString("#,##0.00########", System.Globalization.CultureInfo.InvariantCulture) : "不限";
    public static string Date(DateTime time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public static string ErrorText(Exception ex) => ex is InvalidOperationException ? ex.Message : "网络或数据异常，请重试";
}

using Microsoft.AspNetCore.Authentication.Cookies;

namespace VTT.Services;

/// <summary>Mã phiên riêng của từng tab trình duyệt (lấy từ ?t=..., header X-VTT-Tab hoặc Referer).</summary>
public static class TabSession
{
    public const string Key = "VTT.Tab";
    public static string Get(HttpContext? ctx) => ctx?.Items[Key] as string ?? "x";
}

/// <summary>
/// Đặt tên cookie đăng nhập theo từng tab (VTT.Auth.{tab}) nên mỗi tab có phiên đăng nhập độc lập:
/// đăng nhập/đăng xuất ở tab này không ảnh hưởng tab khác, mỗi tab có thể dùng một tài khoản riêng.
/// </summary>
public class TabCookieManager : ICookieManager
{
    private readonly ChunkingCookieManager _inner = new();
    private static string K(HttpContext c, string key) => $"{key}.{TabSession.Get(c)}";

    public string? GetRequestCookie(HttpContext context, string key) => _inner.GetRequestCookie(context, K(context, key));
    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options) =>
        _inner.AppendResponseCookie(context, K(context, key), value, options);
    public void DeleteCookie(HttpContext context, string key, CookieOptions options) =>
        _inner.DeleteCookie(context, K(context, key), options);
}

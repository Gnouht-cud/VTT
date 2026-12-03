using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using VTT.Data;
using VTT.Models;
using VTT.Services;

var builder = WebApplication.CreateBuilder(args);

// Mỗi tab đăng nhập có một cookie riêng (VTT.Auth.{tab}); trình duyệt gửi TẤT CẢ cookie này trong mỗi
// request. Nâng giới hạn tổng kích thước header (mặc định 32 KB) để dùng được nhiều tab/tài khoản cùng lúc.
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestHeadersTotalSize = 128 * 1024);

builder.Services.AddControllersWithViews();
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<WorkspaceContext>();
// LocalDB: không bật EnableRetryOnFailure vì AccountController.Register
// đang dùng transaction tường minh. Hai cơ chế này không tương thích
// nếu transaction không được chạy bên trong execution strategy.
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Home/AccessDenied";
        options.Cookie.Name = "VTT.Auth";
        options.CookieManager = new TabCookieManager();   // mỗi tab một phiên đăng nhập riêng
        options.Cookie.HttpOnly = true;
        options.Cookie.IsEssential = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        // Mỗi request đều kiểm tra phiên đăng nhập còn khớp với tài khoản trong CSDL.
        // Nếu CSDL bị khôi phục/tạo lại làm mã người dùng trỏ sang người khác, cookie cũ bị từ chối
        // thay vì âm thầm chạy bằng tài khoản khác.
        options.Events.OnValidatePrincipal = async context =>
        {
            var idText = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            var email = context.Principal?.FindFirstValue(ClaimTypes.Email);
            var valid = false;
            if (int.TryParse(idText, out var uid) && !string.IsNullOrEmpty(email))
            {
                var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                valid = await db.Users.AsNoTracking().AnyAsync(u => u.Id == uid && u.Email == email);
            }
            if (!valid)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; }
            context.Response.Redirect(context.RedirectUri); return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; }
            context.Response.Redirect(context.RedirectUri); return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization(options =>
    options.FallbackPolicy = options.DefaultPolicy);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Giới hạn THEO TỪNG ĐỊA CHỈ IP (trước đây là giới hạn chung 10 lượt/phút cho cả server nên
    // chỉ cần đăng nhập 11 tài khoản trong 1 phút ở nhiều tab là bị chặn 429).
    // 60 lượt/phút/IP đủ cho nhiều tab/tài khoản dùng thử mà vẫn chặn được dò mật khẩu hàng loạt.
    options.AddPolicy("auth", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();

// Phiên theo tab: mã tab nằm trong URL (?t=...). Link/chuyển hướng không mang mã thì lấy từ header hoặc Referer.
app.Use(async (ctx, next) =>
{
    static string? Pick(string? v) => v != null && Regex.IsMatch(v, "^[a-f0-9]{8,32}$") ? v : null;

    var fromQuery = Pick(ctx.Request.Query["t"].ToString());
    var tid = fromQuery ?? Pick(ctx.Request.Headers["X-VTT-Tab"].ToString());
    if (tid == null && Uri.TryCreate(ctx.Request.Headers.Referer.ToString(), UriKind.Absolute, out var rf) &&
        string.Equals(rf.Host, ctx.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
        tid = Pick(QueryHelpers.ParseQuery(rf.Query)["t"].ToString());

    var isPage = HttpMethods.IsGet(ctx.Request.Method) &&
                 !ctx.Request.Path.StartsWithSegments("/api") &&
                 !Path.HasExtension(ctx.Request.Path.Value ?? "");
    if (isPage && fromQuery == null)
    {
        tid ??= Guid.NewGuid().ToString("N")[..12];
        ctx.Response.Redirect(QueryHelpers.AddQueryString(
            ctx.Request.PathBase + ctx.Request.Path + ctx.Request.QueryString, "t", tid));
        return;
    }

    ctx.Items[TabSession.Key] = tid ?? "x";
    if (tid != null)
    {
        ctx.Response.OnStarting(() =>
        {
            var code = ctx.Response.StatusCode;
            var loc = ctx.Response.Headers.Location.ToString();
            if (code is >= 300 and < 400 && !string.IsNullOrEmpty(loc) && !Regex.IsMatch(loc, @"[?&]t="))
            {
                var local = (loc.StartsWith('/') && !loc.StartsWith("//")) ||
                    (Uri.TryCreate(loc, UriKind.Absolute, out var u) &&
                     string.Equals(u.Host, ctx.Request.Host.Host, StringComparison.OrdinalIgnoreCase));
                if (local) ctx.Response.Headers.Location = QueryHelpers.AddQueryString(loc, "t", tid);
            }
            return Task.CompletedTask;
        });
    }
    await next();
});

app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();

// Chống "đổi tài khoản âm thầm": trang web gửi kèm mã người dùng mà nó đang hiển thị (X-VTT-User).
// Nếu cookie hiện tại đã thuộc tài khoản khác (đăng nhập ở tab khác), từ chối để trang tự tải lại,
// tránh việc đồng bộ/ghi dữ liệu bằng tài khoản không phải người dùng đang nhìn thấy trên màn hình.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api") &&
        ctx.Request.Headers.TryGetValue("X-VTT-User", out var expected) &&
        ctx.User.Identity?.IsAuthenticated == true &&
        ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) != expected.ToString())
    {
        ctx.Response.StatusCode = StatusCodes.Status409Conflict;
        await ctx.Response.WriteAsJsonAsync(new
        {
            code = "account_changed",
            message = "Tài khoản đăng nhập đã thay đổi ở tab khác. Trang sẽ được tải lại."
        });
        return;
    }
    await next();
});

app.UseAuthorization();

app.MapControllerRoute(name: "default", pattern: "{controller=Boards}/{action=Index}/{id?}");

// Apply checked-in EF Core migrations. No demo accounts or fake business records are inserted.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
}

app.Run();

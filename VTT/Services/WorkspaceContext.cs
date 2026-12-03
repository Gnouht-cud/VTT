using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using VTT.Data;
using VTT.Models;

namespace VTT.Services;

/// <summary>
/// Xác định "không gian làm việc hiện tại" của người dùng đang đăng nhập.
/// - Vai trò (Admin/Member) được tính THEO TỪNG không gian làm việc, không còn nằm trong cookie đăng nhập.
/// - Lựa chọn không gian được lưu ở cookie riêng, gắn với mã người dùng nên đổi tài khoản
///   trên cùng trình duyệt sẽ không dùng nhầm lựa chọn của tài khoản trước.
/// - Mỗi lần đọc đều kiểm tra lại tư cách thành viên trong CSDL.
/// </summary>
public class WorkspaceContext
{
    private const string CookieBase = "VTT.Workspace";
    private string CookieName => $"{CookieBase}.{TabSession.Get(Http)}";

    private readonly AppDbContext _db;
    private readonly IHttpContextAccessor _http;

    private bool _loaded;
    private Workspace? _current;
    private string _role = "Member";
    private List<Workspace>? _mine;
    private int? _forcedId;   // lựa chọn vừa đặt trong chính request này (cookie mới chưa đọc lại được)

    public WorkspaceContext(AppDbContext db, IHttpContextAccessor http)
    { _db = db; _http = http; }

    private HttpContext? Http => _http.HttpContext;

    public int UserId => int.TryParse(
        Http?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : 0;

    public bool IsAuthenticated => Http?.User.Identity?.IsAuthenticated == true && UserId != 0;

    /// <summary>Tạo không gian riêng cho người dùng nếu họ chưa sở hữu không gian nào.</summary>
    public async Task EnsurePersonalWorkspaceAsync(int userId)
    {
        if (userId == 0) return;
        if (await _db.Workspaces.AnyAsync(w => w.OwnerId == userId)) return;

        var fullName = await _db.Users.Where(u => u.Id == userId).Select(u => u.FullName).FirstOrDefaultAsync();
        if (fullName == null) return;

        var ws = new Workspace { Name = $"Không gian của {fullName}", OwnerId = userId };
        ws.Members.Add(new WorkspaceMember { UserId = userId, Role = "Admin" });
        _db.Workspaces.Add(ws);
        await _db.SaveChangesAsync();
        _loaded = false; _mine = null;
    }

    /// <summary>Các không gian mà người dùng là thành viên (không gian do mình sở hữu xếp trước).</summary>
    public async Task<List<Workspace>> MineAsync()
    {
        if (_mine != null) return _mine;
        var me = UserId;
        if (me == 0) return _mine = new();
        _mine = await _db.Workspaces
            .Where(w => w.Members.Any(m => m.UserId == me))
            .OrderByDescending(w => w.OwnerId == me).ThenBy(w => w.Id)
            .ToListAsync();
        return _mine;
    }

    private async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        var me = UserId;
        if (me == 0) return;

        var mine = await MineAsync();
        if (mine.Count == 0)
        {
            await EnsurePersonalWorkspaceAsync(me);
            mine = await MineAsync();
        }

        Workspace? chosen = null;
        if (_forcedId.HasValue)
            chosen = mine.FirstOrDefault(w => w.Id == _forcedId.Value);
        if (chosen == null)
        {
            var raw = Http?.Request.Cookies[CookieName];
            var parts = raw?.Split(':');
            if (parts is { Length: 2 } && int.TryParse(parts[0], out var cu) && cu == me &&
                int.TryParse(parts[1], out var wsId))
                chosen = mine.FirstOrDefault(w => w.Id == wsId);
        }

        chosen ??= mine.FirstOrDefault();
        if (chosen == null) return;

        _current = await _db.Workspaces.Include(w => w.Owner).FirstAsync(w => w.Id == chosen.Id);
        _role = await _db.WorkspaceMembers
            .Where(m => m.WorkspaceId == chosen.Id && m.UserId == me)
            .Select(m => m.Role).FirstOrDefaultAsync() ?? "Member";
    }

    public async Task<Workspace?> CurrentAsync() { await LoadAsync(); return _current; }
    public async Task<string> RoleAsync() { await LoadAsync(); return _role; }
    public async Task<bool> IsAdminAsync() => await RoleAsync() == "Admin";

    /// <summary>Chuyển không gian đang làm việc. Chỉ thành công nếu người dùng là thành viên.</summary>
    public async Task<bool> SwitchAsync(int workspaceId)
    {
        var me = UserId;
        if (me == 0 || Http == null) return false;
        if (!await _db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == workspaceId && m.UserId == me))
            return false;
        Remember(workspaceId);
        _forcedId = workspaceId;
        _loaded = false; _current = null;
        return true;
    }

    public void Remember(int workspaceId) => Remember(UserId, workspaceId);

    /// <summary>Dùng khi vừa đăng nhập/đăng ký: request hiện tại chưa mang danh tính mới nên phải truyền mã người dùng.</summary>
    public void Remember(int userId, int workspaceId)
    {
        Http?.Response.Cookies.Append(CookieName, $"{userId}:{workspaceId}", new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            Secure = true,
            Expires = DateTimeOffset.UtcNow.AddDays(30)
        });
    }

    public void Forget() => Http?.Response.Cookies.Delete(CookieName);

    /// <summary>Người dùng có đang là thành viên của không gian chứa bảng này không.</summary>
    public Task<bool> CanAccessBoardAsync(int boardId, int userId) =>
        _db.Boards.AnyAsync(b => b.Id == boardId && b.Workspace!.Members.Any(m => m.UserId == userId));
}

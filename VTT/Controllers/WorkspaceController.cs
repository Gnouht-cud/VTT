using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VTT.Data;
using VTT.Models;
using VTT.Services;

namespace VTT.Controllers;

[Authorize]
public class WorkspaceController : Controller
{
    private readonly AppDbContext _db;
    private readonly WorkspaceContext _ws;

    public WorkspaceController(AppDbContext db, WorkspaceContext ws) { _db = db; _ws = ws; }

    // Vai trò Admin được xét THEO KHÔNG GIAN ĐANG CHỌN (không còn dùng vai trò toàn cục trong cookie).
    private async Task<bool> RequireAdminAsync() => await _ws.IsAdminAsync();

    [HttpGet]
    public async Task<IActionResult> Members()
    {
        var ws = await _ws.CurrentAsync();
        if (ws == null) return NotFound("Không tìm thấy không gian làm việc.");

        var members = await _db.WorkspaceMembers
            .Where(m => m.WorkspaceId == ws.Id)
            .Include(m => m.User)
            .OrderBy(m => m.Role == "Admin" ? 0 : 1)
            .ThenBy(m => m.JoinedAt)
            .ToListAsync();

        ViewBag.Workspace = ws;
        ViewBag.IsAdmin = await _ws.IsAdminAsync();
        return View(members);
    }

    /// <summary>Tạo một không gian làm việc mới; người tạo là chủ sở hữu và quản trị viên duy nhất cho tới khi mời thêm.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(string name, string? description)
    {
        var me = _ws.UserId;
        if (me == 0) return Challenge();

        name = (name ?? "").Trim();
        if (name.Length == 0 || name.Length > 100)
        {
            TempData["Error"] = "Tên không gian làm việc phải từ 1 đến 100 ký tự.";
            return RedirectToAction("Index", "Boards");
        }

        var ws = new Workspace
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            OwnerId = me
        };
        ws.Members.Add(new WorkspaceMember { UserId = me, Role = "Admin" });
        _db.Workspaces.Add(ws);
        await _db.SaveChangesAsync();

        await _ws.SwitchAsync(ws.Id);
        TempData["Success"] = $"Đã tạo không gian làm việc \"{ws.Name}\". Chỉ những người bạn mời mới nhìn thấy các bảng trong đây.";
        return RedirectToAction("Index", "Boards");
    }

    /// <summary>Chuyển sang không gian khác của chính mình. Không phải thành viên thì bị từ chối.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Switch(int id)
    {
        if (!await _ws.SwitchAsync(id))
        {
            TempData["Error"] = "Bạn không phải là thành viên của không gian làm việc này.";
        }
        return RedirectToAction("Index", "Boards");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Invite(string emailOrUsername, string role = "Member")
    {
        var ws = await _ws.CurrentAsync();
        if (ws == null) return NotFound();
        if (!await RequireAdminAsync()) return Forbid();

        if (string.IsNullOrWhiteSpace(emailOrUsername))
        {
            TempData["Error"] = "Vui lòng nhập Email hoặc Tên người dùng.";
            return RedirectToAction(nameof(Members));
        }

        var normalized = emailOrUsername.Trim().ToLowerInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(u =>
            u.Email.ToLower() == normalized || u.UserName.ToLower() == normalized);

        if (user == null)
        {
            TempData["Error"] = $"Không tìm thấy người dùng với tài khoản '{emailOrUsername}'.";
            return RedirectToAction(nameof(Members));
        }

        var isAlreadyMember = await _db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == ws.Id && m.UserId == user.Id);
        if (isAlreadyMember)
        {
            TempData["Error"] = "Người dùng này đã là thành viên của Không gian làm việc.";
            return RedirectToAction(nameof(Members));
        }

        _db.WorkspaceMembers.Add(new WorkspaceMember
        {
            WorkspaceId = ws.Id,
            UserId = user.Id,
            Role = role == "Admin" ? "Admin" : "Member",
            JoinedAt = DateTime.UtcNow
        });

        await _db.SaveChangesAsync();
        TempData["Success"] = $"Đã thêm thành viên '{user.FullName}' ({user.Email}) thành công!";
        return RedirectToAction(nameof(Members));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateRole(int userId, string role)
    {
        var ws = await _ws.CurrentAsync();
        if (ws == null) return NotFound();
        if (!await RequireAdminAsync()) return Forbid();

        if (ws.OwnerId == userId)
        {
            TempData["Error"] = "Không thể đổi vai trò của chủ sở hữu không gian làm việc.";
            return RedirectToAction(nameof(Members));
        }

        var member = await _db.WorkspaceMembers.FirstOrDefaultAsync(m => m.WorkspaceId == ws.Id && m.UserId == userId);
        if (member == null) return NotFound();

        member.Role = role == "Admin" ? "Admin" : "Member";
        await _db.SaveChangesAsync();

        TempData["Success"] = "Đã cập nhật vai trò thành viên thành công!";
        return RedirectToAction(nameof(Members));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveMember(int userId)
    {
        var ws = await _ws.CurrentAsync();
        if (ws == null) return NotFound();
        if (!await RequireAdminAsync()) return Forbid();

        if (ws.OwnerId == userId)
        {
            TempData["Error"] = "Không thể xóa người sáng lập / chủ sở hữu không gian làm việc.";
            return RedirectToAction(nameof(Members));
        }

        var member = await _db.WorkspaceMembers.FirstOrDefaultAsync(m => m.WorkspaceId == ws.Id && m.UserId == userId);
        if (member != null)
        {
            _db.WorkspaceMembers.Remove(member);
            // Gỡ luôn khỏi các bảng và thẻ của không gian này để không còn quyền truy cập/được giao việc.
            var boardMembers = await _db.BoardMembers
                .Where(b => b.UserId == userId && b.Board!.WorkspaceId == ws.Id).ToListAsync();
            _db.BoardMembers.RemoveRange(boardMembers);
            var cardMembers = await _db.CardMembers
                .Where(c => c.UserId == userId && c.Card!.List!.Board!.WorkspaceId == ws.Id).ToListAsync();
            _db.CardMembers.RemoveRange(cardMembers);
            await _db.SaveChangesAsync();
            TempData["Success"] = "Đã xóa thành viên khỏi không gian làm việc.";
        }

        return RedirectToAction(nameof(Members));
    }

    [HttpGet]
    public async Task<IActionResult> Settings()
    {
        var ws = await _ws.CurrentAsync();
        if (ws == null) return NotFound();
        ViewBag.IsAdmin = await _ws.IsAdminAsync();
        return View(ws);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Settings(string name, string? description)
    {
        var ws = await _ws.CurrentAsync();
        if (ws == null) return NotFound();
        if (!await RequireAdminAsync()) return Forbid();
        ViewBag.IsAdmin = true;

        if (string.IsNullOrWhiteSpace(name))
        {
            ViewBag.Error = "Tên không gian làm việc không được để trống.";
            return View(ws);
        }

        // CurrentAsync trả về thực thể đã được theo dõi nên SaveChanges sẽ ghi lại thay đổi.
        ws.Name = name.Trim();
        ws.Description = description?.Trim();
        await _db.SaveChangesAsync();

        ViewBag.Success = "Đã lưu cài đặt Không gian làm việc thành công!";
        return View(ws);
    }
}

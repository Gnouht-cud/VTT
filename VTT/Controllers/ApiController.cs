using System.Globalization;
using System.Linq.Expressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VTT.Data;
using VTT.Models;
using VTT.Services;

namespace VTT.Controllers;

/// <summary>Dữ liệu một nhãn gắn trên thẻ.</summary>
public class LabelDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string Color { get; set; } = "";
}

/// <summary>Dữ liệu rút gọn của một thẻ để vẽ lên bảng (kèm RowVersion cho khóa lạc quan).</summary>
public class CardTile
{
    public int Id { get; set; }
    public int ListId { get; set; }
    public string Title { get; set; } = "";
    public double Position { get; set; }
    public DateTime? DueDate { get; set; }
    public bool IsDueDone { get; set; }
    public bool HasDesc { get; set; }
    public int Comments { get; set; }
    public int ChecklistTotal { get; set; }
    public int ChecklistDone { get; set; }
    public int Attachments { get; set; }
    public bool IsArchived { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
    public List<LabelDto> Labels { get; set; } = new();
    public List<string> Members { get; set; } = new();
}

[ApiController]
[Authorize]
public class ApiController : ControllerBase
{
    private const long MaxUploadBytes = 10 * 1024 * 1024;
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".pdf", ".txt", ".md", ".csv",
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".zip"
    };
    private static readonly HashSet<string> AllowedLabelColors = new()
    {
        "green", "yellow", "orange", "red", "purple", "blue", "pink", "gray"
    };

    private readonly AppDbContext _db;
    private readonly IWebHostEnvironment _env;
    private readonly WorkspaceContext _ws;

    public ApiController(AppDbContext db, IWebHostEnvironment env, WorkspaceContext ws)
    {
        _db = db;
        _env = env;
        _ws = ws;
    }

    private int MeId => int.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var id) ? id : 0;

    // ------------------------------------------------------------------
    // Phân quyền: CHỈ thành viên của không gian làm việc chứa bảng mới được xem/sửa.
    // (Không còn cho phép chỉ vì là người tạo bảng hay thành viên bảng — nếu đã bị
    // gỡ khỏi không gian thì mất quyền truy cập toàn bộ dự án trong đó.)
    // ------------------------------------------------------------------
    private Task<bool> IsBoardParticipantAsync(int boardId, int userId) =>
        _db.Boards.AnyAsync(b => b.Id == boardId &&
            b.Workspace!.Members.Any(m => m.UserId == userId));

    private Task<bool> CanAccessBoardAsync(int boardId) => IsBoardParticipantAsync(boardId, MeId);

    private const string DueFmt = "yyyy-MM-ddTHH:mm";

    // ------------------------------------------------------------------
    // Nhật ký hoạt động (Activity) và thông báo (Notification).
    // Cả hai được thêm vào cùng DbContext nên được lưu cùng một giao dịch
    // với thay đổi nghiệp vụ trong SaveChangesAsync.
    // ------------------------------------------------------------------
    private Activity Log(int boardId, int? cardId, string action, string? payload)
    {
        var a = new Activity { BoardId = boardId, CardId = cardId, UserId = MeId, Action = action, Payload = payload };
        _db.Activities.Add(a);
        return a;
    }

    private void Notify(IEnumerable<int> userIds, Activity activity, string message)
    {
        var me = MeId;
        foreach (var uid in userIds.Distinct().Where(u => u != me))
            _db.Notifications.Add(new Notification { UserId = uid, Activity = activity, Message = message });
    }

    private async Task<string> MeNameAsync()
    {
        var me = MeId;
        return await _db.Users.Where(u => u.Id == me).Select(u => u.FullName).FirstOrDefaultAsync() ?? "Ai đó";
    }

    // Payload bình luận: "Tiêu đề thẻ" + '\u001F' + "nội dung" (bản ghi cũ chỉ có tiêu đề).
    private static string DescribeComment(string? payload)
    {
        var parts = (payload ?? "").Split('\u001F', 2);
        return parts.Length == 2 && parts[1].Length > 0
            ? $"đã bình luận trong thẻ \"{parts[0]}\": {parts[1]}"
            : $"đã bình luận trong thẻ \"{parts[0]}\"";
    }

    private static string Snippet(string text, int max = 120)
    {
        var t = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }

    private static string Describe(string action, string? payload) => action switch
    {
        "board.created" => $"đã tạo bảng \"{payload}\"",
        "list.created" => $"đã thêm danh sách \"{payload}\"",
        "list.renamed" => $"đã đổi tên danh sách thành \"{payload}\"",
        "list.moved" => $"đã sắp xếp lại danh sách \"{payload}\"",
        "list.deleted" => $"đã xóa danh sách \"{payload}\"",
        "card.created" => $"đã thêm thẻ \"{payload}\"",
        "card.updated" => $"đã cập nhật thẻ \"{payload}\"",
        "card.moved" => $"đã di chuyển thẻ {payload}",
        "card.archived" => $"đã lưu trữ thẻ \"{payload}\"",
        "card.restored" => $"đã khôi phục thẻ \"{payload}\"",
        "card.deleted" => $"đã xóa thẻ \"{payload}\"",
        "card.commented" => DescribeComment(payload),
        "card.member_added" => $"đã giao thẻ {payload}",
        "card.member_removed" => $"đã gỡ thành viên khỏi thẻ {payload}",
        "card.label" => $"đã thay đổi nhãn của thẻ \"{payload}\"",
        "card.checklist" => $"đã cập nhật checklist của thẻ \"{payload}\"",
        "card.attachment" => $"đã cập nhật tệp đính kèm của thẻ \"{payload}\"",
        _ => action
    };

    private static string LocalTime(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("dd/MM/yyyy HH:mm");

    // ------------------------------------------------------------------
    // Truy vấn dùng chung: dữ liệu rút gọn của thẻ
    // ------------------------------------------------------------------
    private static readonly Expression<Func<Card, CardTile>> TileExpr = c => new CardTile
    {
        Id = c.Id,
        ListId = c.ListId,
        Title = c.Title,
        Position = c.Position,
        DueDate = c.DueDate,
        IsDueDone = c.IsDueDone,
        HasDesc = c.Description != null && c.Description != "",
        Comments = c.Comments.Count,
        ChecklistTotal = c.Checklists.SelectMany(x => x.Items).Count(),
        ChecklistDone = c.Checklists.SelectMany(x => x.Items).Count(i => i.IsChecked),
        Attachments = c.Attachments.Count,
        IsArchived = c.IsArchived,
        RowVersion = c.RowVersion,
        Labels = c.CardLabels.Select(cl => new LabelDto { Id = cl.LabelId, Name = cl.Label!.Name, Color = cl.Label.Color }).ToList(),
        Members = c.Members.Select(m => m.User!.FullName).ToList()
    };

    // ==================================================================
    // BOARD
    // ==================================================================
    [HttpGet("api/boards/{id:int}")]
    public async Task<IActionResult> GetBoard(int id)
    {
        if (!await CanAccessBoardAsync(id)) return NotFound();
        var me = MeId;
        var board = await _db.Boards.Where(b => b.Id == id).Select(b => new { b.Id, b.Title }).FirstOrDefaultAsync();
        if (board == null) return NotFound();

        var serverTime = DateTime.UtcNow;
        var lists = await _db.Lists.Where(l => l.BoardId == id && !l.IsArchived)
            .OrderBy(l => l.Position).Select(l => new { l.Id, l.Title, l.Position }).ToListAsync();
        var cards = await _db.Cards.Where(c => c.List!.BoardId == id && !c.IsArchived && !c.List.IsArchived)
            .OrderBy(c => c.Position).Select(TileExpr).ToListAsync();
        var starred = await _db.BoardStars.AnyAsync(s => s.BoardId == id && s.UserId == me);

        return Ok(new
        {
            board.Id,
            board.Title,
            Starred = starred,
            ServerTime = serverTime,
            Lists = lists.Select(l => new
            {
                l.Id,
                l.Title,
                l.Position,
                Cards = cards.Where(c => c.ListId == l.Id)
            })
        });
    }

    /// <summary>
    /// Đồng bộ theo mốc (polling): trả về các thay đổi mới hơn mốc <paramref name="since"/>.
    /// Mốc được lùi 3 giây để không sót thay đổi do lệch thời điểm lưu; Client loại bản ghi trùng theo Id.
    /// Chỉ đọc dữ liệu đã lưu thành công trong SQL Server.
    /// </summary>
    [HttpGet("api/boards/{id:int}/changes")]
    public async Task<IActionResult> GetChanges(int id, string? since)
    {
        if (!await CanAccessBoardAsync(id)) return NotFound();

        var serverTime = DateTime.UtcNow;
        if (!DateTime.TryParse(since, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var sinceUtc))
            sinceUtc = serverTime.AddMinutes(-1);
        sinceUtc = sinceUtc.AddSeconds(-3);

        var acts = await _db.Activities
            .Where(a => a.BoardId == id && a.CreatedAt > sinceUtc)
            .OrderBy(a => a.Id)
            .Select(a => new { a.Id, a.CardId, a.UserId, a.Action, a.Payload, User = a.User!.FullName, a.CreatedAt })
            .ToListAsync();

        var cardIds = acts.Where(a => a.CardId != null).Select(a => a.CardId!.Value).Distinct().ToList();
        var cards = await _db.Cards
            .Where(c => c.List!.BoardId == id && (c.UpdatedAt > sinceUtc || cardIds.Contains(c.Id)))
            .Select(TileExpr).ToListAsync();

        var lists = await _db.Lists.Where(l => l.BoardId == id)
            .OrderBy(l => l.Position).Select(l => new { l.Id, l.Title, l.Position, l.IsArchived }).ToListAsync();

        return Ok(new
        {
            ServerTime = serverTime,
            Activities = acts.Select(a => new
            {
                a.Id, a.CardId, a.UserId, a.Action, a.User,
                Text = Describe(a.Action, a.Payload),
                CreatedAt = LocalTime(a.CreatedAt)
            }),
            Cards = cards,
            Lists = lists
        });
    }

    /// <summary>Nhật ký hoạt động của board hoặc của một thẻ (FR14).</summary>
    [HttpGet("api/boards/{id:int}/activities")]
    public async Task<IActionResult> GetActivities(int id, int? cardId, int take = 30)
    {
        if (!await CanAccessBoardAsync(id)) return NotFound();
        take = Math.Clamp(take, 1, 100);
        var q = _db.Activities.Where(a => a.BoardId == id);
        if (cardId.HasValue) q = q.Where(a => a.CardId == cardId.Value);
        var rows = await q.OrderByDescending(a => a.Id).Take(take)
            .Select(a => new { a.Id, User = a.User!.FullName, a.Action, a.Payload, a.CreatedAt }).ToListAsync();
        return Ok(rows.Select(a => new { a.Id, a.User, Text = Describe(a.Action, a.Payload), CreatedAt = LocalTime(a.CreatedAt) }));
    }

    [HttpGet("api/boards/{id:int}/archived")]
    public async Task<IActionResult> GetArchivedCards(int id)
    {
        if (!await CanAccessBoardAsync(id)) return NotFound();
        var cards = await _db.Cards
            .Where(c => c.List!.BoardId == id && c.IsArchived)
            .OrderByDescending(c => c.UpdatedAt)
            .Select(c => new
            {
                c.Id, c.Title, c.Position, c.ListId,
                ListTitle = c.List!.Title,
                c.RowVersion,
                UpdatedAt = c.UpdatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
            })
            .ToListAsync();
        return Ok(cards);
    }

   public record NewBoard(string Title, string? Background);

    [HttpPost("api/boards")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateBoard(NewBoard dto)
    {
        var me = MeId;
        if (me == 0) return Unauthorized();
        if (string.IsNullOrWhiteSpace(dto.Title)) return BadRequest(new { message = "Tiêu đề bảng không được để trống." });
        var ws = await _ws.CurrentAsync();
        if (ws == null) return Forbid();
        var b = new Board { Workspace = ws, Title = dto.Title.Trim(), Background = dto.Background ?? DbInitializer.DefaultBackground, CreatedBy = me };
        b.Members.Add(new BoardMember { UserId = me, Role = "Admin" });
        _db.Boards.Add(b);
        _db.Activities.Add(new Activity { Board = b, UserId = me, Action = "board.created", Payload = b.Title });
        await _db.SaveChangesAsync();
        return Ok(new { b.Id });
    }

    /// <summary>Bật/tắt dấu sao của board cho người dùng hiện tại (FR06).</summary>
    [HttpPost("api/boards/{id:int}/star")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleStar(int id)
    {
        var me = MeId;
        if (me == 0) return Unauthorized();
        if (!await CanAccessBoardAsync(id)) return NotFound();
        var star = await _db.BoardStars.FirstOrDefaultAsync(s => s.BoardId == id && s.UserId == me);
        if (star == null) _db.BoardStars.Add(new BoardStar { BoardId = id, UserId = me });
        else _db.BoardStars.Remove(star);
        await _db.SaveChangesAsync();
        return Ok(new { starred = star == null });
    }

    // ==================================================================
    // LIST
    // ==================================================================
    public record NewList(int BoardId, string Title);
    public record EditList(string? Title, double? Position);

    [HttpPost("api/lists")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateList(NewList dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Title)) return BadRequest(new { message = "Tên danh sách không được để trống." });
        if (!await CanAccessBoardAsync(dto.BoardId)) return NotFound();
        var max = await _db.Lists.Where(l => l.BoardId == dto.BoardId).MaxAsync(l => (double?)l.Position) ?? 0;
        var l = new BoardList { BoardId = dto.BoardId, Title = dto.Title.Trim(), Position = max + 1024 };
        _db.Lists.Add(l);
        Log(dto.BoardId, null, "list.created", l.Title);
        await _db.SaveChangesAsync();
        return Ok(new { l.Id, l.Title, l.Position, Cards = Array.Empty<object>() });
    }

    [HttpPut("api/lists/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RenameList(int id, EditList dto)
    {
        var l = await _db.Lists.FirstOrDefaultAsync(x => x.Id == id);
        if (l == null || !await CanAccessBoardAsync(l.BoardId)) return NotFound();
        string? action = null;
        if (dto.Title != null)
        {
            if (string.IsNullOrWhiteSpace(dto.Title)) return BadRequest(new { message = "Tên danh sách không được để trống." });
            if (l.Title != dto.Title.Trim()) { l.Title = dto.Title.Trim(); action = "list.renamed"; }
        }
        if (dto.Position.HasValue)
        {
            l.Position = dto.Position.Value;
            action ??= "list.moved";
        }
        if (action != null) Log(l.BoardId, null, action, l.Title);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpDelete("api/lists/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteList(int id)
    {
        var l = await _db.Lists.Include(x => x.Cards).ThenInclude(c => c.Attachments).FirstOrDefaultAsync(x => x.Id == id);
        if (l == null || !await CanAccessBoardAsync(l.BoardId)) return NotFound();
        var files = l.Cards.SelectMany(c => c.Attachments).Select(a => a.FileUrl).ToList();
        Log(l.BoardId, null, "list.deleted", l.Title);
        _db.Lists.Remove(l);
        await _db.SaveChangesAsync();
        foreach (var f in files) TryDeleteFile(f);
        return NoContent();
    }

    // ==================================================================
    // CARD
    // ==================================================================
    public record NewCard(int ListId, string Title);
    public record EditCard(string? Title, string? Description, string? Due, int? ListId, double? Position,
        bool? Archive, bool? DueDone, string? RowVersion);
    public record NewComment(string Content);

    [HttpPost("api/cards")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateCard(NewCard dto)
    {
        var me = MeId;
        if (me == 0) return Unauthorized();
        if (string.IsNullOrWhiteSpace(dto.Title)) return BadRequest(new { message = "Tiêu đề thẻ không được để trống." });
        var list = await _db.Lists.FindAsync(dto.ListId);
        if (list == null || !await CanAccessBoardAsync(list.BoardId)) return NotFound();
        var max = await _db.Cards.Where(c => c.ListId == dto.ListId).MaxAsync(c => (double?)c.Position) ?? 0;
        var c = new Card { ListId = dto.ListId, Title = dto.Title.Trim(), Position = max + 1024, CreatedBy = me };

        await using var tx = await _db.Database.BeginTransactionAsync();
        _db.Cards.Add(c);
        await _db.SaveChangesAsync();
        Log(list.BoardId, c.Id, "card.created", c.Title);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();

        return Ok(new CardTile { Id = c.Id, ListId = c.ListId, Title = c.Title, Position = c.Position, RowVersion = c.RowVersion });
    }

    [HttpGet("api/cards/{id:int}")]
    public async Task<IActionResult> GetCard(int id)
    {
        var head = await _db.Cards.Where(x => x.Id == id)
            .Select(x => new { x.Description, ListTitle = x.List!.Title, BoardId = x.List.BoardId })
            .FirstOrDefaultAsync();
        if (head == null || !await CanAccessBoardAsync(head.BoardId)) return NotFound();

        var tile = await _db.Cards.Where(x => x.Id == id).Select(TileExpr).FirstAsync();

        var comments = await _db.Comments.Where(m => m.CardId == id).OrderByDescending(m => m.CreatedAt)
            .Select(m => new { m.Id, User = m.User!.FullName, m.Content, m.CreatedAt }).ToListAsync();

        var members = await _db.CardMembers.Where(m => m.CardId == id)
            .Select(m => new { Id = m.UserId, Name = m.User!.FullName }).ToListAsync();

        var checklists = await _db.Checklists.Where(x => x.CardId == id).OrderBy(x => x.Position)
            .Select(x => new
            {
                x.Id, x.Title,
                Items = x.Items.OrderBy(i => i.Position).Select(i => new { i.Id, i.Content, i.IsChecked })
            }).ToListAsync();

        var attachments = await _db.Attachments.Where(a => a.CardId == id).OrderByDescending(a => a.CreatedAt)
            .Select(a => new { a.Id, a.FileName, a.MimeType, a.SizeBytes }).ToListAsync();

        var boardLabels = await _db.Labels.Where(l => l.BoardId == head.BoardId).OrderBy(l => l.Id)
            .Select(l => new LabelDto { Id = l.Id, Name = l.Name, Color = l.Color }).ToListAsync();

        var wsId = await _db.Boards.Where(b => b.Id == head.BoardId).Select(b => b.WorkspaceId).FirstAsync();
        var boardMembers = await _db.Users
            .Where(u => _db.WorkspaceMembers.Any(m => m.WorkspaceId == wsId && m.UserId == u.Id))
            .OrderBy(u => u.FullName).Select(u => new { u.Id, Name = u.FullName }).ToListAsync();

        return Ok(new
        {
            tile.Id,
            tile.Title,
            head.Description,
            head.ListTitle,
            head.BoardId,
            tile.IsDueDone,
            Due = tile.DueDate?.ToString(DueFmt),
            tile.RowVersion,
            Tile = tile,
            Comments = comments.Select(m => new { m.Id, m.User, m.Content, CreatedAt = LocalTime(m.CreatedAt) }),
            Members = members,
            BoardMembers = boardMembers,
            Labels = tile.Labels,
            BoardLabels = boardLabels,
            Checklists = checklists,
            Attachments = attachments.Select(a => new
            {
                a.Id, a.FileName, a.MimeType, a.SizeBytes, Url = $"/api/attachments/{a.Id}/download"
            })
        });
    }

    /// <summary>
    /// Sửa thẻ với khóa lạc quan: Client phải gửi RowVersion đã nhận lần gần nhất.
    /// Nếu thẻ đã bị người khác sửa (RowVersion không khớp) thì trả HTTP 409 (Conflict).
    /// </summary>
    [HttpPut("api/cards/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateCard(int id, EditCard dto)
    {
        var c = await _db.Cards.Include(x => x.List).FirstOrDefaultAsync(x => x.Id == id);
        if (c == null || !await CanAccessBoardAsync(c.List!.BoardId)) return NotFound();

        if (string.IsNullOrEmpty(dto.RowVersion))
            return BadRequest(new { message = "Thiếu RowVersion của thẻ. Vui lòng tải lại dữ liệu." });
        byte[] original;
        try { original = Convert.FromBase64String(dto.RowVersion); }
        catch (FormatException) { return BadRequest(new { message = "RowVersion không hợp lệ." }); }
        _db.Entry(c).Property(x => x.RowVersion).OriginalValue = original;

        if (dto.Title != null && string.IsNullOrWhiteSpace(dto.Title))
            return BadRequest(new { message = "Tiêu đề thẻ không được để trống." });

        var boardId = c.List!.BoardId;
        var fromListTitle = c.List.Title;
        string? toListTitle = null;
        var moved = false;
        if (dto.ListId.HasValue && dto.ListId.Value != c.ListId)
        {
            var targetList = await _db.Lists.FindAsync(dto.ListId.Value);
            if (targetList == null || !await CanAccessBoardAsync(targetList.BoardId)) return NotFound();
            moved = true;
            toListTitle = targetList.Title;
        }

        var edited = false;
        if (dto.Title != null && dto.Title.Trim() != c.Title) { c.Title = dto.Title.Trim(); edited = true; }
        if (dto.Description != null && dto.Description != c.Description) { c.Description = dto.Description; edited = true; }
        if (dto.Due != null)
        {
            DateTime? due = DateTime.TryParse(dto.Due, out var d) ? d : null;
            if (due != c.DueDate) { c.DueDate = due; edited = true; }
        }
        if (dto.DueDone.HasValue && dto.DueDone.Value != c.IsDueDone) { c.IsDueDone = dto.DueDone.Value; edited = true; }
        if (dto.ListId.HasValue) c.ListId = dto.ListId.Value;
        if (dto.Position.HasValue) c.Position = dto.Position.Value;
        if (dto.Archive.HasValue) c.IsArchived = dto.Archive.Value;
        c.UpdatedAt = DateTime.UtcNow;

        if (dto.Archive == true) Log(boardId, c.Id, "card.archived", c.Title);
        else if (dto.Archive == false) Log(boardId, c.Id, "card.restored", c.Title);
        else if (moved) Log(boardId, c.Id, "card.moved", $"\"{c.Title}\" từ \"{fromListTitle}\" sang \"{toListTitle}\"");
        else if (edited) Log(boardId, c.Id, "card.updated", c.Title);

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new
            {
                message = "Thẻ này vừa được người khác thay đổi. Dữ liệu sẽ được tải lại, vui lòng thực hiện lại thao tác."
            });
        }
        return Ok(new { rowVersion = c.RowVersion });
    }

    [HttpDelete("api/cards/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteCard(int id)
    {
        var c = await _db.Cards.Include(x => x.List).Include(x => x.Attachments).FirstOrDefaultAsync(x => x.Id == id);
        if (c == null || !await CanAccessBoardAsync(c.List!.BoardId)) return NotFound();
        var files = c.Attachments.Select(a => a.FileUrl).ToList();
        Log(c.List.BoardId, c.Id, "card.deleted", c.Title);
        _db.Cards.Remove(c);
        await _db.SaveChangesAsync();
        foreach (var f in files) TryDeleteFile(f);
        return NoContent();
    }

    [HttpPost("api/cards/{id:int}/comments")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddComment(int id, NewComment dto)
    {
        var me = MeId;
        if (me == 0) return Unauthorized();
        if (string.IsNullOrWhiteSpace(dto.Content)) return BadRequest(new { message = "Nội dung bình luận không được để trống." });
        var card = await _db.Cards.Include(x => x.List).Include(x => x.Members).FirstOrDefaultAsync(x => x.Id == id);
        if (card == null || !await CanAccessBoardAsync(card.List!.BoardId)) return NotFound();

        var name = await MeNameAsync();
        var m = new Comment { CardId = id, UserId = me, Content = dto.Content.Trim() };
        _db.Comments.Add(m);
        var snippet = Snippet(m.Content);
        var act = Log(card.List.BoardId, id, "card.commented", card.Title + '\u001F' + snippet);
        Notify(card.Members.Select(x => x.UserId).Append(card.CreatedBy), act, $"{name} đã bình luận trong thẻ \"{card.Title}\": {snippet}");
        await _db.SaveChangesAsync();
        return Ok(new { m.Id, User = name, m.Content, CreatedAt = LocalTime(m.CreatedAt) });
    }

    // ==================================================================
    // THÀNH VIÊN ĐƯỢC GIAO THẺ
    // ==================================================================
    [HttpPost("api/cards/{id:int}/members/{userId:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AssignMember(int id, int userId)
    {
        var card = await _db.Cards.Include(x => x.List).FirstOrDefaultAsync(x => x.Id == id);
        if (card == null || !await CanAccessBoardAsync(card.List!.BoardId)) return NotFound();
        if (!await IsBoardParticipantAsync(card.List.BoardId, userId)) return BadRequest(new { message = "Người dùng không thuộc bảng này." });
        if (await _db.CardMembers.AnyAsync(m => m.CardId == id && m.UserId == userId)) return NoContent();

        var target = await _db.Users.Where(u => u.Id == userId).Select(u => u.FullName).FirstAsync();
        var name = await MeNameAsync();
        _db.CardMembers.Add(new CardMember { CardId = id, UserId = userId });
        var act = Log(card.List.BoardId, id, "card.member_added", $"\"{card.Title}\" cho {target}");
        Notify(new[] { userId }, act, $"{name} đã giao thẻ \"{card.Title}\" cho bạn");
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpDelete("api/cards/{id:int}/members/{userId:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UnassignMember(int id, int userId)
    {
        var card = await _db.Cards.Include(x => x.List).FirstOrDefaultAsync(x => x.Id == id);
        if (card == null || !await CanAccessBoardAsync(card.List!.BoardId)) return NotFound();
        var cm = await _db.CardMembers.FirstOrDefaultAsync(m => m.CardId == id && m.UserId == userId);
        if (cm == null) return NoContent();
        var target = await _db.Users.Where(u => u.Id == userId).Select(u => u.FullName).FirstAsync();
        _db.CardMembers.Remove(cm);
        Log(card.List.BoardId, id, "card.member_removed", $"\"{card.Title}\" ({target})");
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ==================================================================
    // NHÃN
    // ==================================================================
    public record NewLabel(string? Name, string Color);

    [HttpPost("api/boards/{id:int}/labels")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateLabel(int id, NewLabel dto)
    {
        if (!await CanAccessBoardAsync(id)) return NotFound();
        if (!AllowedLabelColors.Contains(dto.Color ?? "")) return BadRequest(new { message = "Màu nhãn không hợp lệ." });
        var l = new Label { BoardId = id, Name = string.IsNullOrWhiteSpace(dto.Name) ? null : dto.Name.Trim(), Color = dto.Color! };
        _db.Labels.Add(l);
        await _db.SaveChangesAsync();
        return Ok(new LabelDto { Id = l.Id, Name = l.Name, Color = l.Color });
    }

    [HttpPost("api/cards/{id:int}/labels/{labelId:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddCardLabel(int id, int labelId)
    {
        var card = await _db.Cards.Include(x => x.List).FirstOrDefaultAsync(x => x.Id == id);
        if (card == null || !await CanAccessBoardAsync(card.List!.BoardId)) return NotFound();
        if (!await _db.Labels.AnyAsync(l => l.Id == labelId && l.BoardId == card.List.BoardId)) return NotFound();
        if (await _db.CardLabels.AnyAsync(x => x.CardId == id && x.LabelId == labelId)) return NoContent();
        _db.CardLabels.Add(new CardLabel { CardId = id, LabelId = labelId });
        Log(card.List.BoardId, id, "card.label", card.Title);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpDelete("api/cards/{id:int}/labels/{labelId:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveCardLabel(int id, int labelId)
    {
        var card = await _db.Cards.Include(x => x.List).FirstOrDefaultAsync(x => x.Id == id);
        if (card == null || !await CanAccessBoardAsync(card.List!.BoardId)) return NotFound();
        var cl = await _db.CardLabels.FirstOrDefaultAsync(x => x.CardId == id && x.LabelId == labelId);
        if (cl == null) return NoContent();
        _db.CardLabels.Remove(cl);
        Log(card.List.BoardId, id, "card.label", card.Title);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ==================================================================
    // CHECKLIST (theo dõi tiến độ)
    // ==================================================================
    public record NewChecklist(string Title);
    public record NewChecklistItem(string Content);
    public record EditChecklistItemDto(string? Content, bool? IsChecked);

    private async Task<(int BoardId, string CardTitle, int CardId)?> ChecklistContextAsync(int checklistId)
    {
        var x = await _db.Checklists.Where(c => c.Id == checklistId)
            .Select(c => new { c.CardId, CardTitle = c.Card!.Title, BoardId = c.Card.List!.BoardId }).FirstOrDefaultAsync();
        if (x == null || !await CanAccessBoardAsync(x.BoardId)) return null;
        return (x.BoardId, x.CardTitle, x.CardId);
    }

    [HttpPost("api/cards/{id:int}/checklists")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateChecklist(int id, NewChecklist dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Title)) return BadRequest(new { message = "Tên checklist không được để trống." });
        var card = await _db.Cards.Include(x => x.List).FirstOrDefaultAsync(x => x.Id == id);
        if (card == null || !await CanAccessBoardAsync(card.List!.BoardId)) return NotFound();
        var max = await _db.Checklists.Where(x => x.CardId == id).MaxAsync(x => (double?)x.Position) ?? 0;
        var cl = new Checklist { CardId = id, Title = dto.Title.Trim(), Position = max + 1024 };
        _db.Checklists.Add(cl);
        Log(card.List.BoardId, id, "card.checklist", card.Title);
        await _db.SaveChangesAsync();
        return Ok(new { cl.Id, cl.Title, Items = Array.Empty<object>() });
    }

    [HttpDelete("api/checklists/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteChecklist(int id)
    {
        var ctx = await ChecklistContextAsync(id);
        if (ctx == null) return NotFound();
        var cl = await _db.Checklists.Include(x => x.Items).FirstAsync(x => x.Id == id);
        _db.ChecklistItems.RemoveRange(cl.Items);
        _db.Checklists.Remove(cl);
        Log(ctx.Value.BoardId, ctx.Value.CardId, "card.checklist", ctx.Value.CardTitle);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("api/checklists/{id:int}/items")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddChecklistItem(int id, NewChecklistItem dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Content)) return BadRequest(new { message = "Nội dung mục không được để trống." });
        var ctx = await ChecklistContextAsync(id);
        if (ctx == null) return NotFound();
        var max = await _db.ChecklistItems.Where(i => i.ChecklistId == id).MaxAsync(i => (double?)i.Position) ?? 0;
        var item = new ChecklistItem { ChecklistId = id, Content = dto.Content.Trim(), Position = max + 1024 };
        _db.ChecklistItems.Add(item);
        Log(ctx.Value.BoardId, ctx.Value.CardId, "card.checklist", ctx.Value.CardTitle);
        await _db.SaveChangesAsync();
        return Ok(new { item.Id, item.Content, item.IsChecked });
    }

    [HttpPut("api/checklist-items/{id:int}")]
    [ValidateAntiForgeryToken]
   public async Task<IActionResult> EditChecklistItem(int id, EditChecklistItemDto dto)
    {
        var item = await _db.ChecklistItems.FirstOrDefaultAsync(i => i.Id == id);
        if (item == null) return NotFound();
        var ctx = await ChecklistContextAsync(item.ChecklistId);
        if (ctx == null) return NotFound();
        if (dto.Content != null)
        {
            if (string.IsNullOrWhiteSpace(dto.Content)) return BadRequest(new { message = "Nội dung mục không được để trống." });
            item.Content = dto.Content.Trim();
        }
        if (dto.IsChecked.HasValue) item.IsChecked = dto.IsChecked.Value;
        Log(ctx.Value.BoardId, ctx.Value.CardId, "card.checklist", ctx.Value.CardTitle);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpDelete("api/checklist-items/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteChecklistItem(int id)
    {
        var item = await _db.ChecklistItems.FirstOrDefaultAsync(i => i.Id == id);
        if (item == null) return NotFound();
        var ctx = await ChecklistContextAsync(item.ChecklistId);
        if (ctx == null) return NotFound();
        _db.ChecklistItems.Remove(item);
        Log(ctx.Value.BoardId, ctx.Value.CardId, "card.checklist", ctx.Value.CardTitle);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ==================================================================
    // TỆP ĐÍNH KÈM
    // Tệp được lưu ngoài wwwroot (App_Data/uploads) để chỉ tải được khi đã
    // đăng nhập và có quyền trên board. Attachment.FileUrl lưu TÊN TỆP trên đĩa.
    // ==================================================================
    private string UploadRoot => Path.Combine(_env.ContentRootPath, "App_Data", "uploads");

    private void TryDeleteFile(string storedName)
    {
        try
        {
            var path = Path.Combine(UploadRoot, Path.GetFileName(storedName));
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
        }
        catch (IOException) { /* bỏ qua: tệp mồ côi không ảnh hưởng dữ liệu */ }
        catch (UnauthorizedAccessException) { }
    }

    [HttpPost("api/cards/{id:int}/attachments")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(MaxUploadBytes + 1024 * 1024)]
    public async Task<IActionResult> UploadAttachment(int id, IFormFile file)
    {
        var me = MeId;
        if (me == 0) return Unauthorized();
        var card = await _db.Cards.Include(x => x.List).FirstOrDefaultAsync(x => x.Id == id);
        if (card == null || !await CanAccessBoardAsync(card.List!.BoardId)) return NotFound();
        if (file == null || file.Length == 0) return BadRequest(new { message = "Chưa chọn tệp." });
        if (file.Length > MaxUploadBytes) return BadRequest(new { message = "Tệp vượt quá 10 MB." });
        var ext = Path.GetExtension(file.FileName);
        if (!AllowedExtensions.Contains(ext)) return BadRequest(new { message = "Định dạng tệp không được hỗ trợ." });

        Directory.CreateDirectory(UploadRoot);
        var stored = Guid.NewGuid().ToString("N") + ext.ToLowerInvariant();
        await using (var fs = System.IO.File.Create(Path.Combine(UploadRoot, stored)))
            await file.CopyToAsync(fs);

        var displayName = Path.GetFileName(file.FileName);
        var att = new Attachment
        {
            CardId = id, UploadedBy = me, FileName = displayName, FileUrl = stored,
            MimeType = file.ContentType, SizeBytes = file.Length
        };
        _db.Attachments.Add(att);
        Log(card.List.BoardId, id, "card.attachment", card.Title);
        try { await _db.SaveChangesAsync(); }
        catch { TryDeleteFile(stored); throw; }
        return Ok(new { att.Id, att.FileName, att.MimeType, att.SizeBytes, Url = $"/api/attachments/{att.Id}/download" });
    }

    [HttpGet("api/attachments/{id:int}/download")]
    public async Task<IActionResult> DownloadAttachment(int id)
    {
        var a = await _db.Attachments.Where(x => x.Id == id)
            .Select(x => new { x.FileName, x.FileUrl, x.MimeType, BoardId = x.Card!.List!.BoardId }).FirstOrDefaultAsync();
        if (a == null || !await CanAccessBoardAsync(a.BoardId)) return NotFound();
        var path = Path.Combine(UploadRoot, Path.GetFileName(a.FileUrl));
        if (!System.IO.File.Exists(path)) return NotFound();
        return PhysicalFile(path, string.IsNullOrWhiteSpace(a.MimeType) ? "application/octet-stream" : a.MimeType, a.FileName);
    }

    [HttpDelete("api/attachments/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteAttachment(int id)
    {
        var a = await _db.Attachments.Include(x => x.Card).ThenInclude(c => c!.List).FirstOrDefaultAsync(x => x.Id == id);
        if (a == null || !await CanAccessBoardAsync(a.Card!.List!.BoardId)) return NotFound();
        var stored = a.FileUrl;
        Log(a.Card.List.BoardId, a.CardId, "card.attachment", a.Card.Title);
        _db.Attachments.Remove(a);
        await _db.SaveChangesAsync();
        TryDeleteFile(stored);
        return NoContent();
    }

    // ==================================================================
    // THÔNG BÁO (Notification)
    // ==================================================================
    [HttpGet("api/notifications")]
    public async Task<IActionResult> GetNotifications()
    {
        var me = MeId;
        var unread = await _db.Notifications.CountAsync(n => n.UserId == me && !n.IsRead);
        var rows = await _db.Notifications.Where(n => n.UserId == me)
            .OrderByDescending(n => n.Id).Take(20)
            .Select(n => new { n.Id, n.Message, n.IsRead, n.CreatedAt, BoardId = n.Activity != null ? (int?)n.Activity.BoardId : null })
            .ToListAsync();
        return Ok(new
        {
            Unread = unread,
            Items = rows.Select(n => new { n.Id, n.Message, n.IsRead, n.BoardId, CreatedAt = LocalTime(n.CreatedAt) })
        });
    }

    [HttpPost("api/notifications/read")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkNotificationsRead()
    {
        var me = MeId;
        await _db.Notifications.Where(n => n.UserId == me && !n.IsRead)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true));
        return NoContent();
    }
}

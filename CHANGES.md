# Thay đổi lần này (VTT)

## Lỗi 1 – Đồng bộ hóa tự đổi tài khoản (A → B)
**Nguyên nhân:** cookie đăng nhập `VTT.Auth` dùng chung cho mọi tab của một trình duyệt. Tab 2 đăng nhập B thì tab 1
(vẫn hiển thị A) tiếp tục gọi `/api/boards/{id}/changes` (4 giây/lần) và `/api/notifications` (15 giây/lần) bằng tài khoản B.
Ngoài ra khôi phục/tạo lại CSDL làm mã người dùng trong cookie cũ trỏ sang người khác.

**Cách sửa**
- `Program.cs`: `OnValidatePrincipal` kiểm tra mỗi request: user trong cookie phải tồn tại và khớp email, nếu không thì hủy phiên.
- `Program.cs`: middleware so khớp header `X-VTT-User` (trang đang hiển thị ai) với cookie hiện tại; lệch thì trả `409 account_changed`.
- `wwwroot/js/api.js`: mọi request gửi `X-VTT-User`; nhận `account_changed` hoặc `401` thì xử lý tập trung.
- `wwwroot/js/session-guard.js` (mới): các tab báo cho nhau qua `localStorage`; tab nào lệch tài khoản tự hiện thông báo rồi tải lại.
- `board.js`, `card-detail.js`: dừng đồng bộ và không hiện lỗi giả khi đang đổi tài khoản.

## Lỗi 2 – Dư nút "thêm mới"
- Trước: 4 nút tạo bảng cùng lúc (header, sidebar, tiêu đề mục, ô trong lưới) và hộp thoại chỉ có ở trang Dashboard nên ở trang khác bấm không có tác dụng.
- Sau: giữ 2 nút (header "Tạo mới" và ô "Tạo bảng mới" trong lưới); bỏ nút ở sidebar và ở tiêu đề mục;
  hộp thoại đưa vào `_Layout` nên nút hoạt động ở mọi trang. Trang đăng nhập/đăng ký không còn hiện header, sidebar.

## Không gian làm việc riêng
- Đăng ký: tạo workspace riêng (không còn tự thêm người mới vào workspace đầu tiên).
- Mỗi người tạo thêm workspace (sidebar → "Tạo không gian làm việc"), chuyển qua lại bằng bộ chọn ở sidebar.
- Chỉ thành viên workspace mới xem được bảng, thẻ, tệp trong đó (`ApiController`, `BoardsController`); người tạo bảng nhưng đã bị gỡ khỏi workspace cũng mất quyền.
- Vai trò Admin/Member tính theo từng workspace (trước đây lấy từ cookie, theo workspace đầu tiên).
- Mời/đổi vai trò/xóa thành viên chỉ Admin của workspace đang chọn; không đổi được vai trò của chủ sở hữu.
- Xóa thành viên thì gỡ luôn khỏi bảng và thẻ của workspace đó.
- Danh sách người được giao thẻ chỉ gồm thành viên workspace.

## Dữ liệu cũ
Không cần migration mới. Tài khoản cũ sẽ được tạo workspace riêng khi đăng nhập lại. Những người đang cùng nằm trong
workspace đầu tiên vẫn thấy chung cho tới khi Admin vào "Thành viên nhóm" để xóa họ.

## Cập nhật: mỗi tab một phiên đăng nhập riêng
- Bỏ cơ chế "đồng bộ tab" (làm các tab tải lại/đăng xuất theo nhau).
- Mỗi tab có mã riêng trong URL (`?t=...`); cookie đăng nhập và cookie chọn workspace đặt tên theo mã đó
  (`TabCookieManager`, middleware trong `Program.cs`). Đăng nhập/đăng xuất ở tab này không ảnh hưởng tab khác.
- Mở tab mới bằng cách gõ địa chỉ thì là phiên mới (phải đăng nhập); bấm link trong web thì giữ nguyên phiên của tab.

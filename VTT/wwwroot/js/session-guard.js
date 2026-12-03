/**
 * VTT Session Guard - chống "tự đổi tài khoản" khi mở nhiều tab.
 *
 * Nguyên nhân gốc: cookie đăng nhập dùng chung cho mọi tab của cùng một trình duyệt. Khi tab 2 đăng nhập
 * tài khoản B, tab 1 vẫn hiển thị tài khoản A nhưng mọi lời gọi đồng bộ/ghi dữ liệu đã chạy bằng tài khoản B.
 *
 * Cách xử lý:
 *  1. Mỗi trang biết mình đang hiển thị cho người dùng nào (thẻ <meta name="vtt-user">).
 *  2. Mọi lời gọi API gửi kèm mã đó (header X-VTT-User); Server từ chối (409 account_changed) nếu cookie đã thuộc người khác.
 *  3. Các tab báo cho nhau qua localStorage: tab nào thấy người dùng đang hoạt động khác mình thì tự tải lại.
 */
window.VttSession = (() => {
  const meta = document.querySelector('meta[name="vtt-user"]');
  const currentUser = meta ? (meta.content || '') : '';
  let handling = false;

  const overlay = (title, text) => {
    if (document.getElementById('vtt-session-overlay')) return;
    const el = document.createElement('div');
    el.id = 'vtt-session-overlay';
    el.className = 'session-overlay';
    el.innerHTML = `<div class="session-overlay-box"><h3></h3><p></p><div class="spinner"></div></div>`;
    el.querySelector('h3').textContent = title;
    el.querySelector('p').textContent = text;
    document.body.appendChild(el);
  };

  const accountChanged = () => {
    if (handling) return;
    handling = true;
    overlay('Tài khoản đã thay đổi',
      'Bạn vừa đăng nhập hoặc đăng xuất ở một tab khác. Đang tải lại để hiển thị đúng tài khoản…');
    setTimeout(() => { window.location.href = '/'; }, 1200);
  };

  const sessionExpired = () => {
    if (handling) return;
    handling = true;
    overlay('Phiên đăng nhập đã hết hạn', 'Đang chuyển tới trang đăng nhập…');
    const back = encodeURIComponent(window.location.pathname + window.location.search);
    setTimeout(() => { window.location.href = `/Account/Login?returnUrl=${back}`; }, 1000);
  };

  return { currentUser, accountChanged, sessionExpired };
})();

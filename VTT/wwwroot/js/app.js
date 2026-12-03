/**
 * VTT Global Application Controller - Sidebar, Dropdowns, Create Board Modal, Search
 */
document.addEventListener('DOMContentLoaded', () => {
  // --------------------------------------------------------------------------
  // 1. Sidebar Toggle & Persistence
  // --------------------------------------------------------------------------
  const sidebar = document.querySelector('.app-sidebar');
  const toggleBtn = document.querySelector('.sidebar-toggle-btn');

  if (sidebar && toggleBtn) {
    const isCollapsed = localStorage.getItem('vtt_sidebar_collapsed') === 'true';
    if (isCollapsed) sidebar.classList.add('collapsed');

    toggleBtn.addEventListener('click', () => {
      sidebar.classList.toggle('collapsed');
      const collapsed = sidebar.classList.contains('collapsed');
      localStorage.setItem('vtt_sidebar_collapsed', String(collapsed));
    });
  }

  // --------------------------------------------------------------------------
  // 2. Profile Dropdown Menu
  // --------------------------------------------------------------------------
  const profileTrigger = document.querySelector('.user-avatar-btn');
  const profileDropdown = document.querySelector('.profile-dropdown-wrapper .dropdown-menu');

  if (profileTrigger && profileDropdown) {
    profileTrigger.addEventListener('click', (e) => {
      e.stopPropagation();
      profileDropdown.classList.toggle('show');
    });

    document.addEventListener('click', (e) => {
      if (!e.target.closest('.profile-dropdown-wrapper')) {
        profileDropdown.classList.remove('show');
      }
    });
  }

  // --------------------------------------------------------------------------
  // 3. Notification Bell Popover (thông báo thật từ bảng Notification, cập nhật định kỳ)
  // --------------------------------------------------------------------------
  const bellBtn = document.querySelector('#header-bell-btn');
  const bellPopover = document.querySelector('#header-bell-dropdown');
  const bellList = document.querySelector('#header-bell-list');
  const NOTIF_INTERVAL_MS = 15000;

  const escHtml = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
  }[c]));

  const renderNotifications = (data) => {
    const dot = bellBtn.querySelector('.badge-dot');
    if (dot) dot.style.display = data.unread > 0 ? '' : 'none';
    if (!bellList) return;
    bellList.innerHTML = (data.items && data.items.length)
      ? data.items.map(n => {
          const inner = `${escHtml(n.message)}<div class="notif-time">${escHtml(n.createdAt)}</div>`;
          const body = n.boardId ? `<a href="/Boards/Details/${n.boardId}">${inner}</a>` : `<div>${inner}</div>`;
          return `<div class="notif-item ${n.isRead ? '' : 'unread'}">${body}</div>`;
        }).join('')
      : '<div class="notif-item">Chưa có thông báo nào.</div>';
  };

  const loadNotifications = async () => {
    try { renderNotifications(await Api.getNotifications()); } catch (_) { /* thử lại ở chu kỳ sau */ }
  };

  if (bellBtn && bellPopover) {
    bellBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      bellPopover.classList.toggle('show');
      if (bellPopover.classList.contains('show')) {
        try {
          const data = await Api.getNotifications();
          renderNotifications(data);
          if (data.unread > 0) {
            await Api.markNotificationsRead();
            const dot = bellBtn.querySelector('.badge-dot');
            if (dot) dot.style.display = 'none';
          }
        } catch (_) {}
      }
    });

    document.addEventListener('click', (e) => {
      if (!e.target.closest('#header-bell-btn') && !e.target.closest('#header-bell-dropdown')) {
        bellPopover.classList.remove('show');
      }
    });

    loadNotifications();
    setInterval(() => { if (!document.hidden) loadNotifications(); }, NOTIF_INTERVAL_MS);
  }

  // --------------------------------------------------------------------------
  // 4. Modal "Tạo Bảng Mới"
  // --------------------------------------------------------------------------
  const createBoardBtns = document.querySelectorAll('[data-open-create-board]');
  createBoardBtns.forEach(btn => {
    btn.addEventListener('click', (e) => {
      e.preventDefault();
      Modal.open('create-board-modal');
    });
  });

  const swatches = document.querySelectorAll('.palette-swatch');
  const bgInput = document.getElementById('new-board-bg-val');

  swatches.forEach(s => {
    s.addEventListener('click', () => {
      swatches.forEach(item => item.classList.remove('active'));
      s.classList.add('active');
      if (bgInput) bgInput.value = s.dataset.bg;
    });
  });

  const createBoardForm = document.getElementById('create-board-form');
  if (createBoardForm) {
    createBoardForm.addEventListener('submit', async (e) => {
      e.preventDefault();
      const titleInput = document.getElementById('new-board-title');
      const title = titleInput.value.trim();
      const bg = bgInput ? bgInput.value : 'linear-gradient(135deg, #fd79a8 0%, #fab1a0 100%)';

      if (!title) {
        Toast.warning('Vui lòng nhập tiêu đề bảng.');
        titleInput.focus();
        return;
      }

      const submitBtn = createBoardForm.querySelector('button[type="submit"]');
      try {
        submitBtn.disabled = true;
        submitBtn.innerHTML = '<span class="spinner spinner-white"></span> Đang tạo...';
        const res = await Api.createBoard(title, bg);
        Toast.success('Tạo bảng thành công! Đang chuyển hướng...');
        setTimeout(() => {
          window.location.href = `/Boards/Details/${res.id}`;
        }, 400);
      } catch (err) {
        Toast.error('Không thể tạo bảng mới. Vui lòng thử lại.');
        submitBtn.disabled = false;
        submitBtn.textContent = 'Tạo bảng';
      }
    });
  }

  // --------------------------------------------------------------------------
  // 5. Tìm kiếm bảng trên Dashboard
  // --------------------------------------------------------------------------
  const globalSearchInput = document.getElementById('global-search-input');
  if (globalSearchInput) {
    globalSearchInput.addEventListener('input', (e) => {
      const q = e.target.value.trim().toLowerCase();
      const boardCards = document.querySelectorAll('.board-card:not(.board-card-new)');
      let matchedCount = 0;

      boardCards.forEach(card => {
        const title = (card.querySelector('.board-card-title')?.textContent || '').toLowerCase();
        if (!q || title.includes(q)) {
          card.style.display = '';
          matchedCount++;
        } else {
          card.style.display = 'none';
        }
      });

      const emptySearch = document.getElementById('dashboard-search-empty');
      if (emptySearch) {
        emptySearch.style.display = (q && matchedCount === 0) ? 'block' : 'none';
      }
    });
  }

  // --------------------------------------------------------------------------
  // 6. Gắn sao nhanh trên Board Tiles ở Dashboard (lưu trên Server: bảng BoardStar)
  // --------------------------------------------------------------------------
  const applyStarUi = (btn, starred) => {
    btn.textContent = starred ? '★' : '☆';
    btn.classList.toggle('starred', starred);
    btn.dataset.starred = String(starred);
  };

  const toggleStarFor = async (boardId) => {
    try {
      const res = await Api.toggleStar(boardId);
      const original = document.querySelector(`#all-boards-grid .board-star-btn[data-board-id="${boardId}"]`);
      if (original) applyStarUi(original, res.starred);
      Toast.info(res.starred ? 'Đã gắn sao bảng!' : 'Đã bỏ gắn sao');
      updateStarredSection();
    } catch (err) {
      Toast.error('Không thể cập nhật dấu sao.');
    }
  };

  document.querySelectorAll('#all-boards-grid .board-star-btn').forEach(btn => {
    btn.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      toggleStarFor(btn.dataset.boardId);
    });
  });

  const updateStarredSection = () => {
    const starredSection = document.getElementById('starred-boards-section');
    const starredGrid = document.getElementById('starred-boards-grid');
    if (!starredSection || !starredGrid) return;

    const allCards = document.querySelectorAll('#all-boards-grid .board-card:not(.board-card-new)');
    starredGrid.innerHTML = '';
    let hasStarred = false;

    allCards.forEach(c => {
      const starBtnOrig = c.querySelector('.board-star-btn');
      if (!starBtnOrig || starBtnOrig.dataset.starred !== 'true') return;
      hasStarred = true;
      const clone = c.cloneNode(true);
      const starBtn = clone.querySelector('.board-star-btn');
      if (starBtn) {
        starBtn.addEventListener('click', (e) => {
          e.preventDefault();
          e.stopPropagation();
          toggleStarFor(c.dataset.boardId);
        });
      }
      starredGrid.appendChild(clone);
    });

    starredSection.style.display = hasStarred ? 'block' : 'none';
  };

  updateStarredSection();

  // Khởi tạo Board nếu đang ở trang chi tiết
  if (typeof BoardApp !== 'undefined') {
    BoardApp.init();
  }
});

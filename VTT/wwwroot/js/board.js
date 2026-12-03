/**
 * VTT Kanban Board Controller - Lists, Cards, Drag & Drop, Filtering
 * + Đồng bộ gần thời gian thực bằng polling theo mốc (GET /api/boards/{id}/changes)
 * + Xử lý xung đột khóa lạc quan (HTTP 409): báo người dùng và tải lại dữ liệu bảng.
 */
const BoardApp = (() => {
  const SYNC_INTERVAL_MS = 4000;

  let boardId = null;
  let userId = null;
  let canvas = null;
  let draggingCard = null;
  let draggingList = null;
  let placeholder = null;

  let lastSync = null;          // mốc đồng bộ gần nhất (thời gian Server)
  let syncTimer = null;
  let syncing = false;
  let online = true;
  let firstSync = true;
  const seenActivities = new Set();

  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
  }[c]));

  const formatDueDate = (v, done) => {
    if (!v) return null;
    const d = new Date(v);
    const formatted = d.toLocaleDateString('vi-VN', { day: 'numeric', month: 'short' });
    const now = new Date();
    const isOverdue = d < now;
    const diffHours = (d - now) / (1000 * 60 * 60);
    const isSoon = !isOverdue && diffHours <= 24;

    let pillClass = 'due-ok';
    if (done) pillClass = 'due-done';
    else if (isOverdue) pillClass = 'due-overdue';
    else if (isSoon) pillClass = 'due-soon';

    return { formatted, pillClass };
  };

  const renderCard = (c) => {
    const badges = [];
    if (c.dueDate) {
      const dueInfo = formatDueDate(c.dueDate, c.isDueDone);
      if (dueInfo) {
        badges.push(`<span class="card-badge-pill ${dueInfo.pillClass} badge-due-date">◷ ${dueInfo.formatted}</span>`);
      }
    }
    if (c.hasDesc) {
      badges.push('<span class="badge-has-desc" title="Có mô tả chi tiết">≡</span>');
    }
    if (c.comments) {
      badges.push(`<span class="badge-comments-count" data-count="${c.comments}">💬 ${c.comments}</span>`);
    }
    if (c.checklistTotal) {
      const done = c.checklistDone === c.checklistTotal ? ' done' : '';
      badges.push(`<span class="badge-checklist${done}" title="Tiến độ checklist">☑ ${c.checklistDone}/${c.checklistTotal}</span>`);
    }
    if (c.attachments) {
      badges.push(`<span class="badge-attachments" title="Tệp đính kèm">📎 ${c.attachments}</span>`);
    }

    const labels = (c.labels || [])
      .map(l => `<span class="card-label label-${esc(l.color)}" title="${esc(l.name || '')}"></span>`).join('');
    const members = (c.members || [])
      .map(n => `<span class="card-member-dot" title="${esc(n)}">${esc((n || 'U')[0].toUpperCase())}</span>`).join('');

    return `
      <div class="card-item" draggable="true" data-id="${c.id}" data-pos="${c.position ?? 0}" data-rv="${esc(c.rowVersion || '')}">
        ${labels ? `<div class="card-labels-row">${labels}</div>` : ''}
        <div class="card-title-text">${esc(c.title)}</div>
        <div class="card-badges-row">${badges.join('')}${members ? `<span class="card-members-stack">${members}</span>` : ''}</div>
      </div>
    `;
  };

  const renderList = (l) => `
    <div class="kanban-list" data-id="${l.id}" data-pos="${l.position ?? 0}">
      <div class="list-header">
        <span class="list-drag-handle" draggable="true" title="Kéo để sắp xếp danh sách">⋮⋮</span>
        <input class="list-title-input" value="${esc(l.title)}" maxlength="100" aria-label="Tên danh sách">
        <span class="list-badge-count">${(l.cards || []).length}</span>
        <button type="button" class="btn-delete-list" title="Xóa danh sách" aria-label="Xóa danh sách">✕</button>
      </div>
      <div class="list-cards-container">
        ${(l.cards || []).map(renderCard).join('')}
      </div>
      <div class="list-footer">
        <div class="card-composer-box" hidden>
          <textarea placeholder="Nhập tiêu đề cho thẻ này..."></textarea>
          <div class="composer-actions">
            <button type="button" class="btn btn-primary btn-sm btn-submit-card">Thêm thẻ</button>
            <button type="button" class="btn btn-ghost btn-sm btn-cancel-card">✕</button>
          </div>
        </div>
        <button type="button" class="btn-open-composer">+ Thêm thẻ</button>
      </div>
    </div>
  `;

  const addListHtml = `
    <div class="add-list-wrapper">
      <button type="button" class="btn-open-add-list">
        <span style="font-size:16px;">+</span> Thêm danh sách khác
      </button>
      <form class="add-list-form" hidden>
        <input type="text" placeholder="Nhập tên danh sách..." maxlength="100" required>
        <div class="composer-actions">
          <button type="submit" class="btn btn-primary btn-sm">Thêm danh sách</button>
          <button type="button" class="btn btn-ghost btn-sm btn-cancel-list">✕</button>
        </div>
      </form>
    </div>
  `;

  const htmlToEl = (html) => {
    const tmp = document.createElement('div');
    tmp.innerHTML = html.trim();
    return tmp.firstElementChild;
  };

  const updateListCount = (listEl) => {
    if (!listEl) return;
    const countEl = listEl.querySelector('.list-badge-count');
    const cards = listEl.querySelectorAll('.card-item');
    if (countEl) countEl.textContent = cards.length;
  };
  const refreshCounts = () => canvas.querySelectorAll('.kanban-list').forEach(updateListCount);

  const calcPosition = (prevPos, nextPos) => {
    if (prevPos !== null && nextPos !== null) return (prevPos + nextPos) / 2;
    if (prevPos !== null) return prevPos + 1024;
    if (nextPos !== null) return nextPos / 2;
    return 1024;
  };

  const sortCards = (container) => {
    [...container.querySelectorAll(':scope > .card-item')]
      .sort((a, b) => parseFloat(a.dataset.pos) - parseFloat(b.dataset.pos))
      .forEach(el => container.appendChild(el));
  };

  const sortLists = () => {
    const addWrap = canvas.querySelector('.add-list-wrapper');
    [...canvas.querySelectorAll(':scope > .kanban-list')]
      .sort((a, b) => parseFloat(a.dataset.pos) - parseFloat(b.dataset.pos))
      .forEach(el => canvas.insertBefore(el, addWrap));
  };

  const applyFilter = () => {
    const searchInput = document.querySelector('.board-search-input');
    const query = (searchInput?.value || '').trim().toLowerCase();
    canvas.querySelectorAll('.card-item').forEach(c => {
      const title = (c.querySelector('.card-title-text')?.textContent || '').toLowerCase();
      c.style.display = (!query || title.includes(query)) ? '' : 'none';
    });
  };

  // ------------------------------------------------------------------
  // Cập nhật một thẻ trên giao diện từ dữ liệu Server (dùng cho đồng bộ và cho modal)
  // ------------------------------------------------------------------
  const applyTile = (c) => {
    const existing = canvas.querySelector(`.card-item[data-id="${c.id}"]`);
    if (existing && existing.classList.contains('card-dragging')) return;
    if (c.isArchived) {
      if (existing) existing.remove();
      return;
    }
    const listEl = canvas.querySelector(`.kanban-list[data-id="${c.listId}"]`);
    if (!listEl) return;
    if (existing) existing.remove();
    const container = listEl.querySelector('.list-cards-container');
    container.appendChild(htmlToEl(renderCard(c)));
    sortCards(container);
  };

  const removeCardEl = (cardId) => {
    const el = canvas.querySelector(`.card-item[data-id="${cardId}"]`);
    if (el) el.remove();
    CardDetail.closeIfOpen(cardId);
  };

  // ------------------------------------------------------------------
  // Đồng bộ dữ liệu giữa các Client (polling theo mốc)
  // ------------------------------------------------------------------
  const setOnline = (value) => {
    const statusEl = document.getElementById('sync-status');
    if (value && !online) Toast.success('Đã kết nối lại, dữ liệu đã được đồng bộ.');
    if (!value && online) Toast.warning('Mất kết nối tới máy chủ. Hệ thống sẽ tự thử lại và đồng bộ phần bị lỡ.');
    online = value;
    if (statusEl) {
      statusEl.textContent = value ? '● Đã đồng bộ' : '● Mất kết nối - đang thử lại';
      statusEl.classList.toggle('offline', !value);
    }
  };

  const applyChanges = (data) => {
    // 1. Danh sách: thêm mới, đổi tên, đổi vị trí, xóa/lưu trữ
    const known = new Set();
    (data.lists || []).forEach(l => {
      known.add(l.id);
      const el = canvas.querySelector(`.kanban-list[data-id="${l.id}"]`);
      if (l.isArchived) { if (el) el.remove(); return; }
      if (!el) {
        canvas.querySelector('.add-list-wrapper').insertAdjacentHTML('beforebegin', renderList({ ...l, cards: [] }));
        return;
      }
      const input = el.querySelector('.list-title-input');
      if (input && document.activeElement !== input && input.value !== l.title) input.value = l.title;
      el.dataset.pos = l.position;
    });
    canvas.querySelectorAll(':scope > .kanban-list').forEach(el => {
      if (!known.has(parseInt(el.dataset.id, 10))) el.remove();
    });
    if (!draggingList) sortLists();

    // 2. Thẻ đã bị xóa
    (data.activities || []).forEach(a => {
      if (a.action === 'card.deleted' && a.cardId) removeCardEl(a.cardId);
    });

    // 3. Thẻ mới / đã thay đổi (loại trùng theo mã định danh vì dùng thay thế theo id)
    (data.cards || []).forEach(applyTile);
    refreshCounts();
    applyFilter();

    // 4. Thông báo nhanh về thay đổi của người khác
    const fresh = (data.activities || []).filter(a => !seenActivities.has(a.id));
    fresh.forEach(a => seenActivities.add(a.id));
    if (!firstSync) {
      const others = fresh.filter(a => a.userId !== userId);
      others.slice(-3).forEach(a => Toast.info(`${a.user} ${a.text}`));
      if (others.length > 3) Toast.info(`Và ${others.length - 3} thay đổi khác từ các thành viên.`);
    }
    firstSync = false;
  };

  const sync = async () => {
    if (syncing || document.hidden || !canvas || draggingCard || draggingList) return;
    syncing = true;
    try {
      const data = await Api.getChanges(boardId, lastSync);
      applyChanges(data);
      lastSync = data.serverTime;   // chỉ tiến mốc khi lấy thành công => không bỏ sót thay đổi
      setOnline(true);
    } catch (err) {
      if (err.handled) {
        stopSync();                 // đã đổi tài khoản ở tab khác / hết phiên: session-guard sẽ tải lại trang
      } else if (err.status === 404) {
        Toast.error('Bảng không còn tồn tại hoặc bạn không còn quyền truy cập.');
        stopSync();
      } else {
        setOnline(false);           // giữ nguyên mốc cũ, lần sau lấy lại phần bị lỡ
      }
    } finally {
      syncing = false;
    }
  };

  const startSync = () => {
    stopSync();
    syncTimer = setInterval(sync, SYNC_INTERVAL_MS);
    document.addEventListener('visibilitychange', () => { if (!document.hidden) sync(); });
  };
  const stopSync = () => { if (syncTimer) clearInterval(syncTimer); syncTimer = null; };

  const setStarUi = (starred) => {
    const starBtn = document.querySelector('.star-icon-btn');
    if (!starBtn) return;
    starBtn.textContent = starred ? '★' : '☆';
    starBtn.classList.toggle('starred', starred);
  };

  // Tải lại toàn bộ bảng từ Server (sau xung đột 409 hoặc lỗi)
  const reload = async () => {
    const data = await Api.getBoard(boardId);
    canvas.innerHTML = (data.lists || []).map(renderList).join('') + addListHtml;
    lastSync = data.serverTime;
    setStarUi(!!data.starred);
    applyFilter();
  };

  const handleCardError = async (err, fallbackMsg) => {
    if (err && err.handled) return;   // đổi tài khoản/hết phiên: session-guard đang xử lý
    if (err && err.status === 409) Toast.warning(err.message);
    else Toast.error(fallbackMsg);
    try { await reload(); } catch (_) { /* giữ nguyên giao diện nếu mất mạng */ }
  };

  // ------------------------------------------------------------------
  // Kéo thả thẻ và danh sách
  // ------------------------------------------------------------------
  const setupDragAndDrop = () => {
    placeholder = document.createElement('div');
    placeholder.className = 'card-drop-placeholder';

    canvas.addEventListener('dragstart', (e) => {
      const handle = e.target.closest?.('.list-drag-handle');
      if (handle) {
        draggingList = handle.closest('.kanban-list');
        e.dataTransfer.effectAllowed = 'move';
        e.dataTransfer.setData('text/plain', 'list');
        setTimeout(() => draggingList && draggingList.classList.add('list-dragging'), 0);
        return;
      }
      const card = e.target.closest?.('.card-item');
      if (!card) return;
      draggingCard = card;
      e.dataTransfer.effectAllowed = 'move';
      e.dataTransfer.setData('text/plain', card.dataset.id);

      setTimeout(() => card.classList.add('card-dragging'), 0);
    });

    canvas.addEventListener('dragover', (e) => {
      if (draggingList) {
        e.preventDefault();
        const others = [...canvas.querySelectorAll(':scope > .kanban-list:not(.list-dragging)')];
        const after = others.find(l => {
          const box = l.getBoundingClientRect();
          return e.clientX < box.left + box.width / 2;
        });
        const addWrap = canvas.querySelector('.add-list-wrapper');
        canvas.insertBefore(draggingList, after || addWrap);
        return;
      }
      if (!draggingCard) return;
      e.preventDefault();
      e.dataTransfer.dropEffect = 'move';

      const listCardsBox = e.target.closest('.list-cards-container');
      if (!listCardsBox) return;

      const afterCard = [...listCardsBox.querySelectorAll('.card-item:not(.card-dragging)')].find(c => {
        const box = c.getBoundingClientRect();
        return e.clientY < box.top + box.height / 2;
      });

      if (afterCard) {
        listCardsBox.insertBefore(placeholder, afterCard);
      } else {
        listCardsBox.appendChild(placeholder);
      }
    });

    canvas.addEventListener('dragend', async () => {
      // Sắp xếp lại danh sách
      if (draggingList) {
        const listEl = draggingList;
        draggingList = null;
        listEl.classList.remove('list-dragging');
        const prev = listEl.previousElementSibling;
        const next = listEl.nextElementSibling;
        const prevPos = prev && prev.classList.contains('kanban-list') ? parseFloat(prev.dataset.pos) : null;
        const nextPos = next && next.classList.contains('kanban-list') ? parseFloat(next.dataset.pos) : null;
        const newPos = calcPosition(prevPos, nextPos);
        listEl.dataset.pos = newPos;
        try {
          await Api.moveList(parseInt(listEl.dataset.id, 10), newPos);
        } catch (err) {
          Toast.error('Không thể lưu thứ tự danh sách.');
          try { await reload(); } catch (_) {}
        }
        return;
      }

      // Kéo thẻ
      if (!draggingCard) return;
      const card = draggingCard;
      draggingCard = null;
      card.classList.remove('card-dragging');

      if (placeholder.parentNode) {
        const targetContainer = placeholder.parentNode;
        const targetList = targetContainer.closest('.kanban-list');
        targetContainer.insertBefore(card, placeholder);
        placeholder.remove();

        const prev = card.previousElementSibling;
        const next = card.nextElementSibling;
        const prevPos = prev && prev.classList.contains('card-item') ? parseFloat(prev.dataset.pos) : null;
        const nextPos = next && next.classList.contains('card-item') ? parseFloat(next.dataset.pos) : null;
        const newPos = calcPosition(prevPos, nextPos);

        card.dataset.pos = newPos;
        const targetListId = parseInt(targetList.dataset.id, 10);
        const cardId = parseInt(card.dataset.id, 10);

        refreshCounts();

        try {
          const res = await Api.updateCard(cardId, {
            listId: targetListId, position: newPos, rowVersion: card.dataset.rv
          });
          if (res && res.rowVersion) card.dataset.rv = res.rowVersion;
        } catch (err) {
          await handleCardError(err, 'Không thể lưu thứ tự thẻ.');
        }
      } else {
        placeholder.remove();
      }
    });
  };

  const setupEventListeners = () => {
    canvas.addEventListener('click', (e) => {
      const target = e.target;
      const listEl = target.closest('.kanban-list');

      // Xóa danh sách
      if (target.closest('.btn-delete-list')) {
        const listId = parseInt(listEl.dataset.id, 10);
        ConfirmDialog.show({
          title: 'Xóa danh sách này?',
          message: 'Toàn bộ thẻ trong danh sách sẽ bị xóa vĩnh viễn và không thể khôi phục.',
          confirmText: 'Xóa danh sách',
          onConfirm: async () => {
            try {
              await Api.deleteList(listId);
              listEl.remove();
              Toast.success('Đã xóa danh sách.');
            } catch (err) {
              Toast.error('Không thể xóa danh sách.');
            }
          }
        });
      }

      // Mở Card Composer
      else if (target.closest('.btn-open-composer')) {
        const composer = listEl.querySelector('.card-composer-box');
        const openBtn = listEl.querySelector('.btn-open-composer');
        composer.hidden = false;
        openBtn.hidden = true;
        composer.querySelector('textarea').focus();
      }

      // Đóng Card Composer
      else if (target.closest('.btn-cancel-card')) {
        const composer = listEl.querySelector('.card-composer-box');
        const openBtn = listEl.querySelector('.btn-open-composer');
        composer.hidden = true;
        openBtn.hidden = false;
      }

      // Thêm thẻ mới
      else if (target.closest('.btn-submit-card')) {
        submitNewCard(listEl);
      }

      // Mở Form thêm danh sách
      else if (target.closest('.btn-open-add-list')) {
        const wrapper = target.closest('.add-list-wrapper');
        target.closest('.btn-open-add-list').hidden = true;
        const form = wrapper.querySelector('.add-list-form');
        form.hidden = false;
        form.querySelector('input').focus();
      }

      // Đóng Form thêm danh sách
      else if (target.closest('.btn-cancel-list')) {
        const wrapper = target.closest('.add-list-wrapper');
        wrapper.querySelector('.add-list-form').hidden = true;
        wrapper.querySelector('.btn-open-add-list').hidden = false;
      }

      // Mở Modal chi tiết thẻ khi click vào card-item
      else if (target.closest('.card-item')) {
        const cardItem = target.closest('.card-item');
        CardDetail.open(parseInt(cardItem.dataset.id, 10));
      }
    });

    canvas.addEventListener('keydown', (e) => {
      if (e.target.matches('.card-composer-box textarea')) {
        if (e.key === 'Enter' && !e.shiftKey) {
          e.preventDefault();
          submitNewCard(e.target.closest('.kanban-list'));
        } else if (e.key === 'Escape') {
          const listEl = e.target.closest('.kanban-list');
          listEl.querySelector('.card-composer-box').hidden = true;
          listEl.querySelector('.btn-open-composer').hidden = false;
        }
      } else if (e.target.matches('.list-title-input') && e.key === 'Enter') {
        e.target.blur();
      }
    });

    // Đổi tên danh sách
    canvas.addEventListener('change', async (e) => {
      if (e.target.matches('.list-title-input')) {
        const listEl = e.target.closest('.kanban-list');
        const listId = parseInt(listEl.dataset.id, 10);
        const title = e.target.value.trim();
        if (!title) return;

        try {
          await Api.renameList(listId, title);
          Toast.success(`Đã đổi tên danh sách thành "${title}"`);
        } catch (err) {
          Toast.error('Không thể cập nhật tên danh sách.');
        }
      }
    });

    // Submit form thêm danh sách
    canvas.addEventListener('submit', async (e) => {
      if (e.target.matches('.add-list-form')) {
        e.preventDefault();
        const input = e.target.querySelector('input');
        const title = input.value.trim();
        if (!title) return;

        const submitBtn = e.target.querySelector('button[type="submit"]');
        try {
          submitBtn.disabled = true;
          const newList = await Api.createList(boardId, title);
          canvas.querySelector('.add-list-wrapper').insertAdjacentHTML('beforebegin', renderList(newList));
          input.value = '';
          input.focus();
          Toast.success(`Đã tạo danh sách "${title}"`);
        } catch (err) {
          Toast.error('Không thể tạo danh sách mới.');
        } finally {
          submitBtn.disabled = false;
        }
      }
    });

    // Bộ lọc thẻ theo từ khóa
    const searchInput = document.querySelector('.board-search-input');
    if (searchInput) searchInput.addEventListener('input', applyFilter);

    // Nút đổi hình nền bảng (Palette)
    const btnChangeBg = document.getElementById('btn-change-board-bg');
    if (btnChangeBg) {
      btnChangeBg.addEventListener('click', () => Modal.open('board-bg-modal'));
    }

    document.querySelectorAll('.board-bg-option').forEach(opt => {
      opt.addEventListener('click', () => {
        const bgVal = opt.dataset.bg;
        const boardEl = document.querySelector('.board-view');
        if (boardEl && bgVal) {
          boardEl.style.background = bgVal;
          try { localStorage.setItem(`vtt_board_bg_${boardId}`, bgVal); } catch (_) {}
          Toast.success('Đã cập nhật giao diện bảng!');
          Modal.close('board-bg-modal');
        }
      });
    });

    // Nút đánh dấu sao cho bảng (lưu trên Server: bảng BoardStar)
    const starBtn = document.querySelector('.star-icon-btn');
    if (starBtn) {
      starBtn.addEventListener('click', async () => {
        try {
          const res = await Api.toggleStar(boardId);
          setStarUi(res.starred);
          Toast.info(res.starred ? 'Đã thêm vào mục gắn sao' : 'Đã bỏ gắn sao');
        } catch (err) {
          Toast.error('Không thể cập nhật dấu sao.');
        }
      });
    }

    // Danh sách thẻ đã lưu trữ
    const btnOpenArchived = document.getElementById('btn-open-archived');
    const archivedListEl = document.getElementById('archived-cards-list');

    const loadArchivedCards = async () => {
      if (!archivedListEl) return;
      archivedListEl.innerHTML = '<div style="text-align:center; padding:20px;"><span class="spinner"></span></div>';

      try {
        const cards = await Api.getArchivedCards(boardId);
        if (!cards || cards.length === 0) {
          archivedListEl.innerHTML = '<div style="text-align:center; padding:24px; color:var(--text-muted); font-size:13.5px;">Không có thẻ nào trong mục lưu trữ.</div>';
          return;
        }

        archivedListEl.innerHTML = cards.map(c => `
          <div style="display:flex; align-items:center; justify-content:space-between; padding:10px 12px; background:var(--bg-subtle); border:1px solid var(--border-light); border-radius:var(--radius-sm); margin-bottom:8px;">
            <div>
              <div style="font-weight:600; color:var(--text-main); font-size:13.5px;">${esc(c.title)}</div>
              <div style="font-size:11.5px; color:var(--text-muted);">trong danh sách <b>${esc(c.listTitle)}</b> • ${esc(c.updatedAt)}</div>
            </div>
            <button type="button" class="btn btn-secondary btn-sm btn-restore-card" data-id="${c.id}" data-rv="${esc(c.rowVersion)}">Khôi phục</button>
          </div>
        `).join('');

        archivedListEl.querySelectorAll('.btn-restore-card').forEach(btn => {
          btn.addEventListener('click', async () => {
            const cardId = parseInt(btn.dataset.id, 10);
            try {
              btn.disabled = true;
              await Api.updateCard(cardId, { archive: false, rowVersion: btn.dataset.rv });
              Toast.success('Đã khôi phục thẻ về lại bảng!');
              await loadArchivedCards();
              await reload();
            } catch (err) {
              if (err.status === 409) { Toast.warning(err.message); await loadArchivedCards(); }
              else { Toast.error('Không thể khôi phục thẻ.'); btn.disabled = false; }
            }
          });
        });
      } catch (err) {
        archivedListEl.innerHTML = '<div style="color:var(--danger); text-align:center; padding:16px;">Lỗi khi tải danh sách thẻ lưu trữ.</div>';
      }
    };

    if (btnOpenArchived) {
      btnOpenArchived.addEventListener('click', () => {
        Modal.open('archived-cards-modal');
        loadArchivedCards();
      });
    }
  };

  const submitNewCard = async (listEl) => {
    const textarea = listEl.querySelector('.card-composer-box textarea');
    const title = textarea.value.trim();
    if (!title) return;

    const listId = parseInt(listEl.dataset.id, 10);
    const submitBtn = listEl.querySelector('.btn-submit-card');

    try {
      submitBtn.disabled = true;
      const newCard = await Api.createCard(listId, title);

      const cardsContainer = listEl.querySelector('.list-cards-container');
      cardsContainer.insertAdjacentHTML('beforeend', renderCard(newCard));

      textarea.value = '';
      textarea.focus();
      updateListCount(listEl);
      Toast.success(`Đã thêm thẻ "${title}"`);
    } catch (err) {
      Toast.error('Không thể tạo thẻ mới.');
    } finally {
      submitBtn.disabled = false;
    }
  };

  const init = async () => {
    canvas = document.getElementById('board-canvas');
    if (!canvas) return;

    const boardEl = canvas.closest('[data-board-id]');
    if (!boardEl) return;

    boardId = parseInt(boardEl.dataset.boardId, 10);
    userId = parseInt(boardEl.dataset.userId, 10);

    try {
      const savedBg = localStorage.getItem(`vtt_board_bg_${boardId}`);
      if (savedBg) boardEl.style.background = savedBg;
    } catch (_) {}

    canvas.innerHTML = `
      <div style="display:flex; align-items:center; gap:16px; padding:20px;">
        <div class="kanban-list skeleton" style="height:300px; width:280px;"></div>
        <div class="kanban-list skeleton" style="height:240px; width:280px;"></div>
        <div class="kanban-list skeleton" style="height:180px; width:280px;"></div>
      </div>
    `;

    try {
      const data = await Api.getBoard(boardId);
      canvas.innerHTML = (data.lists || []).map(renderList).join('') + addListHtml;
      lastSync = data.serverTime;
      setStarUi(!!data.starred);

      setupDragAndDrop();
      setupEventListeners();
      CardDetail.initEvents();
      startSync();
    } catch (err) {
      canvas.innerHTML = `
        <div class="empty-state">
          <div class="empty-state-icon">✕</div>
          <h3 class="empty-state-title">Không thể tải dữ liệu bảng</h3>
          <p class="empty-state-text">Vui lòng kiểm tra kết nối mạng và thử lại.</p>
          <button type="button" class="btn btn-primary" onclick="location.reload()">Tải lại trang</button>
        </div>
      `;
    }
  };

  return {
    init, reload, applyTile, removeCardEl,
    getBoardId: () => boardId,
    refreshCounts
  };
})();

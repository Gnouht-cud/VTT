/**
 * VTT Card Detail Modal Controller
 * - Mọi thao tác sửa thẻ gửi kèm RowVersion; nếu Server trả 409 thì báo xung đột và tải lại thẻ.
 * - Quản lý: mô tả, hạn chót, thành viên, nhãn, checklist, tệp đính kèm, bình luận, nhật ký hoạt động.
 */
const CardDetail = (() => {
  let currentCardId = null;
  let currentRv = null;        // RowVersion của thẻ tại thời điểm tải (khóa lạc quan)
  let currentBoardId = null;
  const modalId = 'card-detail-modal';
  const MAX_UPLOAD = 10 * 1024 * 1024;
  const LABEL_COLORS = ['green', 'yellow', 'orange', 'red', 'purple', 'blue', 'pink', 'gray'];
  const COLOR_NAMES = {
    green: 'Xanh lá', yellow: 'Vàng', orange: 'Cam', red: 'Đỏ',
    purple: 'Tím', blue: 'Xanh dương', pink: 'Hồng', gray: 'Xám'
  };

  const $ = (sel) => document.getElementById(modalId)?.querySelector(sel);

  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
  }[c]));

  const formatSize = (n) => {
    if (!n) return '';
    if (n < 1024) return `${n} B`;
    if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
    return `${(n / 1024 / 1024).toFixed(1)} MB`;
  };

  // ------------------------------------------------------------------
  // Hiển thị các phần động của modal
  // ------------------------------------------------------------------
  const renderComment = (m) => `
    <div class="comment-item" data-id="${m.id}">
      <div class="avatar avatar-sm">${esc((m.user || 'U')[0].toUpperCase())}</div>
      <div class="comment-bubble">
        <div class="comment-header">
          <span class="comment-author">${esc(m.user)}</span>
          <span class="comment-time">${esc(m.createdAt)}</span>
        </div>
        <div class="comment-text">${esc(m.content)}</div>
      </div>
    </div>
  `;

  const renderComments = (comments) => {
    const el = $('#card-modal-comments');
    if (!comments || comments.length === 0) {
      el.innerHTML = '<div class="empty-comments" style="padding:8px 0; color:var(--text-subtle); font-size:13px; font-style:italic;">Chưa có bình luận nào. Hãy là người đầu tiên bình luận!</div>';
    } else {
      el.innerHTML = comments.map(renderComment).join('');
    }
  };

  const renderMembers = (data) => {
    const assigned = new Set((data.members || []).map(m => m.id));
    $('#card-modal-members').innerHTML = (data.boardMembers || []).map(u =>
      `<button type="button" class="member-chip ${assigned.has(u.id) ? 'active' : ''}" data-user-id="${u.id}">${esc(u.name)}</button>`
    ).join('') || '<span class="attachment-meta">Chưa có thành viên.</span>';
  };

  const renderLabels = (data) => {
    const active = new Set((data.labels || []).map(l => l.id));
    $('#card-modal-labels').innerHTML = (data.boardLabels || []).map(l =>
      `<button type="button" class="label-chip label-${esc(l.color)} ${active.has(l.id) ? 'active' : ''}" data-label-id="${l.id}">${esc(l.name || COLOR_NAMES[l.color] || l.color)}</button>`
    ).join('') || '<span class="attachment-meta">Chưa có nhãn nào.</span>';
  };

  const renderChecklists = (data) => {
    const el = $('#card-modal-checklists');
    const lists = data.checklists || [];
    if (lists.length === 0) {
      el.innerHTML = '<div class="attachment-meta" style="margin-bottom:8px;">Chưa có checklist.</div>';
      return;
    }
    el.innerHTML = lists.map(cl => {
      const items = cl.items || [];
      const done = items.filter(i => i.isChecked).length;
      const pct = items.length ? Math.round(done * 100 / items.length) : 0;
      return `
        <div class="checklist-block" data-id="${cl.id}">
          <div class="checklist-head">
            <span>${esc(cl.title)} <span class="attachment-meta">(${done}/${items.length} · ${pct}%)</span></span>
            <button type="button" class="icon-btn btn-del-checklist" title="Xóa checklist">Xóa</button>
          </div>
          <div class="checklist-progress ${items.length && done === items.length ? 'complete' : ''}"><span style="width:${pct}%"></span></div>
          ${items.map(i => `
            <div class="checklist-item ${i.isChecked ? 'checked' : ''}" data-id="${i.id}">
              <input type="checkbox" ${i.isChecked ? 'checked' : ''}>
              <span class="checklist-text">${esc(i.content)}</span>
              <button type="button" class="icon-btn btn-del-item" title="Xóa mục">✕</button>
            </div>`).join('')}
          <form class="mini-form add-item-form">
            <input type="text" placeholder="Thêm mục..." maxlength="200">
            <button type="submit" class="btn btn-secondary btn-sm">Thêm</button>
          </form>
        </div>`;
    }).join('');
  };

  const renderAttachments = (data) => {
    const el = $('#card-modal-attachments');
    const items = data.attachments || [];
    el.innerHTML = items.length ? items.map(a => `
      <div class="attachment-item" data-id="${a.id}">
        <div>
          <a href="${esc(a.url)}" download>${esc(a.fileName)}</a>
          <div class="attachment-meta">${esc(formatSize(a.sizeBytes))}</div>
        </div>
        <button type="button" class="icon-btn btn-del-attachment" title="Xóa tệp">Xóa</button>
      </div>`).join('')
      : '<div class="attachment-meta" style="margin-bottom:8px;">Chưa có tệp đính kèm.</div>';
  };

  const renderDynamic = (data) => {
    renderMembers(data);
    renderLabels(data);
    renderChecklists(data);
    renderAttachments(data);
    renderComments(data.comments);
  };

  const loadActivity = async () => {
    const el = $('#card-modal-activity');
    if (!el || !currentCardId || !currentBoardId) return;
    try {
      const rows = await Api.getActivities(currentBoardId, currentCardId);
      el.innerHTML = rows.length ? rows.map(a =>
        `<div class="activity-item"><b>${esc(a.user)}</b> ${esc(a.text)}<span class="activity-time">${esc(a.createdAt)}</span></div>`
      ).join('') : '<div class="attachment-meta">Chưa có hoạt động nào.</div>';
    } catch (_) {
      el.innerHTML = '<div class="attachment-meta">Không tải được nhật ký hoạt động.</div>';
    }
  };

  // Tải lại phần động của modal và cập nhật thẻ trên bảng (không đụng RowVersion của modal)
  const refreshDynamic = async () => {
    if (!currentCardId) return;
    const data = await Api.getCard(currentCardId);
    renderDynamic(data);
    BoardApp.applyTile(data.tile);
    BoardApp.refreshCounts();
    loadActivity();
  };

  // Gọi một thao tác phụ (thành viên, nhãn, checklist, tệp...) rồi làm mới modal
  const act = async (fn, errMsg) => {
    try {
      await fn();
      await refreshDynamic();
    } catch (err) {
      if (err.handled) return;
      Toast.error(err.message && err.status === 400 ? err.message : errMsg);
    }
  };

  // ------------------------------------------------------------------
  // Mở modal
  // ------------------------------------------------------------------
  const open = async (cardId) => {
    currentCardId = cardId;
    const modal = document.getElementById(modalId);
    if (!modal) return;

    const titleInput = $('#card-modal-title');
    const listLabel = $('#card-modal-list-title');
    const descTextarea = $('#card-modal-desc');
    const dueInput = $('#card-modal-due');
    const dueDone = $('#card-modal-due-done');
    const commentInput = $('#card-modal-new-comment');

    titleInput.value = 'Đang tải...';
    listLabel.textContent = '...';
    descTextarea.value = '';
    dueInput.value = '';
    dueDone.checked = false;
    $('#card-modal-comments').innerHTML = '<div style="text-align:center; padding:12px; color:var(--text-muted);"><span class="spinner"></span></div>';
    if (commentInput) commentInput.value = '';

    Modal.open(modalId);

    try {
      const data = await Api.getCard(cardId);
      currentRv = data.rowVersion;
      currentBoardId = data.boardId;
      titleInput.value = data.title || '';
      listLabel.textContent = data.listTitle || '';
      descTextarea.value = data.description || '';
      dueInput.value = data.due || '';
      dueDone.checked = !!data.isDueDone;
      renderDynamic(data);
      loadActivity();
    } catch (err) {
      Toast.error('Không thể tải chi tiết thẻ.');
      Modal.close(modalId);
    }
  };

  const closeIfOpen = (cardId) => {
    const modal = document.getElementById(modalId);
    if (currentCardId === cardId && modal && modal.classList.contains('active')) {
      Modal.close(modalId);
      Toast.warning('Thẻ bạn đang xem đã bị người khác xóa.');
    }
    if (currentCardId === cardId) currentCardId = null;
  };

  // Lưu thay đổi các trường của thẻ kèm RowVersion (khóa lạc quan)
  const saveCard = async (payload, okMsg, errMsg) => {
    if (!currentCardId) return false;
    try {
      const res = await Api.updateCard(currentCardId, { ...payload, rowVersion: currentRv });
      if (res && res.rowVersion) currentRv = res.rowVersion;
      const data = await Api.getCard(currentCardId);
      BoardApp.applyTile(data.tile);
      BoardApp.refreshCounts();
      loadActivity();
      if (okMsg) Toast.success(okMsg);
      return true;
    } catch (err) {
      if (err.handled) return false;   // đổi tài khoản/hết phiên: session-guard đang xử lý
      if (err.status === 409) {
        Toast.warning(err.message);
        await open(currentCardId);   // tải lại dữ liệu mới nhất của thẻ
        try { const d = await Api.getCard(currentCardId); BoardApp.applyTile(d.tile); } catch (_) {}
      } else {
        Toast.error(err.status === 400 && err.message ? err.message : errMsg);
      }
      return false;
    }
  };

  const initEvents = () => {
    const modal = document.getElementById(modalId);
    if (!modal) return;

    const titleInput = $('#card-modal-title');
    const descTextarea = $('#card-modal-desc');
    const btnSaveDesc = $('#card-modal-save-desc');
    const dueInput = $('#card-modal-due');
    const dueDone = $('#card-modal-due-done');
    const btnAddComment = $('#card-modal-submit-comment');
    const commentInput = $('#card-modal-new-comment');
    const btnArchive = $('#card-modal-archive-btn');
    const btnDelete = $('#card-modal-delete-btn');

    titleInput.addEventListener('change', async () => {
      const val = titleInput.value.trim();
      if (!val) return;
      await saveCard({ title: val }, 'Đã cập nhật tiêu đề thẻ.', 'Lỗi khi cập nhật tiêu đề.');
    });

    if (btnSaveDesc) {
      btnSaveDesc.addEventListener('click', async () => {
        btnSaveDesc.disabled = true;
        await saveCard({ description: descTextarea.value }, 'Đã lưu mô tả thẻ.', 'Lỗi khi lưu mô tả.');
        btnSaveDesc.disabled = false;
      });
    }

    dueInput.addEventListener('change', () =>
      saveCard({ due: dueInput.value }, 'Đã cập nhật ngày hết hạn.', 'Lỗi khi cập nhật hạn chót.'));

    dueDone.addEventListener('change', () =>
      saveCard({ dueDone: dueDone.checked }, null, 'Lỗi khi cập nhật trạng thái hoàn thành.'));

    // Bình luận
    const postComment = async () => {
      if (!currentCardId) return;
      const content = commentInput.value.trim();
      if (!content) return;
      btnAddComment.disabled = true;

      // Bước 1: gửi bình luận lên Server (chỉ lỗi ở bước này mới là "không gửi được")
      let created;
      try {
        created = await Api.addComment(currentCardId, content);
      } catch (err) {
        btnAddComment.disabled = false;
        if (err.handled) return;
        Toast.error(err.message || 'Không thể gửi bình luận.');
        return;
      }

      // Bước 2: hiển thị ngay bình luận Server vừa trả về, không phụ thuộc việc tải lại cả thẻ
      commentInput.value = '';
      const list = $('#card-modal-comments');
      list.querySelector('.empty-comments')?.remove();
      list.insertAdjacentHTML('afterbegin', renderComment(created));
      Toast.success('Đã đăng bình luận.');

      // Bước 3: đồng bộ lại phần còn lại; nếu lỗi thì chỉ ghi log, không báo là gửi thất bại
      try {
        await refreshDynamic();
      } catch (err) {
        console.error('[CardDetail] Đã đăng bình luận nhưng không làm mới được thẻ:', err);
      } finally {
        btnAddComment.disabled = false;
      }
    };
    if (btnAddComment) btnAddComment.addEventListener('click', postComment);
    if (commentInput) {
      commentInput.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); postComment(); }
      });
    }

    // Thành viên được giao thẻ
    $('#card-modal-members').addEventListener('click', (e) => {
      const chip = e.target.closest('.member-chip');
      if (!chip) return;
      const uid = parseInt(chip.dataset.userId, 10);
      act(() => chip.classList.contains('active')
        ? Api.unassignMember(currentCardId, uid)
        : Api.assignMember(currentCardId, uid), 'Không thể cập nhật thành viên.');
    });

    // Nhãn
    $('#card-modal-labels').addEventListener('click', (e) => {
      const chip = e.target.closest('.label-chip');
      if (!chip) return;
      const lid = parseInt(chip.dataset.labelId, 10);
      act(() => chip.classList.contains('active')
        ? Api.removeCardLabel(currentCardId, lid)
        : Api.addCardLabel(currentCardId, lid), 'Không thể cập nhật nhãn.');
    });

    const colorSelect = $('#card-modal-label-color');
    colorSelect.innerHTML = LABEL_COLORS.map(c => `<option value="${c}">${COLOR_NAMES[c]}</option>`).join('');
    $('#card-modal-label-form').addEventListener('submit', (e) => {
      e.preventDefault();
      const nameInput = $('#card-modal-label-name');
      act(async () => {
        const label = await Api.createLabel(currentBoardId, nameInput.value.trim(), colorSelect.value);
        await Api.addCardLabel(currentCardId, label.id);
        nameInput.value = '';
      }, 'Không thể tạo nhãn.');
    });

    // Checklist
    $('#card-modal-checklist-form').addEventListener('submit', (e) => {
      e.preventDefault();
      const input = $('#card-modal-new-checklist');
      const title = input.value.trim();
      if (!title) return;
      act(async () => { await Api.createChecklist(currentCardId, title); input.value = ''; }, 'Không thể tạo checklist.');
    });

    const checklistBox = $('#card-modal-checklists');
    checklistBox.addEventListener('change', (e) => {
      if (!e.target.matches('.checklist-item input[type=checkbox]')) return;
      const itemId = parseInt(e.target.closest('.checklist-item').dataset.id, 10);
      act(() => Api.updateChecklistItem(itemId, { isChecked: e.target.checked }), 'Không thể cập nhật mục checklist.');
    });
    checklistBox.addEventListener('click', (e) => {
      if (e.target.closest('.btn-del-item')) {
        const itemId = parseInt(e.target.closest('.checklist-item').dataset.id, 10);
        act(() => Api.deleteChecklistItem(itemId), 'Không thể xóa mục.');
      } else if (e.target.closest('.btn-del-checklist')) {
        const id = parseInt(e.target.closest('.checklist-block').dataset.id, 10);
        act(() => Api.deleteChecklist(id), 'Không thể xóa checklist.');
      }
    });
    checklistBox.addEventListener('submit', (e) => {
      if (!e.target.matches('.add-item-form')) return;
      e.preventDefault();
      const input = e.target.querySelector('input');
      const content = input.value.trim();
      if (!content) return;
      const id = parseInt(e.target.closest('.checklist-block').dataset.id, 10);
      act(() => Api.addChecklistItem(id, content), 'Không thể thêm mục.');
    });

    // Tệp đính kèm
    const fileInput = $('#card-modal-file');
    fileInput.addEventListener('change', () => {
      const file = fileInput.files[0];
      fileInput.value = '';
      if (!file) return;
      if (file.size > MAX_UPLOAD) { Toast.warning('Tệp vượt quá 10 MB.'); return; }
      act(() => Api.uploadAttachment(currentCardId, file), 'Không thể tải tệp lên.');
    });
    $('#card-modal-attachments').addEventListener('click', (e) => {
      const btn = e.target.closest('.btn-del-attachment');
      if (!btn) return;
      const id = parseInt(btn.closest('.attachment-item').dataset.id, 10);
      act(() => Api.deleteAttachment(id), 'Không thể xóa tệp.');
    });

    // Lưu trữ thẻ
    if (btnArchive) {
      btnArchive.addEventListener('click', () => {
        if (!currentCardId) return;
        ConfirmDialog.show({
          title: 'Lưu trữ thẻ này?',
          message: 'Thẻ này sẽ được chuyển vào mục lưu trữ và ẩn khỏi bảng công việc.',
          confirmText: 'Lưu trữ',
          onConfirm: async () => {
            const ok = await saveCard({ archive: true }, 'Đã lưu trữ thẻ thành công.', 'Lỗi khi lưu trữ thẻ.');
            if (ok) Modal.close(modalId);
          }
        });
      });
    }

    // Xóa thẻ vĩnh viễn
    if (btnDelete) {
      btnDelete.addEventListener('click', () => {
        if (!currentCardId) return;
        const id = currentCardId;
        ConfirmDialog.show({
          title: 'Xóa thẻ này?',
          message: 'Thẻ cùng bình luận, checklist và tệp đính kèm sẽ bị xóa vĩnh viễn.',
          confirmText: 'Xóa thẻ',
          onConfirm: async () => {
            try {
              await Api.deleteCard(id);
              currentCardId = null;
              BoardApp.removeCardEl(id);
              BoardApp.refreshCounts();
              Modal.close(modalId);
              Toast.success('Đã xóa thẻ.');
            } catch (err) {
              Toast.error('Không thể xóa thẻ.');
            }
          }
        });
      });
    }
  };

  return { open, initEvents, closeIfOpen };
})();

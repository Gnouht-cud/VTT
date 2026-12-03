/**
 * VTT API Client - Wrapper kết nối trực tiếp với ASP.NET Core ApiController
 * Mọi yêu cầu ghi (POST/PUT/DELETE) đều gửi kèm token chống giả mạo (antiforgery).
 * Khi Server trả 409 (xung đột khóa lạc quan), lỗi ném ra có err.status === 409.
 */
const Api = (() => {
  const csrfToken = () => document.querySelector('input[name=__RequestVerificationToken]')?.value;

  // Mã người dùng mà trang này đang hiển thị; Server đối chiếu với cookie hiện tại (xem session-guard.js).
  const pageTab = () => document.querySelector('meta[name="vtt-tab"]')?.content || '';
  const pageUser = () => document.querySelector('meta[name="vtt-user"]')?.content || '';

  const fail = async (res) => {
    let errorMsg = `Lỗi yêu cầu (${res.status})`;
    let code = null;
    try {
      const errData = await res.json();
      if (errData && errData.message) errorMsg = errData.message;
      if (errData && errData.code) code = errData.code;
    } catch (_) {}
    const err = new Error(errorMsg);
    err.status = res.status;
    err.code = code;

    // Đổi tài khoản ở tab khác / hết phiên: xử lý tập trung, không coi là lỗi mạng hay xung đột dữ liệu.
    if (res.status === 409 && code === 'account_changed') {
      err.handled = true;
      window.VttSession?.accountChanged();
    } else if (res.status === 401) {
      err.handled = true;
      window.VttSession?.sessionExpired();
    }
    return err;
  };

  const request = async (url, method = 'GET', body = null) => {
    try {
      const options = { method, headers: { 'Accept': 'application/json', 'X-VTT-User': pageUser(), 'X-VTT-Tab': pageTab() } };

      if (method !== 'GET') {
        const csrf = csrfToken();
        if (csrf) options.headers['RequestVerificationToken'] = csrf;
      }
      if (body !== null) {
        options.headers['Content-Type'] = 'application/json';
        options.body = JSON.stringify(body);
      }

      const res = await fetch(url, options);
      if (!res.ok) throw await fail(res);
      if (res.status === 204) return null;
      return await res.json();
    } catch (err) {
      if (!err.handled) console.error(`[API Error] ${method} ${url}:`, err);
      throw err;
    }
  };

  const upload = async (url, formData) => {
    const headers = { 'Accept': 'application/json', 'X-VTT-User': pageUser(), 'X-VTT-Tab': pageTab() };
    const csrf = csrfToken();
    if (csrf) headers['RequestVerificationToken'] = csrf;
    const res = await fetch(url, { method: 'POST', headers, body: formData });
    if (!res.ok) throw await fail(res);
    return await res.json();
  };

  return {
    // Boards
    getBoard: (id) => request(`/api/boards/${id}`),
    getChanges: (id, since) => request(`/api/boards/${id}/changes?since=${encodeURIComponent(since || '')}`),
    getActivities: (boardId, cardId) =>
      request(`/api/boards/${boardId}/activities${cardId ? `?cardId=${cardId}` : ''}`),
    getArchivedCards: (id) => request(`/api/boards/${id}/archived`),
    createBoard: (title, background) => request('/api/boards', 'POST', { title, background }),
    toggleStar: (id) => request(`/api/boards/${id}/star`, 'POST', {}),

    // Lists
    createList: (boardId, title) => request('/api/lists', 'POST', { boardId, title }),
    renameList: (id, title) => request(`/api/lists/${id}`, 'PUT', { title }),
    moveList: (id, position) => request(`/api/lists/${id}`, 'PUT', { position }),
    deleteList: (id) => request(`/api/lists/${id}`, 'DELETE'),

    // Cards (updateCard cần payload.rowVersion để kiểm tra xung đột)
    createCard: (listId, title) => request('/api/cards', 'POST', { listId, title }),
    getCard: (id) => request(`/api/cards/${id}`),
    updateCard: (id, payload) => request(`/api/cards/${id}`, 'PUT', payload),
    deleteCard: (id) => request(`/api/cards/${id}`, 'DELETE'),

    // Comments
    addComment: (cardId, content) => request(`/api/cards/${cardId}/comments`, 'POST', { content }),

    // Thành viên được giao thẻ
    assignMember: (cardId, userId) => request(`/api/cards/${cardId}/members/${userId}`, 'POST', {}),
    unassignMember: (cardId, userId) => request(`/api/cards/${cardId}/members/${userId}`, 'DELETE'),

    // Nhãn
    createLabel: (boardId, name, color) => request(`/api/boards/${boardId}/labels`, 'POST', { name, color }),
    addCardLabel: (cardId, labelId) => request(`/api/cards/${cardId}/labels/${labelId}`, 'POST', {}),
    removeCardLabel: (cardId, labelId) => request(`/api/cards/${cardId}/labels/${labelId}`, 'DELETE'),

    // Checklist
    createChecklist: (cardId, title) => request(`/api/cards/${cardId}/checklists`, 'POST', { title }),
    deleteChecklist: (id) => request(`/api/checklists/${id}`, 'DELETE'),
    addChecklistItem: (id, content) => request(`/api/checklists/${id}/items`, 'POST', { content }),
    updateChecklistItem: (id, payload) => request(`/api/checklist-items/${id}`, 'PUT', payload),
    deleteChecklistItem: (id) => request(`/api/checklist-items/${id}`, 'DELETE'),

    // Tệp đính kèm
    uploadAttachment: (cardId, file) => {
      const fd = new FormData();
      fd.append('file', file);
      return upload(`/api/cards/${cardId}/attachments`, fd);
    },
    deleteAttachment: (id) => request(`/api/attachments/${id}`, 'DELETE'),

    // Thông báo
    getNotifications: () => request('/api/notifications'),
    markNotificationsRead: () => request('/api/notifications/read', 'POST', {})
  };
})();

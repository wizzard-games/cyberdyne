import { App } from '@modelcontextprotocol/ext-apps';
import {
  applyHostContext,
  el,
  extractErrorMessage,
  extractStructured,
  formatBytes,
  formatTimestamp,
  hasMessageCapability,
  hasUpdateModelContextCapability,
  roleBadgeClass,
  stateBadgeClass,
} from './shared';
import type {
  AssetDetail,
  AssetGroup,
  AssetUiPayload,
  TaskUiPayload,
} from './types';

const app = new App({ name: 'Cyberdyne Asset', version: '0.1.0' }, {});

let payload: AssetUiPayload | null = null;
let roleFilter = 'all';
let zoomLevel: 'fit' | 100 | 150 | 200 = 'fit';
let wrapText = false;
let loading = true;
let busy = false;
let activePanel: 'none' | 'approve' | 'reject' | 'complete' = 'none';
let statusBanner: { kind: 'info' | 'success' | 'error'; text: string } | null = null;

function setStatus(kind: 'info' | 'success' | 'error', text: string) {
  statusBanner = { kind, text };
  render();
}

async function callTool<T>(name: string, args: Record<string, unknown>): Promise<T | null> {
  const res = await app.callServerTool({ name, arguments: args });
  if (res.isError) {
    const errText = res.content?.find((c) => c.type === 'text' && 'text' in c) as { text?: string } | undefined;
    throw new Error(errText?.text || `${name} failed`);
  }
  return extractStructured<T>(res);
}

async function loadAsset(taskId: string, attachmentId: string) {
  busy = true;
  statusBanner = null;
  activePanel = 'none';
  zoomLevel = 'fit';
  render();
  try {
    const detail = await callTool<AssetUiPayload>('ui_asset_get', { taskId, attachmentId });
    if (detail?.asset) {
      payload = payload
        ? { ...payload, asset: detail.asset }
        : detail;
    }
  } catch (err) {
    statusBanner = { kind: 'error', text: extractErrorMessage(err) };
  } finally {
    busy = false;
    render();
  }
}

async function refreshGallery() {
  busy = true;
  statusBanner = null;
  render();
  try {
    const current = payload?.asset?.attachment;
    const updated = await callTool<AssetUiPayload>('cyberdyne_assets_ui', {
      taskId: current?.taskId,
      attachmentId: current?.attachmentId,
    });
    if (updated) {
      payload = updated;
    }
  } catch (err) {
    statusBanner = { kind: 'error', text: extractErrorMessage(err) };
  } finally {
    busy = false;
    render();
  }
}

async function runOwningTaskAction(
  taskId: string,
  action: 'approve' | 'reject' | 'complete',
  note?: string
) {
  busy = true;
  statusBanner = null;
  render();
  try {
    const updated = await callTool<TaskUiPayload>('ui_task_action', {
      taskId,
      action,
      note,
    });
    if (updated?.task && payload) {
      const t = updated.task;
      const newTaskCtx = {
        taskId: t.taskId,
        title: t.title,
        state: t.state,
        priority: t.priority,
        reviewSummary: t.review?.summary,
        reviewFeedback: t.review?.feedback,
        reviewedBy: t.review?.reviewedBy,
      };
      const groups = payload.groups?.map((g) => (g.task.taskId === t.taskId ? { ...g, task: newTaskCtx } : g));
      const asset = payload.asset && payload.asset.task?.taskId === t.taskId
        ? { ...payload.asset, task: newTaskCtx }
        : payload.asset;
      payload = { ...payload, groups, asset };
      activePanel = 'none';
      statusBanner = { kind: 'success', text: updated.message || `Task ${t.taskId} updated to ${t.state}.` };
    }
  } catch (err) {
    statusBanner = { kind: 'error', text: extractErrorMessage(err) };
  } finally {
    busy = false;
    render();
  }
}

async function attachAssetContext(asset: AssetDetail) {
  const att = asset.attachment;
  try {
    await app.updateModelContext({
      content: [
        {
          type: 'text',
          text: `Cyberdyne ${att.role} "${att.fileName}" (${att.attachmentId}) on task ${att.taskId}${att.description ? ` — ${att.description}` : ''}`,
        },
        {
          type: 'resource_link',
          uri: att.resource,
          name: att.fileName,
          mimeType: att.contentType,
        },
      ],
    });
    setStatus('success', `Attached "${att.fileName}" to your next chat message.`);
  } catch (err) {
    setStatus('error', extractErrorMessage(err));
  }
}

async function sendAssetComment(asset: AssetDetail, comment: string) {
  const trimmed = comment.trim();
  if (!trimmed) return;
  const att = asset.attachment;
  try {
    await app.sendMessage({
      role: 'user',
      content: [
        {
          type: 'text',
          text: `Comment on Cyberdyne ${att.role} \`${att.fileName}\` (attachment \`${att.attachmentId}\` on task \`${att.taskId}\`): ${trimmed}`,
        },
      ],
    });
    setStatus('success', 'Sent comment to chat.');
  } catch (err) {
    setStatus('error', extractErrorMessage(err));
  }
}

function renderCodePreview(text: string, contentType: string, fileName: string): HTMLElement {
  const isDiff = contentType === 'text/x-diff' || fileName.endsWith('.diff') || fileName.endsWith('.patch');
  const pre = el('pre', { class: `code-view ${wrapText ? 'wrap' : ''}` });
  if (isDiff) {
    const lines = text.split(/\r?\n/);
    for (const line of lines) {
      if (line.startsWith('+') && !line.startsWith('+++')) {
        pre.append(el('span', { class: 'diff-add' }, line));
      } else if (line.startsWith('-') && !line.startsWith('---')) {
        pre.append(el('span', { class: 'diff-del' }, line));
      } else if (line.startsWith('@@')) {
        pre.append(el('span', { class: 'diff-hunk' }, line));
      } else {
        pre.append(document.createTextNode(`${line}\n`));
      }
    }
  } else {
    pre.textContent = text;
  }
  return pre;
}

function renderPreview(asset: AssetDetail): HTMLElement {
  const att = asset.attachment;

  if (att.isImage && asset.previewDataUrl) {
    const zoomBtns = (['fit', 100, 150, 200] as const).map((lvl) => {
      const b = el(
        'button',
        { class: `pill ${zoomLevel === lvl ? 'active' : ''}`, type: 'button' },
        lvl === 'fit' ? 'Fit' : `${lvl}%`
      );
      b.addEventListener('click', () => {
        zoomLevel = lvl;
        render();
      });
      return b;
    });

    const img = el('img', {
      src: asset.previewDataUrl,
      alt: att.description || att.fileName,
      class: `preview-image ${zoomLevel !== 'fit' ? 'zoomed' : ''}`,
      style: zoomLevel === 'fit' ? 'max-width:100%;height:auto' : `width:${zoomLevel}%;max-width:none;height:auto`,
    }) as HTMLImageElement;
    img.addEventListener('click', () => {
      zoomLevel = zoomLevel === 'fit' ? 150 : 'fit';
      render();
    });

    return el(
      'div',
      { class: 'card' },
      el('div', { class: 'row-between' }, el('span', { class: 'section-title' }, 'Image Preview'), el('div', { class: 'pill-bar' }, ...zoomBtns)),
      el('div', { class: 'preview-frame' }, el('div', { class: 'preview-image-wrap' }, img))
    );
  }

  if (typeof asset.previewText === 'string') {
    const wrapBtn = el('button', { class: `pill ${wrapText ? 'active' : ''}`, type: 'button' }, 'Wrap');
    wrapBtn.addEventListener('click', () => {
      wrapText = !wrapText;
      render();
    });
    const copyBtn = el('button', { class: 'pill', type: 'button' }, 'Copy');
    copyBtn.addEventListener('click', () => {
      void navigator.clipboard?.writeText(asset.previewText ?? '').then(
        () => setStatus('success', 'Copied text to clipboard.'),
        () => setStatus('error', 'Clipboard copy unavailable.')
      );
    });

    return el(
      'div',
      { class: 'card' },
      el(
        'div',
        { class: 'row-between' },
        el(
          'span',
          { class: 'section-title' },
          `Text Preview${asset.contentTruncated ? ' (truncated)' : ''}`
        ),
        el('div', { class: 'pill-bar' }, wrapBtn, copyBtn)
      ),
      el('div', { class: 'preview-frame' }, renderCodePreview(asset.previewText, att.contentType, att.fileName))
    );
  }

  if (asset.needsFetch) {
    const fetchBtn = el('button', { class: 'btn primary sm', type: 'button', disabled: busy }, 'Load Full Preview');
    fetchBtn.addEventListener('click', () => void loadAsset(att.taskId, att.attachmentId));
    return el(
      'div',
      { class: 'card' },
      el('div', { class: 'empty-state' }, el('p', null, 'Large file preview deferred to stay within chat payload limits.'), fetchBtn)
    );
  }

  return el(
    'div',
    { class: 'card' },
    el('div', { class: 'section-title' }, 'Binary File'),
    el(
      'div',
      { class: 'meta-grid' },
      el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'MIME Type'), el('span', { class: 'meta-value mono' }, att.contentType)),
      el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'Size'), el('span', { class: 'meta-value' }, formatBytes(att.sizeBytes))),
      el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'SHA-256'), el('span', { class: 'meta-value mono', title: att.sha256 }, att.sha256.slice(0, 16) + '…')),
      el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'Resource'), el('span', { class: 'meta-value mono', title: att.resource }, att.resource))
    )
  );
}

function renderAssetDetail(asset: AssetDetail): HTMLElement {
  const att = asset.attachment;
  const task = asset.task;
  const container = el('div', { class: 'main-col' });

  if (statusBanner) {
    container.append(
      el(
        'div',
        { class: `status-banner ${statusBanner.kind === 'error' ? 'error' : statusBanner.kind === 'success' ? 'success' : ''}` },
        statusBanner.text
      )
    );
  }

  const refreshBtn = el('button', { class: 'btn sm', type: 'button', disabled: busy }, 'Refresh');
  refreshBtn.addEventListener('click', () => void loadAsset(att.taskId, att.attachmentId));

  const signedOff = task && (task.state === 'approved' || task.state === 'completed');

  container.append(
    el(
      'div',
      { class: 'card' },
      el(
        'div',
        { class: 'row-between' },
        el(
          'div',
          { style: 'min-width:0;flex:1' },
          el('h2', { class: 'title' }, att.fileName),
          el(
            'div',
            { class: 'row', style: 'margin-top:4px' },
            el('span', { class: roleBadgeClass(att.role) }, att.role),
            el('span', { class: 'mono muted' }, att.attachmentId),
            el('span', { class: 'muted' }, `${att.contentType} · ${formatBytes(att.sizeBytes)}`),
            att.role === 'design' && signedOff ? el('span', { class: 'badge success' }, 'signed off') : null
          )
        ),
        refreshBtn
      ),
      att.description ? el('p', { class: 'prose' }, att.description) : null,
      el(
        'div',
        { class: 'row muted' },
        att.addedBy ? el('span', null, `Added by ${att.addedBy}`) : null,
        el('span', null, `Created ${formatTimestamp(att.createdAt)}`),
        task
          ? el(
              'span',
              { class: 'row', style: 'margin-left:auto' },
              el('span', { class: 'mono' }, task.taskId),
              el('span', null, task.title),
              el('span', { class: stateBadgeClass(task.state) }, task.state)
            )
          : null
      )
    )
  );

  // Rich preview
  container.append(renderPreview(asset));

  // Owning task sign-off / review actions
  if (task && (task.state === 'awaiting_review' || task.state === 'approved')) {
    const btns: HTMLElement[] = [];
    if (task.state === 'awaiting_review') {
      const approveBtn = el(
        'button',
        { class: 'btn success', type: 'button', disabled: busy },
        att.role === 'design' ? 'Sign Off / Approve Task' : 'Approve Task'
      );
      approveBtn.addEventListener('click', () => {
        activePanel = activePanel === 'approve' ? 'none' : 'approve';
        render();
      });
      const rejectBtn = el('button', { class: 'btn danger', type: 'button', disabled: busy }, 'Request Changes');
      rejectBtn.addEventListener('click', () => {
        activePanel = activePanel === 'reject' ? 'none' : 'reject';
        render();
      });
      btns.push(approveBtn, rejectBtn);
    } else if (task.state === 'approved') {
      const completeBtn = el('button', { class: 'btn primary', type: 'button', disabled: busy }, 'Mark Task Completed');
      completeBtn.addEventListener('click', () => {
        activePanel = activePanel === 'complete' ? 'none' : 'complete';
        render();
      });
      btns.push(completeBtn);
    }

    const reviewCard = el(
      'div',
      { class: 'card' },
      el('div', { class: 'section-title' }, `Task Review (${task.taskId})`),
      el('div', { class: 'row' }, ...btns)
    );

    if (activePanel === 'approve') {
      const noteInput = el('input', { class: 'input', type: 'text', placeholder: 'Optional sign-off / approval note...' }) as HTMLInputElement;
      const confirmBtn = el('button', { class: 'btn success sm', type: 'button', disabled: busy }, 'Confirm Approve');
      confirmBtn.addEventListener('click', () => void runOwningTaskAction(task.taskId, 'approve', noteInput.value.trim() || undefined));
      const cancelBtn = el('button', { class: 'btn sm', type: 'button' }, 'Cancel');
      cancelBtn.addEventListener('click', () => {
        activePanel = 'none';
        render();
      });
      reviewCard.append(el('div', { class: 'form-box' }, noteInput, el('div', { class: 'row' }, confirmBtn, cancelBtn)));
    } else if (activePanel === 'reject') {
      const feedbackInput = el('textarea', { class: 'textarea', placeholder: 'Describe changes needed on this asset / task (required)...' }) as HTMLTextAreaElement;
      const confirmBtn = el('button', { class: 'btn danger sm', type: 'button', disabled: busy }, 'Submit Feedback');
      confirmBtn.addEventListener('click', () => {
        if (!feedbackInput.value.trim()) {
          setStatus('error', 'Feedback is required when requesting changes.');
          return;
        }
        void runOwningTaskAction(task.taskId, 'reject', feedbackInput.value.trim());
      });
      const cancelBtn = el('button', { class: 'btn sm', type: 'button' }, 'Cancel');
      cancelBtn.addEventListener('click', () => {
        activePanel = 'none';
        render();
      });
      reviewCard.append(el('div', { class: 'form-box' }, feedbackInput, el('div', { class: 'row' }, confirmBtn, cancelBtn)));
    } else if (activePanel === 'complete') {
      const noteInput = el('input', { class: 'input', type: 'text', placeholder: 'Optional completion note...' }) as HTMLInputElement;
      const confirmBtn = el('button', { class: 'btn primary sm', type: 'button', disabled: busy }, 'Confirm Complete');
      confirmBtn.addEventListener('click', () => void runOwningTaskAction(task.taskId, 'complete', noteInput.value.trim() || undefined));
      const cancelBtn = el('button', { class: 'btn sm', type: 'button' }, 'Cancel');
      cancelBtn.addEventListener('click', () => {
        activePanel = 'none';
        render();
      });
      reviewCard.append(el('div', { class: 'form-box' }, noteInput, el('div', { class: 'row' }, confirmBtn, cancelBtn)));
    }

    container.append(reviewCard);
  }

  // Chat handoff bar
  const canMessage = hasMessageCapability(app);
  const canContext = hasUpdateModelContextCapability(app);
  if (canMessage || canContext) {
    const chatCard = el('div', { class: 'card subtle' }, el('div', { class: 'section-title' }, 'Chat Actions'));
    const controls = el('div', { class: 'row' });

    if (canContext) {
      const ctxBtn = el('button', { class: 'btn sm', type: 'button' }, 'Attach Asset to Next Message');
      ctxBtn.addEventListener('click', () => void attachAssetContext(asset));
      controls.append(ctxBtn);
    }

    if (canMessage) {
      const msgInput = el('input', {
        class: 'input',
        type: 'text',
        placeholder: 'Comment on this asset in chat...',
        style: 'flex:1;min-width:180px',
      }) as HTMLInputElement;
      const sendBtn = el('button', { class: 'btn primary sm', type: 'button' }, 'Send to Chat');
      const doSend = () => {
        if (!msgInput.value.trim()) return;
        const text = msgInput.value;
        msgInput.value = '';
        void sendAssetComment(asset, text);
      };
      sendBtn.addEventListener('click', doSend);
      msgInput.addEventListener('keydown', (e) => {
        if (e.key === 'Enter') doSend();
      });
      controls.append(msgInput, sendBtn);
    }

    chatCard.append(controls);
    container.append(chatCard);
  }

  return container;
}

function renderGallerySidebar(groups: AssetGroup[]): HTMLElement {
  const roles = ['all', 'asset', 'design', 'evidence'];
  const pills = el(
    'div',
    { class: 'pill-bar' },
    ...roles.map((r) => {
      const btn = el('button', { class: `pill ${roleFilter === r ? 'active' : ''}`, type: 'button' }, r);
      btn.addEventListener('click', () => {
        roleFilter = r;
        render();
      });
      return btn;
    })
  );

  const refreshBtn = el('button', { class: 'btn sm', type: 'button', disabled: busy }, '↻');
  refreshBtn.addEventListener('click', () => void refreshGallery());

  const currentId = payload?.asset?.attachment.attachmentId;
  const list = el('div', { style: 'display:flex;flex-direction:column;gap:10px' });
  let totalCount = 0;

  for (const group of groups) {
    const items = roleFilter === 'all' ? group.attachments : group.attachments.filter((a) => a.role === roleFilter);
    if (items.length === 0) continue;
    totalCount += items.length;

    const groupEl = el(
      'div',
      { style: 'display:flex;flex-direction:column;gap:4px' },
      el(
        'div',
        { class: 'row-between', style: 'padding:0 2px' },
        el('span', { class: 'muted', style: 'font-weight:600' }, group.task.title),
        el('span', { class: stateBadgeClass(group.task.state) }, group.task.state)
      ),
      ...items.map((att) => {
        const btn = el(
          'button',
          { class: `list-item ${att.attachmentId === currentId ? 'active' : ''}`, type: 'button' },
          el('strong', { style: 'font-size:12px' }, att.fileName),
          el(
            'div',
            { class: 'row' },
            el('span', { class: roleBadgeClass(att.role) }, att.role),
            el('span', { class: 'muted' }, formatBytes(att.sizeBytes))
          )
        );
        btn.addEventListener('click', () => void loadAsset(att.taskId, att.attachmentId));
        return btn;
      })
    );
    list.append(groupEl);
  }

  if (totalCount === 0) {
    list.append(el('div', { class: 'empty-state' }, 'No assets match this filter.'));
  }

  return el(
    'aside',
    { class: 'sidebar' },
    el('div', { class: 'row-between' }, el('span', { class: 'section-title' }, `Assets (${totalCount})`), refreshBtn),
    pills,
    list
  );
}

function render() {
  const root = document.getElementById('app');
  if (!root) return;
  root.innerHTML = '';

  if (loading && !payload) {
    root.append(el('div', { class: 'shell' }, el('div', { class: 'empty-state' }, 'Loading Cyberdyne asset...')));
    return;
  }

  if (!payload) {
    root.append(el('div', { class: 'shell' }, el('div', { class: 'empty-state' }, 'No asset data received.')));
    return;
  }

  if (payload.mode === 'gallery') {
    const groups = payload.groups ?? [];
    root.append(
      el(
        'div',
        { class: 'shell split' },
        renderGallerySidebar(groups),
        payload.asset
          ? renderAssetDetail(payload.asset)
          : el('div', { class: 'empty-state' }, groups.length === 0 ? 'No assets or attachments in this workspace yet.' : 'Select an asset to inspect.')
      )
    );
    return;
  }

  if (payload.asset) {
    root.append(el('div', { class: 'shell compact' }, renderAssetDetail(payload.asset)));
  } else {
    root.append(el('div', { class: 'shell compact' }, el('div', { class: 'empty-state' }, 'Asset not found.')));
  }
}

// Register handlers BEFORE connect() so no notification is missed.
app.ontoolinput = () => {
  loading = true;
  render();
};

app.ontoolresult = (result) => {
  loading = false;
  statusBanner = null;
  activePanel = 'none';
  zoomLevel = 'fit';
  const data = extractStructured<AssetUiPayload>(result);
  if (data) {
    payload = data;
    render();
    if (data.asset?.needsFetch) {
      void loadAsset(data.asset.attachment.taskId, data.asset.attachment.attachmentId);
    }
    return;
  }
  render();
};

app.onhostcontextchanged = (ctx) => {
  applyHostContext(ctx);
};

async function main() {
  render();
  await app.connect();
  applyHostContext(app.getHostContext());
  render();
}

void main();

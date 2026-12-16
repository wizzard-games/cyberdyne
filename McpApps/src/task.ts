import { agentName, taskCard, taskList } from './inline';
import { App } from '@modelcontextprotocol/ext-apps';
import {
  applyHostContext,
  el,
  extractErrorMessage,
  extractStructured,
  formatBytes,
  formatTimestamp,
  hasMessageCapability,
  hasOpenLinksCapability,
  hasUpdateModelContextCapability,
  roleBadgeClass,
  stateBadgeClass,
} from './shared';
import type {
  AgentTask,
  AgentTaskSummary,
  TaskInputRequest,
  TaskUiPayload,
} from './types';

const app = new App({ name: 'Cyberdyne Task', version: '0.1.0' }, {});

let payload: TaskUiPayload | null = null;
let selectedTaskId: string | null = null;
let stateFilter = 'all';
let loading = true;
let busy = false;
let activePanel: 'none' | 'approve' | 'reject' | 'complete' = 'none';
// `openUrl` is the web app page where the user can do a refused action instead.
let statusBanner: { kind: 'info' | 'success' | 'error'; text: string; openUrl?: string | null } | null = null;

function setStatus(kind: 'info' | 'success' | 'error', text: string) {
  statusBanner = { kind, text };
  render();
}

// The host refused the call before it reached the server. Claude does this when the server comes from a
// project's .mcp.json, and not when it comes from the Claude Desktop config. A tool error result is not this.
class HostRefusedError extends Error {}

async function callTool<T>(name: string, args: Record<string, unknown>): Promise<T | null> {
  let res: Awaited<ReturnType<App['callServerTool']>>;
  try {
    res = await app.callServerTool({ name, arguments: args });
  } catch (err) {
    throw new HostRefusedError(extractErrorMessage(err));
  }
  if (res.isError) {
    const errText = res.content?.find((c) => c.type === 'text' && 'text' in c) as { text?: string } | undefined;
    throw new Error(errText?.text || `${name} failed`);
  }
  return extractStructured<T>(res);
}

async function selectBoardTask(taskId: string) {
  const previousTaskId = selectedTaskId;
  selectedTaskId = taskId;
  activePanel = 'none';
  statusBanner = null;
  busy = true;
  render();
  try {
    const updated = await callTool<TaskUiPayload>('ui_task_action', {
      taskId,
      action: 'refresh',
    });
    if (updated?.task && payload) {
      payload = { ...payload, task: updated.task };
    }
  } catch (err) {
    selectedTaskId = previousTaskId;
    showError(err, taskId);
  } finally {
    busy = false;
    render();
  }
}

async function refreshBoard() {
  busy = true;
  statusBanner = null;
  render();
  try {
    const updated = await callTool<TaskUiPayload>('cyberdyne_tasks_ui', {
      taskId: selectedTaskId ?? undefined,
    });
    if (updated) {
      payload = updated;
      selectedTaskId = updated.task?.taskId ?? updated.tasks?.[0]?.taskId ?? null;
    }
  } catch (err) {
    showError(err, selectedTaskId);
  } finally {
    busy = false;
    render();
  }
}

async function runTaskAction(
  taskId: string,
  action: 'approve' | 'reject' | 'complete' | 'release_lease' | 'refresh',
  extra?: { note?: string; mergeCommit?: string }
) {
  busy = true;
  statusBanner = null;
  render();
  try {
    const updated = await callTool<TaskUiPayload>('ui_task_action', {
      taskId,
      action,
      note: extra?.note,
      mergeCommit: extra?.mergeCommit,
    });
    if (updated?.task) {
      if (payload) {
        const tasks = payload.tasks?.map((t) =>
          t.taskId === updated.task!.taskId
            ? {
                ...t,
                state: updated.task!.state,
                openRequestCount: updated.task!.openRequestCount ?? 0,
                updatedAt: updated.task!.updatedAt,
              }
            : t
        );
        payload = { ...payload, task: updated.task, tasks };
      } else {
        payload = updated;
      }
      activePanel = 'none';
      if (updated.message) {
        statusBanner = { kind: 'success', text: updated.message };
      }
    }
  } catch (err) {
    showError(err, taskId);
  } finally {
    busy = false;
    render();
  }
}

// Shows the error. When the host refused the call, the banner links to the task in the web app.
function showError(err: unknown, taskId: string | null) {
  statusBanner =
    err instanceof HostRefusedError
      ? {
          kind: 'error',
          text: 'This app can\'t run widget actions for this server. Open the task in Cyberdyne, or ask Claude in chat.',
          openUrl: taskId ? taskWebUrl(taskId) : null,
        }
      : { kind: 'error', text: extractErrorMessage(err) };
  render();
}

function taskWebUrl(taskId?: string): string | null {
  if (!payload?.webBaseUrl) return null;
  return `${payload.webBaseUrl}/workspaces/${encodeURIComponent(payload.workspaceKey)}?tab=tasks${taskId ? `&taskId=${encodeURIComponent(taskId)}` : ''}`;
}

// Opens the task in the Cyberdyne web app. Where the host can't open it, shows the URL to copy.
async function openInCyberdyne(url: string) {
  if (hasOpenLinksCapability(app)) {
    try {
      const { isError } = await app.openLink({ url });
      if (!isError) return;
    } catch {
      // Fall through to the copyable URL.
    }
  }
  setStatus('info', `Open this page in your browser: ${url}`);
}

async function submitInputRequest(taskId: string, req: TaskInputRequest, values: Record<string, string>) {
  busy = true;
  statusBanner = null;
  render();
  try {
    const updated = await callTool<TaskUiPayload>('ui_task_answer', {
      taskId,
      requestId: req.requestId,
      values,
    });
    if (updated?.task && payload) {
      const tasks = payload.tasks?.map((t) =>
        t.taskId === updated.task!.taskId
          ? { ...t, openRequestCount: updated.task!.openRequestCount ?? 0 }
          : t
      );
      payload = { ...payload, task: updated.task, tasks };
      statusBanner = { kind: 'success', text: `Answered request ${req.requestId}.` };
    }
  } catch (err) {
    statusBanner = { kind: 'error', text: extractErrorMessage(err) };
  } finally {
    busy = false;
    render();
  }
}

async function attachTaskContext(task: AgentTask) {
  try {
    await app.updateModelContext({
      content: [
        {
          type: 'text',
          text: `Cyberdyne Task ${task.taskId} ("${task.title}", state: ${task.state}, priority: ${task.priority})`,
        },
        {
          type: 'resource_link',
          uri: `cyberdyne://tasks/${encodeURIComponent(task.taskId)}`,
          name: `Task ${task.taskId}: ${task.title}`,
          mimeType: 'text/markdown',
        },
      ],
    });
    setStatus('success', `Attached task ${task.taskId} to your next chat message.`);
  } catch (err) {
    setStatus('error', extractErrorMessage(err));
  }
}

async function sendTaskMessage(task: AgentTask, messageText: string) {
  const trimmed = messageText.trim();
  if (!trimmed) return;
  try {
    await app.sendMessage({
      role: 'user',
      content: [
        {
          type: 'text',
          text: `Regarding Cyberdyne task \`${task.taskId}\` ("${task.title}", state: \`${task.state}\`): ${trimmed}`,
        },
      ],
    });
    setStatus('success', 'Sent message to chat.');
  } catch (err) {
    setStatus('error', extractErrorMessage(err));
  }
}

function renderInputRequestCard(task: AgentTask, req: TaskInputRequest, inline = false): HTMLElement {
  if (!req.isOpen && req.answer) {
    const answerPairs = Object.entries(req.answer.values).map(([k, v]) =>
      el('div', { class: 'row' }, el('span', { class: 'mono muted' }, `${k}:`), el('span', null, v))
    );
    return el(
      'div',
      { class: 'card subtle' },
      el(
        'div',
        { class: 'row-between' },
        el('strong', null, req.prompt),
        el('span', { class: 'badge success' }, `answered by ${req.answer.answeredBy}`)
      ),
      ...answerPairs
    );
  }

  const values: Record<string, string> = {};
  const fieldEls = req.fields.map((field) => {
    const label = el(
      'label',
      { class: 'field-label' },
      field.label,
      field.required ? el('span', { class: 'muted' }, ' *') : null
    );

    if (field.kind === 'choice' && field.options?.length) {
      values[field.key] = field.options[0];
      const group = el('div', { class: 'radio-group' });
      for (const opt of field.options) {
        const input = el('input', {
          type: 'radio',
          name: `${req.requestId}_${field.key}`,
          value: opt,
          checked: opt === field.options[0],
        }) as HTMLInputElement;
        input.addEventListener('change', () => {
          if (input.checked) values[field.key] = opt;
        });
        group.append(el('label', { class: 'radio-option' }, input, opt));
      }
      return el('div', { class: 'field-group' }, label, group);
    }

    if (field.kind === 'bool') {
      values[field.key] = 'true';
      const group = el('div', { class: 'radio-group' });
      for (const opt of [
        { val: 'true', text: 'Yes' },
        { val: 'false', text: 'No' },
      ]) {
        const input = el('input', {
          type: 'radio',
          name: `${req.requestId}_${field.key}`,
          value: opt.val,
          checked: opt.val === 'true',
        }) as HTMLInputElement;
        input.addEventListener('change', () => {
          if (input.checked) values[field.key] = opt.val;
        });
        group.append(el('label', { class: 'radio-option' }, input, opt.text));
      }
      return el('div', { class: 'field-group' }, label, group);
    }

    if (field.kind === 'comments') {
      values[field.key] = '';
      const ta = el('textarea', {
        class: 'textarea',
        placeholder: `Enter ${field.label.toLowerCase()}...`,
      }) as HTMLTextAreaElement;
      ta.addEventListener('input', () => {
        values[field.key] = ta.value;
      });
      return el('div', { class: 'field-group' }, label, ta);
    }

    values[field.key] = '';
    const inp = el('input', {
      class: 'input',
      type: 'text',
      placeholder: `Enter ${field.label.toLowerCase()}...`,
    }) as HTMLInputElement;
    inp.addEventListener('input', () => {
      values[field.key] = inp.value;
    });
    return el('div', { class: 'field-group' }, label, inp);
  });

  const submitBtn = el('button', { class: 'btn primary sm', type: 'button', disabled: busy }, inline ? 'Submit answer' : 'Submit Answer');
  submitBtn.addEventListener('click', () => {
    for (const f of req.fields) {
      if (f.required && !(values[f.key] ?? '').trim()) {
        setStatus('error', `"${f.label}" is required.`);
        return;
      }
    }
    void submitInputRequest(task.taskId, req, values);
  });

  return el(
    'div',
    { class: 'form-box' },
    el(
      'div',
      { class: 'row-between' },
      el('strong', null, req.prompt),
      inline ? null : el(
        'div',
        { class: 'row' },
        req.humanOnly ? el('span', { class: 'badge warning' }, 'human only') : null,
        el('span', { class: 'badge info' }, 'open')
      )
    ),
    ...fieldEls,
    el('div', { class: 'row' }, submitBtn)
  );
}

function appendActions(container: HTMLElement, task: AgentTask, inline: boolean) {
  // Action bar
  const actions: HTMLElement[] = [];
  if (task.state === 'awaiting_review') {
    const approveBtn = el('button', { class: 'btn success', type: 'button', disabled: busy }, 'Approve');
    approveBtn.addEventListener('click', () => {
      activePanel = activePanel === 'approve' ? 'none' : 'approve';
      render();
    });
    const rejectBtn = el('button', { class: 'btn danger', type: 'button', disabled: busy }, inline ? 'Request changes' : 'Request Changes');
    rejectBtn.addEventListener('click', () => {
      activePanel = activePanel === 'reject' ? 'none' : 'reject';
      render();
    });
    actions.push(approveBtn, rejectBtn);
  }
  if (task.state === 'approved') {
    const completeBtn = el('button', { class: 'btn primary', type: 'button', disabled: busy }, inline ? 'Mark completed' : 'Mark Completed');
    completeBtn.addEventListener('click', () => {
      activePanel = activePanel === 'complete' ? 'none' : 'complete';
      render();
    });
    actions.push(completeBtn);
  }
  if (!inline && task.lease && !task.lease.isExpired) {
    const releaseBtn = el('button', { class: 'btn warning', type: 'button', disabled: busy }, 'Release Lease');
    releaseBtn.addEventListener('click', () => void runTaskAction(task.taskId, 'release_lease', { note: 'Released from MCP UI' }));
    actions.push(releaseBtn);
  }

  if (actions.length > 0 || activePanel !== 'none') {
    const actionCard = el('div', { class: inline ? 'inline-actions' : 'card' }, inline ? null : el('div', { class: 'section-title' }, 'Actions'), el('div', { class: 'row' }, ...actions));

    if (activePanel === 'approve') {
      const noteInput = el('input', { class: 'input', type: 'text', placeholder: 'Optional approval note...' }) as HTMLInputElement;
      const confirmBtn = el('button', { class: 'btn success sm', type: 'button', disabled: busy }, inline ? 'Confirm approval' : 'Confirm Approve');
      confirmBtn.addEventListener('click', () => void runTaskAction(task.taskId, 'approve', { note: noteInput.value || undefined }));
      const cancelBtn = el('button', { class: 'btn sm', type: 'button' }, 'Cancel');
      cancelBtn.addEventListener('click', () => {
        activePanel = 'none';
        render();
      });
      actionCard.append(el('div', { class: 'form-box' }, noteInput, el('div', { class: 'row' }, confirmBtn, cancelBtn)));
    } else if (activePanel === 'reject') {
      const feedbackInput = el('textarea', { class: 'textarea', placeholder: 'Describe the changes requested (required)...' }) as HTMLTextAreaElement;
      const confirmBtn = el('button', { class: 'btn danger sm', type: 'button', disabled: busy }, inline ? 'Submit feedback' : 'Submit Feedback');
      confirmBtn.addEventListener('click', () => {
        if (!feedbackInput.value.trim()) {
          setStatus('error', 'Feedback is required when requesting changes.');
          return;
        }
        void runTaskAction(task.taskId, 'reject', { note: feedbackInput.value.trim() });
      });
      const cancelBtn = el('button', { class: 'btn sm', type: 'button' }, 'Cancel');
      cancelBtn.addEventListener('click', () => {
        activePanel = 'none';
        render();
      });
      actionCard.append(el('div', { class: 'form-box' }, feedbackInput, el('div', { class: 'row' }, confirmBtn, cancelBtn)));
    } else if (activePanel === 'complete') {
      const mergeInput = el('input', { class: 'input mono', type: 'text', placeholder: 'Optional merge commit SHA...' }) as HTMLInputElement;
      const noteInput = el('input', { class: 'input', type: 'text', placeholder: 'Optional completion note...' }) as HTMLInputElement;
      const confirmBtn = el('button', { class: 'btn primary sm', type: 'button', disabled: busy }, inline ? 'Confirm completion' : 'Confirm Complete');
      confirmBtn.addEventListener('click', () =>
        void runTaskAction(task.taskId, 'complete', {
          mergeCommit: mergeInput.value.trim() || undefined,
          note: noteInput.value.trim() || undefined,
        })
      );
      const cancelBtn = el('button', { class: 'btn sm', type: 'button' }, 'Cancel');
      cancelBtn.addEventListener('click', () => {
        activePanel = 'none';
        render();
      });
      actionCard.append(el('div', { class: 'form-box' }, mergeInput, noteInput, el('div', { class: 'row' }, confirmBtn, cancelBtn)));
    }

    container.append(actionCard);
  }
}

function renderTaskDetail(task: AgentTask): HTMLElement {
  const container = el('div', { class: 'main-col' });

  if (statusBanner) {
    const banner = el(
      'div',
      { class: `status-banner ${statusBanner.kind === 'error' ? 'error' : statusBanner.kind === 'success' ? 'success' : ''}` },
      statusBanner.text
    );
    const openUrl = statusBanner.openUrl;
    if (openUrl) {
      const openLinkBtn = el('button', { class: 'btn sm', type: 'button', style: 'margin-left:8px', title: openUrl }, 'Open in Cyberdyne');
      openLinkBtn.addEventListener('click', () => void openInCyberdyne(openUrl));
      banner.append(openLinkBtn);
    }
    container.append(banner);
  }

  // Header card
  const refreshBtn = el('button', { class: 'btn sm', type: 'button', disabled: busy }, 'Refresh');
  refreshBtn.addEventListener('click', () => void runTaskAction(task.taskId, 'refresh'));
  const webUrl = taskWebUrl(task.taskId);
  let openBtn: HTMLElement | null = null;
  if (webUrl) {
    openBtn = el('button', { class: 'btn sm', type: 'button', title: webUrl }, 'Open in Cyberdyne');
    openBtn.addEventListener('click', () => void openInCyberdyne(webUrl));
  }

  const openRequests = (task.requests ?? []).filter((r) => r.isOpen);
  const leaseText = task.lease
    ? `${task.lease.holder}${task.lease.isExpired ? ' (expired)' : ` · until ${formatTimestamp(task.lease.expiresAt)}`}`
    : 'Unclaimed';

  const metaEl = el(
    'div',
    { class: 'meta-grid' },
    el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'Created by'), el('span', { class: 'meta-value', title: task.createdBy?.actorId ?? '' }, task.createdBy ? agentName(task.createdBy) : '—')),
    el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'Claimed by'), el('span', { class: 'meta-value', title: task.claimedBy?.actorId ?? '' }, task.claimedBy ? agentName(task.claimedBy) : '—')),
    el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'Lease'), el('span', { class: 'meta-value' }, leaseText)),
    el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'Branch'), el('span', { class: 'meta-value mono', title: task.worktree?.branch ?? '' }, task.worktree?.branch || '—')),
    el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'Worktree'), el('span', { class: 'meta-value mono', title: task.worktree?.path ?? '' }, task.worktree?.path || '—')),
    el('div', { class: 'meta-cell' }, el('span', { class: 'meta-label' }, 'Updated'), el('span', { class: 'meta-value' }, formatTimestamp(task.updatedAt)))
  );

  const descEl = !task.description
    ? null
    : el('p', { class: 'prose' }, task.description);

  const headerCard = el(
    'div',
    { class: 'card' },
    el(
      'div',
      { class: 'row-between' },
      el(
        'div',
        { style: 'min-width:0;flex:1' },
        el('h2', { class: 'title' }, task.title),
        el(
          'div',
          { class: 'row', style: 'margin-top:4px' },
          el('span', { class: 'mono muted' }, task.taskId),
          el('span', { class: stateBadgeClass(task.state) }, task.state),
          el('span', { class: 'badge' }, `P${task.priority}`),
          task.requiredAgentKey ? el('span', { class: 'badge' }, `agent:${task.requiredAgentKey}`) : null,
          openRequests.length > 0 ? el('span', { class: 'badge warning' }, `${openRequests.length} needs input`) : null
        )
      ),
      el('div', { class: 'row' }, openBtn, refreshBtn)
    ),
    descEl,
    metaEl
  );
  container.append(headerCard);

  appendActions(container, task, false);

  // Open / Answered Input Requests
  if (task.requests && task.requests.length > 0) {
    const reqCard = el(
      'div',
      { class: 'card' },
      el('div', { class: 'section-title' }, `Input Requests (${openRequests.length} open)`),
      ...task.requests.map((r) => renderInputRequestCard(task, r))
    );
    container.append(reqCard);
  }

  // Review packet
  if (task.review && (task.review.summary || task.review.diffSummary || task.review.testsRun || task.review.feedback)) {
    const rev = task.review;
    const revBody = [
      rev.summary ? el('div', null, el('div', { class: 'meta-label' }, 'Summary'), el('p', { class: 'prose' }, rev.summary)) : null,
      rev.diffSummary ? el('div', null, el('div', { class: 'meta-label' }, 'Diff Summary'), el('p', { class: 'prose mono' }, rev.diffSummary)) : null,
      rev.testsRun ? el('div', null, el('div', { class: 'meta-label' }, 'Tests Run'), el('p', { class: 'prose mono' }, rev.testsRun)) : null,
      rev.feedback
        ? el(
            'div',
            { class: 'status-banner' },
            el('strong', null, `Reviewer feedback${rev.reviewedBy ? ` (${rev.reviewedBy})` : ''}: `),
            rev.feedback
          )
        : null,
    ];
    container.append(el('div', { class: 'card' }, el('div', { class: 'section-title' }, 'Review Packet'), ...revBody));
  }

  // Attachments
  if (task.attachments && task.attachments.length > 0) {
    const attRows = task.attachments.map((att) =>
      el(
        'div',
        { class: 'event-row' },
        el(
          'div',
          { class: 'row' },
          el('span', { class: roleBadgeClass(att.role) }, att.role),
          el('strong', null, att.fileName),
          el('span', { class: 'muted' }, formatBytes(att.sizeBytes)),
          att.description ? el('span', { class: 'muted' }, `— ${att.description}`) : null
        ),
        el('span', { class: 'mono muted' }, att.attachmentId)
      )
    );
    container.append(
      el('div', { class: 'card' }, el('div', { class: 'section-title' }, `Attachments (${task.attachments.length})`), ...attRows)
    );
  }

  // Chat handoff bar (gated on host capabilities)
  const canMessage = hasMessageCapability(app);
  const canContext = hasUpdateModelContextCapability(app);
  if (canMessage || canContext) {
    const chatCard = el('div', { class: 'card subtle' }, el('div', { class: 'section-title' }, 'Chat Actions'));
    const controls = el('div', { class: 'row' });

    if (canContext) {
      const ctxBtn = el('button', { class: 'btn sm', type: 'button' }, 'Attach Task to Next Message');
      ctxBtn.addEventListener('click', () => void attachTaskContext(task));
      controls.append(ctxBtn);
    }

    if (canMessage) {
      const msgInput = el('input', {
        class: 'input',
        type: 'text',
        placeholder: 'Send a follow-up instruction about this task...',
        style: 'flex:1;min-width:180px',
      }) as HTMLInputElement;
      const sendBtn = el('button', { class: 'btn primary sm', type: 'button' }, 'Send to Chat');
      const doSend = () => {
        if (!msgInput.value.trim()) return;
        const text = msgInput.value;
        msgInput.value = '';
        void sendTaskMessage(task, text);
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

  // Event history
  if (task.events && task.events.length > 0) {
    const details = el(
      'details',
      { class: 'card subtle' },
      el('summary', null, `Audit Timeline (${task.events.length} events)`),
      el(
        'div',
        { class: 'event-list', style: 'margin-top:8px' },
        ...[...task.events].reverse().map((ev) =>
          el(
            'div',
            { class: 'event-row' },
            el(
              'span',
              null,
              el('strong', null, ev.action),
              ev.fromState !== ev.toState ? ` (${ev.fromState} → ${ev.toState})` : '',
              ev.actorId ? ` · ${ev.actorId}` : ''
            ),
            el('span', { class: 'muted' }, formatTimestamp(ev.createdAt))
          )
        )
      )
    );
    container.append(details);
  }

  return container;
}

function renderSidebar(tasks: AgentTaskSummary[]): HTMLElement {
  const states = ['all', 'open', 'in_progress', 'awaiting_review', 'changes_requested', 'approved', 'completed'];
  const pills = el(
    'div',
    { class: 'pill-bar' },
    ...states.map((st) => {
      const btn = el('button', { class: `pill ${stateFilter === st ? 'active' : ''}`, type: 'button' }, st.replace('_', ' '));
      btn.addEventListener('click', () => {
        stateFilter = st;
        render();
      });
      return btn;
    })
  );

  const filtered = stateFilter === 'all' ? tasks : tasks.filter((t) => t.state === stateFilter);
  const refreshBtn = el('button', { class: 'btn sm', type: 'button', disabled: busy }, '↻');
  refreshBtn.addEventListener('click', () => void refreshBoard());

  const list = el('div', { style: 'display:flex;flex-direction:column;gap:6px' });
  if (filtered.length === 0) {
    list.append(el('div', { class: 'empty-state' }, 'No tasks match this filter.'));
  } else {
    for (const item of filtered) {
      const btn = el(
        'button',
        { class: `list-item ${item.taskId === selectedTaskId ? 'active' : ''}`, type: 'button' },
        el('strong', { style: 'font-size:12.5px' }, item.title),
        el(
          'div',
          { class: 'row' },
          el('span', { class: stateBadgeClass(item.state) }, item.state),
          el('span', { class: 'mono muted' }, item.taskId),
          (item.openRequestCount ?? 0) > 0 ? el('span', { class: 'badge warning' }, 'input') : null
        )
      );
      btn.addEventListener('click', () => void selectBoardTask(item.taskId));
      list.append(btn);
    }
  }

  return el(
    'aside',
    { class: 'sidebar' },
    el('div', { class: 'row-between' }, el('span', { class: 'section-title' }, `Tasks (${filtered.length})`), refreshBtn),
    pills,
    list
  );
}

function inlineQuestion(task: AgentTask, request: TaskInputRequest) {
  const field = request.fields[0];
  if (request.fields.length !== 1 || field.kind !== 'choice' || !field.options?.length || field.options.length > 4) {
    return renderInputRequestCard(task, request, true);
  }
  const options = field.options.map(option => {
    const button = el('button', { class: 'btn', type: 'button', disabled: busy }, option);
    button.onclick = () => void submitInputRequest(task.taskId, request, { [field.key]: option });
    return button;
  });
  return el('div', { class: 'inline-question' }, request.prompt, el('div', { class: 'row' }, ...options));
}

function render() {
  const root = document.getElementById('app');
  if (!root) return;
  root.innerHTML = '';

  if (loading && !payload) {
    root.append(el('div', { class: 'shell' }, el('div', { class: 'empty-state' }, 'Loading Cyberdyne task...')));
    return;
  }

  if (!payload) {
    root.append(el('div', { class: 'shell' }, el('div', { class: 'empty-state' }, 'No task data received.')));
    return;
  }

  if (payload.mode === 'board') {
    const tasks = payload.tasks ?? [];
    const shell = el(
      'div',
      { class: 'shell split' },
      renderSidebar(tasks),
      payload.task
        ? renderTaskDetail(payload.task)
        : el('div', { class: 'empty-state' }, tasks.length === 0 ? 'No tasks in this workspace yet.' : 'Select a task to inspect.')
    );
    root.append(shell);
    return;
  }

  const open = payload.webBaseUrl ? (id?: string) => void openInCyberdyne(taskWebUrl(id)!) : null;
  if (payload.mode === 'list' || payload.task) {
    const task = payload.task;
    const card = task ? taskCard(task, open, payload.wakeTargets) : taskList(payload.tasks ?? [], open, payload.wakeTargets);
    if (statusBanner) {
      card.append(el('div', { class: 'inline-status', role: 'status' },
        statusBanner.openUrl ? 'This host blocked the action. Open the task in Cyberdyne to continue.' : statusBanner.text));
    }
    if (task) {
      const request = task.requests?.find(r => r.isOpen);
      if (request) card.append(inlineQuestion(task, request));
      else appendActions(card, task, true);
    }
    root.append(card);
  } else {
    root.append(el('div', { class: 'shell compact' }, el('div', { class: 'empty-state' }, 'Task not found.')));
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
  const data = extractStructured<TaskUiPayload>(result);
  if (data) {
    payload = data;
    selectedTaskId = data.task?.taskId ?? data.tasks?.[0]?.taskId ?? null;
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

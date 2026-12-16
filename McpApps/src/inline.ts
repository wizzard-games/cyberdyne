import { el } from './shared';
import mark from './status.svg';
import antigravity from '../../wwwroot/agents/antigravity.svg';
import claude from '../../wwwroot/agents/claude.svg';
import codex from '../../wwwroot/agents/codex.svg';
import type { AgentTask, AgentTaskSummary, TaskAgent, WakeTarget } from './types';

type Open = (taskId?: string) => void;

function count(n: number, label: string) {
  return `${n} ${label}${n === 1 ? '' : 's'}`;
}

function age(iso: string) {
  const minutes = Math.floor((Date.now() - Date.parse(iso)) / 60000);
  if (!Number.isFinite(minutes)) return '';
  if (minutes < 1) return 'Just now';
  if (minutes < 60) return minutes + 'm ago';
  if (minutes < 1440) return Math.floor(minutes / 60) + 'h ago';
  return Math.floor(minutes / 1440) + 'd ago';
}

function status(task: AgentTask | AgentTaskSummary) {
  return task.openRequestCount || ('needsInput' in task && task.needsInput) ? 'needs_input' : task.state;
}

function label(state: string) {
  return state.charAt(0).toUpperCase() + state.slice(1).replaceAll('_', ' ');
}

// The web app keeps the same map in Components/Workspace/AgentIcon.razor.
const agentIcons = new Map([['claude-code', claude], ['claude-ai', claude], ['codex', codex], ['antigravity', antigravity]]);

export function agentName(agent: TaskAgent) {
  const svg = agentIcons.get(agent.harness ?? '');
  if (!svg) return label(agent.label);
  const name = el('i', { class: 'agent-icon', role: 'img', 'aria-label': agent.label, title: agent.actorId ?? agent.label });
  name.innerHTML = svg; // Static bundled SVG only.
  return name;
}

function icon(path: string) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  const line = document.createElementNS(svg.namespaceURI, 'path');
  line.setAttribute('d', path);
  svg.append(line);
  return svg;
}

function card(title: string, state: string, caption: string, meta: Array<string | Node>, detail: HTMLElement | null,
              open: Open | null, taskId?: string) {
  const logo = el('span', { 'aria-hidden': 'true' });
  logo.innerHTML = mark; // Static bundled SVG only.
  const text = el('div', { class: 'inline-title' }, el('strong', { title }, title),
    el('small', null, el('span', null, caption), ...meta.flatMap(part => [' · ', part])));
  const heading = el(detail ? 'summary' : 'div', { class: 'inline-heading' }, logo, text,
    detail ? icon('m6 9 6 6 6-6') : null);
  const root = el('article', { class: 'inline-task', 'data-state': state },
    detail ? el('details', null, heading, detail) : heading);
  if (open) {
    const name = 'Open in Cyberdyne';
    const link = el('button', { class: 'inline-open', title: name, 'aria-label': name },
      icon('M14 4h6v6m0-6L10 14m0-9H5a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-5'));
    link.onclick = () => open(taskId);
    root.append(link);
  }
  return root;
}

function indicators(id: string, targets: WakeTarget[]) {
  return targets.filter(t => t.taskId === id).map(t =>
    el('code', { class: 'wake ' + t.tone, title: t.conversation },
      [t.harness, t.conversation.slice(0, 8), t.status, t.delivery].join(' · ')));
}

export function taskCard(task: AgentTask, open: Open | null, targets: WakeTarget[] = []) {
  const state = status(task);
  const agent = task.lease && !task.lease.isExpired ? task.claimedBy : null;
  const previews = task.attachments?.filter(a => a.isImage).length ?? 0;
  const meta = state === 'needs_input' ? [count(task.openRequestCount ?? 1, 'question')]
    : state === 'awaiting_review' && previews ? [count(previews, 'preview')]
    : [agent ? agentName(agent) : '', age(task.updatedAt)].filter(part => part !== '');
  const summary = (state === 'changes_requested' && task.review?.feedback) || task.review?.summary || task.description;
  return card(task.title, state, label(state), [...indicators(task.taskId, targets), ...meta],
    summary ? el('p', { class: 'inline-description' }, summary) : null, open, task.taskId);
}

export function taskList(tasks: AgentTaskSummary[], open: Open | null, targets: WakeTarget[] = []) {
  const counts = new Map<string, number>();
  for (const task of tasks) {
    const key = status(task);
    counts.set(key, (counts.get(key) ?? 0) + 1);
  }
  const priority = ['needs_input', 'awaiting_review', 'changes_requested', 'in_progress', 'open', 'approved', 'completed'];
  const states = [...new Set([...priority, ...counts.keys()])].filter(key => counts.has(key));
  const captions = states.slice(0, 2).map(key => {
    const n = counts.get(key)!;
    return n + ' ' + (key === 'needs_input' && n > 1 ? 'need input' : key.replaceAll('_', ' '));
  });
  const rows = el('div', { class: 'inline-rows' });
  for (const task of tasks) {
    const row = el(open ? 'button' : 'div', { 'data-state': status(task) },
      task.title, ...indicators(task.taskId, targets), el('span', null, label(status(task))));
    if (open) row.onclick = () => open(task.taskId);
    rows.append(row);
  }
  const root = card(count(tasks.length, 'task'), states[0] ?? 'open', captions[0] ?? '',
    captions.slice(1), tasks.length ? rows : null, open);
  root.classList.add('inline-list');
  return root;
}

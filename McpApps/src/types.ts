export interface TaskLeaseInfo {
  holder: string;
  agentKey?: string | null;
  token?: string | null;
  acquiredAt?: string;
  expiresAt: string;
  isExpired: boolean;
}

export interface TaskWorktreeBinding {
  path?: string | null;
  branch?: string | null;
  baseSha?: string | null;
  headSha?: string | null;
}

export interface TaskReviewPacket {
  summary?: string | null;
  diffSummary?: string | null;
  testsRun?: string | null;
  artifacts?: string[];
  feedback?: string | null;
  reviewedBy?: string | null;
}

export interface TaskAttachment {
  attachmentId: string;
  taskId: string;
  fileName: string;
  contentType: string;
  sizeBytes: number;
  sha256: string;
  description?: string | null;
  addedBy?: string | null;
  createdAt: string;
  role: string;
  isImage: boolean;
  resource: string;
}

export interface TaskInputField {
  key: string;
  label: string;
  kind: 'choice' | 'bool' | 'text' | 'comments' | string;
  options?: string[];
  required: boolean;
}

export interface TaskInputAnswer {
  values: Record<string, string>;
  answeredBy: string;
  answeredAt: string;
}

export interface TaskInputRequest {
  requestId: string;
  taskId: string;
  prompt: string;
  fields: TaskInputField[];
  attachmentIds?: string[];
  humanOnly: boolean;
  state: string;
  askedBy?: string | null;
  agentKey?: string | null;
  createdAt: string;
  answer?: TaskInputAnswer | null;
  isOpen: boolean;
}

export interface AgentTaskEvent {
  eventId: number;
  action: string;
  actorId?: string | null;
  agentKey?: string | null;
  fromState: string;
  toState: string;
  createdAt: string;
}

export interface TaskAgent {
  harness?: string | null;
  actorId?: string | null;
  label: string;
}

export interface AgentTask {
  workspaceKey: string;
  taskId: string;
  title: string;
  description: string;
  state: string;
  priority: number;
  requiredAgentKey?: string | null;
  lease?: TaskLeaseInfo | null;
  worktree?: TaskWorktreeBinding | null;
  review?: TaskReviewPacket | null;
  createdAt: string;
  updatedAt: string;
  events?: AgentTaskEvent[];
  attachments?: TaskAttachment[];
  requests?: TaskInputRequest[];
  hasActiveLease?: boolean;
  hasExpiredLease?: boolean;
  openRequestCount?: number;
  needsInput?: boolean;
  createdBy?: TaskAgent | null;
  claimedBy?: TaskAgent | null;
}

export interface AgentTaskSummary {
  taskId: string;
  title: string;
  state: string;
  priority: number;
  requiredAgentKey?: string | null;
  lease?: TaskLeaseInfo | null;
  branch?: string | null;
  worktreePath?: string | null;
  attachmentCount: number;
  updatedAt: string;
  openRequestCount?: number;
  resource?: string;
  createdBy?: string | null;
  claimedBy?: string | null;
}

export interface WakeTarget {
  taskId: string;
  harness: string;
  conversation: string;
  status: string;
  delivery: string;
  tone: string;
}

export interface TaskUiPayload {
  wakeTargets?: WakeTarget[];
  mode: 'task' | 'list' | 'board';
  workspaceKey: string;
  task?: AgentTask | null;
  tasks?: AgentTaskSummary[];
  message?: string | null;
  // Origin of the Cyberdyne web app, e.g. http://localhost:9003. Absent from action results.
  webBaseUrl?: string | null;
}

export interface AssetTaskContext {
  taskId: string;
  title: string;
  state: string;
  priority: number;
  reviewSummary?: string | null;
  reviewFeedback?: string | null;
  reviewedBy?: string | null;
}

export interface AssetGroup {
  task: AssetTaskContext;
  attachments: TaskAttachment[];
}

export interface AssetDetail {
  attachment: TaskAttachment;
  task?: AssetTaskContext | null;
  previewText?: string | null;
  previewDataUrl?: string | null;
  contentTruncated?: boolean;
  needsFetch?: boolean;
}

export interface AssetUiPayload {
  mode: 'asset' | 'gallery';
  workspaceKey: string;
  asset?: AssetDetail | null;
  groups?: AssetGroup[];
  message?: string | null;
}

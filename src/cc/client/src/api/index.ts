import { ApiError, send } from "./http";
import { followEvents, readSse, type SseFrame } from "./sse";
import type {
  Bootstrap,
  DiffRow,
  Health,
  HistoryMessage,
  JobTicket,
  ModelTest,
  ModelView,
  ProjectView,
  SessionDigest,
  TurnState,
} from "./types";

export { ApiError };
export type { SseFrame };
export type {
  Bootstrap,
  DiffRow,
  Health,
  HistoryMessage,
  JobTicket,
  ModelTest,
  ModelView,
  ProjectView,
  SessionDigest,
  TurnState,
};

const turnEvents = [
  "text_delta", "thinking_delta", "tool_start", "tool_status", "tool_end", "tool_result_preview",
  "mode_changed", "plan_ready", "permission_request", "playbook_permission_request",
  "toggle_mode_request", "user_input_request", "usage", "sub_agent_log",
  "compaction_started", "compacting", "compaction", "checkpoint_started", "checkpoint",
  "thinking_changed", "output_truncated", "escalated", "error", "done",
];

export const api = {
  bootstrap: () => send<Bootstrap>("GET", "/api/v1/panel/bootstrap"),
  saveBootstrap: (body: { role?: string; wizard_complete?: boolean }) =>
    send<Bootstrap>("PUT", "/api/v1/panel/bootstrap", body),
  health: () => send<Health>("GET", "/api/v1/panel/health"),
  model: () => send<ModelView>("GET", "/api/v1/panel/model"),
  saveModel: (body: { source?: string; endpoint?: string; model?: string; api_key?: string }) =>
    send<ModelView>("PUT", "/api/v1/panel/model", body),
  testModel: () => send<ModelTest>("POST", "/api/v1/panel/model/test", {}),
  project: () => send<ProjectView>("GET", "/api/v1/panel/project"),
  saveProject: (body: { path: string; mode?: string; confirm_root?: boolean }) =>
    send<ProjectView>("PUT", "/api/v1/panel/project", body),
  startAgent: () => send<{ accepting: boolean }>("POST", "/api/v1/panel/agent/start", {}),
  stopAgent: () => send<{ accepting: boolean }>("POST", "/api/v1/panel/agent/stop", {}),
  startJob: (command: string, confirmToken?: string) =>
    send<JobTicket>("POST", "/api/v1/panel/jobs", { command, confirm_token: confirmToken }),
  sessions: () => send<{ sessions: SessionDigest[] }>("GET", "/api/v1/sessions"),
  createSession: () => send<{ session_id: string; model: string }>("POST", "/api/v1/sessions", {}),
  deleteSession: (id: string) => send<void>("DELETE", `/api/v1/sessions/${id}`),
  messages: (id: string) => send<{ messages: HistoryMessage[] }>("GET", `/api/v1/sessions/${id}/messages`),
  turn: (id: string) => send<TurnState>("GET", `/api/v1/sessions/${id}/turn`),
  setMode: (id: string, mode: "plan" | "build") =>
    send<{ mode: string }>("POST", `/api/v1/sessions/${id}/turn`, { mode }),
  abort: (id: string) => send<void>("POST", `/api/v1/sessions/${id}/turn`, { abort: true }),
  diffs: (id: string) => send<{ diffs: DiffRow[] }>("GET", `/api/v1/sessions/${id}/diffs`),
  diff: (id: string, toolCallId: string) =>
    send<{ before?: string; after?: string; file_path: string }>(
      "GET",
      `/api/v1/sessions/${id}/diffs/${encodeURIComponent(toolCallId)}`,
    ),

  async postTurn(id: string, body: unknown, onFrame: (frame: SseFrame) => void): Promise<void> {
    const res = await fetch(`/api/v1/sessions/${id}/turn`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "X-OpenMono-Request": "1",
        "X-OpenMono-Detach": "1",
      },
      body: JSON.stringify(body),
    });
    if (res.status === 204) return;
    if (!res.ok) {
      const text = await res.text();
      const parsed = text ? JSON.parse(text) as Record<string, unknown> : {};
      const code = typeof parsed.error === "string" ? parsed.error : "request_failed";
      const detail = typeof parsed.detail === "string" ? parsed.detail : undefined;
      throw new ApiError(res.status, code, detail, parsed);
    }
    if (!res.body) return;
    for await (const frame of readSse(res.body)) onFrame(frame);
  },

  followSession(id: string, after: number, onFrame: (frame: SseFrame) => void): () => void {
    return followEvents(`/api/v1/sessions/${id}/events?after=${after}`, turnEvents, onFrame);
  },

  async readJobLog(id: string, onFrame: (frame: SseFrame) => void): Promise<void> {
    const res = await fetch(`/api/v1/panel/jobs/${id}/logs?after=0`);
    if (!res.ok || !res.body) return;
    for await (const frame of readSse(res.body)) onFrame(frame);
  },

  followLogs(source: string, onFrame: (frame: SseFrame) => void): () => void {
    return followEvents(`/api/v1/panel/logs?source=${encodeURIComponent(source)}`, ["log"], onFrame);
  },
};

export type Bootstrap = {
  role: string;
  os: string;
  arch: string;
  version: string;
  revision: string;
  port: number;
  bind: string;
  docker: boolean;
  inference_supported: boolean;
  wizard_complete: boolean;
  cli_present: boolean;
  data_directory: string;
};

export type Health = {
  agent: { state: string; accepting: boolean };
  model: { state: string; endpoint?: string; model_id?: string; latency_ms?: number };
  inference_process: { state: string; backend?: string | null };
  tunnel: { state: string; public_endpoint?: string | null };
  gpu: { name?: string } | null;
  settings_drift: boolean;
  host_bridge: { state: string };
};

export type ModelView = {
  source: string;
  endpoint: string;
  model: string;
  api_key_set: boolean;
  active_provider?: string | null;
};

export type ModelTest = { ok: boolean; model_id?: string | null; failure?: string | null };

export type ProjectView = {
  path?: string | null;
  mode: string;
  docker_available: boolean;
  confirm_root: boolean;
};

export type SessionDigest = {
  session_id: string;
  title: string;
  model: string;
  message_count: number;
  turn_count: number;
  started_at: string;
  last_activity_at: string;
};

export type HistoryMessage = {
  role: string;
  content?: string;
  toolCalls?: { id: string; name: string; arguments?: string }[];
};

export type TurnState = {
  busy: boolean;
  last_seq: number;
  pending: { id: string; kind: string }[];
};

export type DiffRow = {
  tool_call_id: string;
  file_path: string;
  is_creation: boolean;
  status: string;
  timestamp: string;
};

export type JobTicket = {
  job_id?: string;
  command?: string;
  state?: string;
  error?: string;
  detail?: string;
  confirm_token?: string;
  expires_at?: string;
};

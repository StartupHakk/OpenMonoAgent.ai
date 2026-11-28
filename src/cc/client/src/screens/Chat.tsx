import { useEffect, useState } from "react";
import { api, ApiError, type Health, type HistoryMessage, type SseFrame } from "../api";
import { errorText } from "../App";

type Pause =
  | { kind: "permission"; id: string; tool: string; summary: string; dangerous: boolean; at: number }
  | { kind: "playbook"; id: string; name: string; steps: string; tools: string; modeSwitch: boolean; at: number }
  | { kind: "plan"; plan: string; at: number }
  | { kind: "question"; id: string; question: string; at: number }
  | { kind: "host"; id: string; command: string; cwd: string; asRoot: boolean; at: number }
  | { kind: "mode"; id: string; reason: string; at: number };

type ToolCard = {
  id: string;
  name: string;
  summary: string;
  status: string;
  ok?: boolean;
  reason?: string;
  preview?: string;
  logs: string[];
};

type Row =
  | { kind: "user"; text: string }
  | { kind: "assistant"; text: string; thinking: string }
  | { kind: "tool"; tool: ToolCard }
  | { kind: "note"; text: string }
  | { kind: "error"; text: string };

export function Chat({
  sessionId, go, health, onHealth,
}: {
  sessionId: string;
  go: (to: string) => void;
  health: Health | null;
  onHealth: () => void;
}) {
  const [id, setId] = useState(sessionId === "new" ? "" : sessionId);
  const [rows, setRows] = useState<Row[]>([]);
  const [pause, setPause] = useState<Pause | null>(null);
  const [draft, setDraft] = useState("");
  const [streaming, setStreaming] = useState(false);
  const [mode, setMode] = useState<"plan" | "build">("plan");
  const [note, setNote] = useState("");
  const [usage, setUsage] = useState("");
  const [diffText, setDiffText] = useState("");
  const [now, setNow] = useState(Date.now());

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    let stop = () => {};
    let cancelled = false;
    (async () => {
      let sid = sessionId;
      if (sid === "new") {
        const created = await api.createSession();
        sid = created.session_id;
        if (cancelled) return;
        setId(sid);
        go(`/chat/${sid}`);
        return;
      }
      setId(sid);
      const history = await api.messages(sid);
      if (cancelled) return;
      setRows(history.messages.map(fromHistory));
      const turn = await api.turn(sid);
      const stored = sessionStorage.getItem(`oma-seq-${sid}`);
      const after = stored ? Number(stored) : turn.last_seq;
      const savedPause = sessionStorage.getItem(`oma-pause-${sid}`);
      if (savedPause && turn.pending.some((p) => savedPause.includes(p.id))) {
        setPause(JSON.parse(savedPause) as Pause);
      }
      if (turn.busy || turn.pending.length > 0) {
        setStreaming(turn.busy);
        stop = api.followSession(sid, Number.isFinite(after) ? after : 0, (frame) => apply(sid, frame));
      }
    })().catch((err) => setNote(errorText(err, "Couldn’t open that chat.")));
    return () => { cancelled = true; stop(); };
  }, [sessionId]);

  const apply = (sid: string, frame: SseFrame) => {
    if (frame.id !== undefined) sessionStorage.setItem(`oma-seq-${sid}`, String(frame.id));
    const data = parse(frame.data);
    if (frame.event === "text_delta") appendText(String(data.content ?? ""));
    else if (frame.event === "thinking_delta") appendThinking(String(data.content ?? ""));
    else if (frame.event === "tool_start") {
      setRows((prev) => [...prev, {
        kind: "tool",
        tool: { id: String(data.id), name: String(data.name), summary: String(data.summary ?? ""), status: "running", logs: [] },
      }]);
    } else if (frame.event === "tool_status") updateTool(String(data.id), (tool) => ({ ...tool, status: String(data.status ?? tool.status) }));
    else if (frame.event === "tool_end") updateTool(String(data.id), (tool) => ({
      ...tool,
      ok: Boolean(data.ok),
      status: data.ok ? "ok" : "failed",
      reason: data.reason ? String(data.reason) : tool.reason,
    }));
    else if (frame.event === "tool_result_preview") updateTool(String(data.id), (tool) => ({ ...tool, preview: String(data.preview ?? "") }));
    else if (frame.event === "sub_agent_log") {
      setRows((prev) => {
        const next = [...prev];
        for (let i = next.length - 1; i >= 0; i--) {
          const row = next[i];
          if (row?.kind === "tool" && row.tool.status === "running") {
            next[i] = { kind: "tool", tool: { ...row.tool, logs: [...row.tool.logs, String(data.line ?? "")] } };
            break;
          }
        }
        return next;
      });
    } else if (frame.event === "permission_request") remember(sid, {
      kind: "permission", id: String(data.id), tool: String(data.tool ?? "Tool"), summary: String(data.summary ?? ""), dangerous: Boolean(data.dangerous), at: Date.now(),
    });
    else if (frame.event === "playbook_permission_request") remember(sid, {
      kind: "playbook",
      id: String(data.id),
      name: String(data.playbookName ?? "Playbook"),
      steps: listField(data.steps, "id"),
      tools: listField(data.tools, "name"),
      modeSwitch: Boolean(data.requiresModeSwitch),
      at: Date.now(),
    });
    else if (frame.event === "plan_ready") remember(sid, { kind: "plan", plan: String(data.plan ?? ""), at: Date.now() });
    else if (frame.event === "user_input_request" && data.kind === "host_exec") remember(sid, {
      kind: "host", id: String(data.id), command: String(data.command ?? ""), cwd: String(data.cwd ?? ""), asRoot: Boolean(data.as_root), at: Date.now(),
    });
    else if (frame.event === "user_input_request") remember(sid, { kind: "question", id: String(data.id), question: String(data.question ?? ""), at: Date.now() });
    else if (frame.event === "toggle_mode_request") remember(sid, { kind: "mode", id: String(data.id), reason: String(data.reason ?? ""), at: Date.now() });
    else if (frame.event === "mode_changed") setMode(data.mode === "build" ? "build" : "plan");
    else if (frame.event === "usage") {
      const used = Number(data.total_tokens ?? 0);
      const window = Number(data.context_window ?? 0);
      const tps = Number(data.gen_tps ?? 0);
      setUsage(`${Math.round(used / 1000)}k / ${Math.round(window / 1000)}k${tps ? ` · ${tps.toFixed(1)} tok/s` : ""}`);
    } else if (frame.event === "compaction_started" || frame.event === "checkpoint_started" || frame.event === "compacting") {
      setRows((prev) => [...prev, { kind: "note", text: "Compacting context…" }]);
    } else if (frame.event === "compaction" || frame.event === "checkpoint") {
      setRows((prev) => [...prev, { kind: "note", text: String(data.title ?? "Context updated") }]);
    } else if (frame.event === "output_truncated") setRows((prev) => [...prev, { kind: "note", text: "The reply was cut off" }]);
    else if (frame.event === "escalated") setRows((prev) => [...prev, { kind: "note", text: `The agent stopped and is waiting for you. ${data.kind ?? ""} ${data.error_code ?? ""}`.trim() }]);
    else if (frame.event === "error") setRows((prev) => [...prev, { kind: "error", text: String(data.message ?? "The turn failed.") }]);
    else if (frame.event === "done") {
      setStreaming(false);
      setPause(null);
      sessionStorage.removeItem(`oma-pause-${sid}`);
    }
  };

  const send = async (body: unknown) => {
    if (!id) return;
    setStreaming(true);
    setNote("");
    setPause(null);
    try {
      await api.postTurn(id, body, (frame) => apply(id, frame));
    } catch (err) {
      if (err instanceof ApiError && err.code === "agent_stopped") setNote("The agent is stopped.");
      else if (err instanceof ApiError && err.code === "session_busy") setNote("The agent is still working.");
      else if (err instanceof ApiError && err.code === "events_expired") {
        const history = await api.messages(id);
        setRows(history.messages.map(fromHistory));
        const turn = await api.turn(id);
        api.followSession(id, turn.last_seq, (frame) => apply(id, frame));
      } else setNote(errorText(err, "The turn failed."));
    } finally {
      setStreaming(false);
      void api.diffs(id).then(async (list) => {
        const last = list.diffs?.[list.diffs.length - 1];
        if (!last) { setDiffText(""); return; }
        const full = await api.diff(id, last.tool_call_id);
        setDiffText(`${full.file_path}\n\n${full.after ?? full.before ?? ""}`);
      }).catch(() => undefined);
    }
  };

  const stopped = health?.agent.accepting === false;
  const expired = pause ? now - pause.at > 10 * 60 * 1000 : false;
  setRowsSafe = setRows;
  setPauseSafe = setPause;

  return (
    <div className="grid gap-4 lg:grid-cols-[1fr_18rem]">
      <section className="space-y-3">
        <div className="flex items-center justify-between gap-3">
          <p className="text-sm text-[var(--muted)]">{usage}</p>
          <button className="btn secondary" type="button" onClick={() => {
            const next = mode === "plan" ? "build" : "plan";
            if (id) void api.setMode(id, next).then((r) => setMode(r.mode === "build" ? "build" : "plan"));
          }}>{mode === "plan" ? "Plan" : "Build"}</button>
        </div>
        {stopped && (
          <p className="card">The agent is stopped. <button className="btn ml-2" type="button" onClick={() => { api.startAgent().then(onHealth).catch(() => setNote("Couldn’t start the agent.")); }}>Start</button></p>
        )}
        {note && <p>{note}</p>}
        <div className="space-y-3">
          {rows.length === 0 && <p className="text-[var(--muted)]">Ask for something. The agent will look around before it changes files.</p>}
          {rows.map((row, i) => <Transcript key={i} row={row} />)}
        </div>
        {pause && !expired && <Approval pause={pause} busy={streaming} onSend={(body) => void send(body)} />}
        {pause && expired && <p>The wait expired. Send a message to continue.</p>}
        <form className="flex gap-2" onSubmit={(e) => {
          e.preventDefault();
          const text = draft.trim();
          if (!text || streaming || pause) return;
          setDraft("");
          setRows((prev) => [...prev, { kind: "user", text }]);
          void send({ message: text });
        }}>
          <textarea className="field min-h-16" value={draft} disabled={stopped || streaming || Boolean(pause)} onChange={(e) => setDraft(e.target.value)} />
          <button className="btn" type="submit" disabled={stopped || streaming || Boolean(pause) || !draft.trim()}>Send</button>
          {streaming && <button className="btn secondary" type="button" onClick={() => { if (id) void api.abort(id); setStreaming(false); }}>Stop</button>}
        </form>
      </section>
      <aside className="card text-sm">
        <h3 className="font-semibold">Changes</h3>
        <pre className="mt-2 max-h-96 overflow-auto whitespace-pre-wrap">{diffText || "No file changes yet."}</pre>
      </aside>
    </div>
  );
}

function remember(sid: string, pause: Pause) {
  sessionStorage.setItem(`oma-pause-${sid}`, JSON.stringify(pause));
  setPauseSafe(pause);
}

function Approval({ pause, busy, onSend }: { pause: Pause; busy: boolean; onSend: (body: unknown) => void }) {
  const [answer, setAnswer] = useState("");
  if (pause.kind === "permission") {
    return (
      <div className={`card space-y-2 ${pause.dangerous ? "border-red-500" : ""}`}>
        <h3 className={pause.dangerous ? "font-semibold text-red-600" : "font-semibold"}>{pause.tool}</h3>
        <p>{pause.summary}</p>
        <div className="flex flex-wrap gap-2">
          <button className="btn" disabled={busy} type="button" onClick={() => onSend({ permission: { id: pause.id, decision: "allow", scope: "once" } })}>Allow once</button>
          <button className="btn secondary" disabled={busy} type="button" onClick={() => onSend({ permission: { id: pause.id, decision: "allow", scope: "session" } })}>Allow for this chat</button>
          <button className="btn secondary" disabled={busy} type="button" onClick={() => onSend({ permission: { id: pause.id, decision: "deny", scope: "once" } })}>Deny</button>
        </div>
      </div>
    );
  }
  if (pause.kind === "playbook") {
    return (
      <div className="card space-y-2">
        <h3 className="font-semibold">{pause.name}</h3>
        <p>Steps: {pause.steps}</p>
        <p>Tools: {pause.tools}</p>
        {pause.modeSwitch && <p>This will switch to Build mode.</p>}
        <div className="flex gap-2">
          <button className="btn" disabled={busy} type="button" onClick={() => onSend({ playbookPermission: { id: pause.id, decision: "approve" } })}>Run it</button>
          <button className="btn secondary" disabled={busy} type="button" onClick={() => onSend({ playbookPermission: { id: pause.id, decision: "deny" } })}>Don’t run it</button>
        </div>
      </div>
    );
  }
  if (pause.kind === "plan") {
    return (
      <div className="card space-y-2">
        <pre className="whitespace-pre-wrap">{pause.plan}</pre>
        <div className="flex flex-wrap gap-2">
          <button className="btn" disabled={busy} type="button" onClick={() => onSend({ plan_decision: "auto" })}>Do it</button>
          <button className="btn secondary" disabled={busy} type="button" onClick={() => onSend({ plan_decision: "gated" })}>Ask me before each edit</button>
          <button className="btn secondary" disabled={busy} type="button" onClick={() => onSend({ plan_decision: "keep" })}>Keep planning</button>
        </div>
      </div>
    );
  }
  if (pause.kind === "question") {
    return (
      <form className="card space-y-2" onSubmit={(e) => { e.preventDefault(); onSend({ user_input: { id: pause.id, value: answer } }); }}>
        <p>{pause.question}</p>
        <input className="field" value={answer} onChange={(e) => setAnswer(e.target.value)} />
        <button className="btn" disabled={busy} type="submit">Send</button>
      </form>
    );
  }
  if (pause.kind === "host") {
    const choices: [string, string][] = [
      ["Allow once", "allow once"],
      ["Allow for this chat", "allow all for session"],
      ["Allow 30 minutes", "allow 30m"],
      ["Allow today", "allow today"],
      ["Deny", "deny"],
      ["Stop host mode", "deny all"],
    ];
    return (
      <div className="card space-y-2">
        <p className="font-semibold">{pause.command}</p>
        {pause.cwd && <p>{pause.cwd}</p>}
        {pause.asRoot && <p>Runs as administrator</p>}
        <div className="flex flex-wrap gap-2">
          {choices.map(([label, value]) => (
            <button key={value} className="btn secondary" disabled={busy} type="button" onClick={() => onSend({ user_input: { id: pause.id, value } })}>{label}</button>
          ))}
        </div>
      </div>
    );
  }
  return (
    <div className="card space-y-2">
      <p>{pause.reason}</p>
      <div className="flex gap-2">
        <button className="btn" disabled={busy} type="button" onClick={() => onSend({ toggle_mode: { id: pause.id, decision: "approve" } })}>Switch</button>
        <button className="btn secondary" disabled={busy} type="button" onClick={() => onSend({ toggle_mode: { id: pause.id, decision: "deny" } })}>Stay</button>
      </div>
    </div>
  );
}

function Transcript({ row }: { row: Row }) {
  if (row.kind === "user") return <p className="card">{row.text}</p>;
  if (row.kind === "assistant") {
    return (
      <div className="space-y-1">
        {row.thinking && <p className="text-sm text-[var(--muted)]">{row.thinking}</p>}
        <p className="whitespace-pre-wrap">{row.text}</p>
      </div>
    );
  }
  if (row.kind === "tool") {
    return (
      <div className="card text-sm">
        <p className="font-medium">{row.tool.name} · {row.tool.status}</p>
        <p>{row.tool.summary}</p>
        {row.tool.reason && <p>{row.tool.reason}</p>}
        {row.tool.preview && <pre className="mt-2 whitespace-pre-wrap">{row.tool.preview}</pre>}
        {row.tool.logs.length > 0 && <pre className="mt-2 whitespace-pre-wrap">{row.tool.logs.join("\n")}</pre>}
      </div>
    );
  }
  if (row.kind === "error") return <p className="text-red-600">{row.text}</p>;
  return <p className="text-sm text-[var(--muted)]">{row.text}</p>;
}

function fromHistory(message: HistoryMessage): Row {
  if (message.role === "user") return { kind: "user", text: message.content ?? "" };
  return { kind: "assistant", text: message.content ?? "", thinking: "" };
}

function appendText(content: string) {
  setRowsSafe((prev) => {
    const next = [...prev];
    const last = next[next.length - 1];
    if (last?.kind === "assistant") next[next.length - 1] = { ...last, text: last.text + content };
    else next.push({ kind: "assistant", text: content, thinking: "" });
    return next;
  });
}

function appendThinking(content: string) {
  setRowsSafe((prev) => {
    const next = [...prev];
    const last = next[next.length - 1];
    if (last?.kind === "assistant") next[next.length - 1] = { ...last, thinking: last.thinking + content };
    else next.push({ kind: "assistant", text: "", thinking: content });
    return next;
  });
}

function updateTool(id: string, change: (tool: ToolCard) => ToolCard) {
  setRowsSafe((prev) => prev.map((row) => row.kind === "tool" && row.tool.id === id ? { kind: "tool", tool: change(row.tool) } : row));
}

let setRowsSafe: (fn: (prev: Row[]) => Row[]) => void = () => {};
let setPauseSafe: (pause: Pause | null) => void = () => {};

function parse(data: string): Record<string, unknown> {
  try { return JSON.parse(data) as Record<string, unknown>; } catch { return {}; }
}

function listField(value: unknown, key: string): string {
  if (!Array.isArray(value)) return "";
  return value.map((item) => {
    if (item && typeof item === "object" && key in item) return String((item as Record<string, unknown>)[key]);
    return "";
  }).filter(Boolean).join(", ");
}

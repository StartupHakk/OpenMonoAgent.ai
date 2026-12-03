import type { ReactNode } from "react";
import type { Bootstrap, Health } from "../api";

const labels: Record<string, string> = {
  up: "Up",
  down: "Down",
  absent: "Absent",
  auth: "Key rejected",
  unreachable: "Can’t reach the model",
  unconfigured: "Not configured",
};

function dotClass(state: string | undefined): string {
  if (state === "up") return "bg-emerald-500";
  if (state === "down" || state === "auth" || state === "unreachable") return "bg-red-500";
  return "bg-stone-400";
}

function Dot({
  label, state, onClick,
}: { label: string; state?: string; onClick: () => void }) {
  const word = state ? (labels[state] ?? state) : "unknown";
  return (
    <button type="button" className="flex items-center gap-2 text-sm" onClick={onClick} title={word}>
      <span className={`inline-block h-2.5 w-2.5 rounded-full ${dotClass(state)}`} />
      <span>{label}</span>
      <span className="text-[var(--muted)]">{word}</span>
    </button>
  );
}

export function Shell({
  boot, health, go, wizard, onStartAgent, children,
}: {
  boot: Bootstrap;
  health: Health | null;
  go: (to: string) => void;
  wizard: boolean;
  onStartAgent: () => void;
  children: ReactNode;
}) {
  return (
    <div className="min-h-screen">
      <header className="border-b border-[var(--line)] bg-[var(--panel)]">
        <div className="mx-auto flex max-w-5xl flex-wrap items-center gap-x-6 gap-y-2 px-4 py-3">
          <button type="button" className="font-semibold" onClick={() => go("/")}>OpenMono</button>
          {!wizard && (
            <nav className="flex gap-4 text-sm">
              <button type="button" onClick={() => go("/chats")}>Chats</button>
              <button type="button" onClick={() => go("/chat/new")}>New chat</button>
              <button type="button" onClick={() => go("/connect")}>Model</button>
              <button type="button" onClick={() => go("/project")}>Project</button>
              {boot.inference_supported && boot.role !== "agent" && (
                <button type="button" onClick={() => go("/host")}>Model computer</button>
              )}
              <button type="button" onClick={() => go("/settings")}>Settings</button>
            </nav>
          )}
          <div className="ml-auto flex flex-wrap gap-4">
            <Dot
              label="Agent"
              state={health?.agent.state}
              onClick={() => {
                if (health && !health.agent.accepting) onStartAgent();
                else go("/logs?source=agent");
              }}
            />
            <Dot label="Model" state={health?.model.state} onClick={() => go("/connect")} />
            {boot.inference_supported && (
              <Dot label="Model process" state={health?.inference_process.state} onClick={() => go("/host")} />
            )}
            <Dot label="This page" state="up" onClick={() => go("/logs?source=panel")} />
          </div>
        </div>
      </header>
      <div className="mx-auto max-w-5xl px-4 py-6">{children}</div>
    </div>
  );
}

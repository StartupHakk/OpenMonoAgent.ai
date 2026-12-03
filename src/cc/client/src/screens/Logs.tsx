import { useEffect, useRef, useState } from "react";
import { api, type Health } from "../api";
import { errorText } from "../App";

export function Logs({
  source, inference, health, onHealth,
}: {
  source: string;
  inference: boolean;
  health: Health | null;
  onHealth: (health: Health) => void;
}) {
  const [lines, setLines] = useState<string[]>([]);
  const [note, setNote] = useState("");
  const [follow, setFollow] = useState(true);
  const followRef = useRef(true);
  followRef.current = follow;

  useEffect(() => {
    setLines([]);
    setNote("");
    if ((source === "inference" || source === "tunnel") && !inference) {
      setNote("Logs for the model computer are on that computer.");
      return;
    }
    return api.followLogs(source, (frame) => {
      if (frame.event !== "log" || !followRef.current) return;
      try {
        const body = JSON.parse(frame.data) as { line?: string };
        if (body.line) setLines((prev) => [...prev, body.line!].slice(-500));
      } catch {
        if (frame.data) setLines((prev) => [...prev, frame.data].slice(-500));
      }
    });
  }, [source, inference]);

  return (
    <section className="space-y-3">
      <div className="flex flex-wrap items-center gap-3">
        <h2 className="text-lg font-semibold">Logs</h2>
        <a className="text-sm underline" href="/logs?source=panel">This page</a>
        <a className="text-sm underline" href="/logs?source=agent">Agent</a>
        {inference && <a className="text-sm underline" href="/logs?source=inference">Model</a>}
        <button className="btn secondary" type="button" onClick={() => setFollow((v) => !v)}>
          {follow ? "Pause" : "Jump to latest"}
        </button>
        {health && !health.agent.accepting && (
          <button className="btn" type="button" onClick={() => {
            api.startAgent().then(() => api.health().then(onHealth)).catch((err) => setNote(errorText(err, "Couldn’t start the agent.")));
          }}>Start</button>
        )}
        {health?.agent.accepting && (
          <button className="btn secondary" type="button" onClick={() => {
            api.stopAgent().then(() => api.health().then(onHealth)).catch((err) => setNote(errorText(err, "Couldn’t stop the agent.")));
          }}>Stop</button>
        )}
      </div>
      {note && <p>{note}</p>}
      {lines.length === 0 && !note && <p>No log lines yet.</p>}
      <pre className="card max-h-[32rem] overflow-auto whitespace-pre-wrap text-sm">{lines.join("\n")}</pre>
    </section>
  );
}

import { useState } from "react";
import { api, ApiError, type Bootstrap, type Health, type SseFrame } from "../api";
import { errorText } from "../App";

export function HostCard({ boot, health }: { boot: Bootstrap; health: Health | null }) {
  const [lines, setLines] = useState<string[]>([]);
  const [note, setNote] = useState("");
  const [confirm, setConfirm] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  if (!boot.inference_supported) {
    return <p>The model runs on another computer.</p>;
  }

  const run = async (command: string, token?: string) => {
    setBusy(true);
    setNote("");
    try {
      const ticket = await api.startJob(command, token);
      setConfirm(null);
      if (ticket.job_id) await read(ticket.job_id);
    } catch (err) {
      if (err instanceof ApiError && err.code === "needs_confirm") {
        setConfirm(String(err.body.confirm_token ?? ""));
        setNote("Stop the model on this computer?");
      } else {
        setNote(errorText(err, "The command failed."));
      }
    } finally {
      setBusy(false);
    }
  };

  const read = async (id: string) => {
    setLines([]);
    await api.readJobLog(id, (frame: SseFrame) => {
      if (frame.event !== "log") return;
      try {
        const body = JSON.parse(frame.data) as { line?: string };
        if (body.line) setLines((prev) => [...prev, body.line!]);
      } catch { /* ignore a bad line */ }
    });
  };

  const up = health?.model.state === "up";
  return (
    <section className="card space-y-3">
      <h2 className="text-lg font-semibold">Model computer</h2>
      {!boot.cli_present && <p>OpenMono is not installed on this computer.</p>}
      <p>{up ? "The model is running." : "The model is stopped."} {health?.model.model_id ?? ""}</p>
      {health?.settings_drift && <p>Settings changed and are not applied yet.</p>}
      <div className="flex flex-wrap gap-2">
        <button className="btn" type="button" disabled={busy || !boot.cli_present} onClick={() => void run("start-inference")}>Start</button>
        <button className="btn secondary" type="button" disabled={busy || !boot.cli_present} onClick={() => void run("stop-inference")}>Stop</button>
        <button className="btn secondary" type="button" disabled={busy || !boot.cli_present} onClick={() => void run("upgrade-check")}>Check for updates</button>
        {confirm && (
          <button className="btn" type="button" disabled={busy} onClick={() => void run("stop-inference", confirm)}>Stop the model</button>
        )}
      </div>
      {note && <p>{note}</p>}
      {lines.length > 0 && <pre className="max-h-80 overflow-auto whitespace-pre-wrap text-sm">{lines.join("\n")}</pre>}
    </section>
  );
}

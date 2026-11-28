import { useEffect, useState } from "react";
import { api, ApiError, type Bootstrap, type ProjectView } from "../api";
import { errorText } from "../App";

export function Project({
  boot, onSaved,
}: { boot: Bootstrap; onSaved?: (view: ProjectView) => void }) {
  const [view, setView] = useState<ProjectView | null>(null);
  const [path, setPath] = useState("");
  const [mode, setMode] = useState("folder");
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState("");
  const [broad, setBroad] = useState(false);

  useEffect(() => {
    api.project().then((p) => {
      setView(p);
      setPath(p.path ?? "");
      setMode(p.docker_available ? (p.mode || "sandbox") : "folder");
    }).catch(() => setNote("Couldn’t load the project."));
  }, []);

  const save = async (confirmRoot: boolean) => {
    setBusy(true);
    setNote("");
    try {
      const saved = await api.saveProject({ path, mode, confirm_root: confirmRoot });
      setView(saved);
      setBroad(false);
      setNote("Saved.");
      onSaved?.(saved);
    } catch (err) {
      const text = errorText(err, "Couldn’t save that folder.");
      if (err instanceof ApiError && err.code === "broad_folder") setBroad(true);
      setNote(text);
    } finally {
      setBusy(false);
    }
  };

  const docker = view?.docker_available ?? boot.docker;

  return (
    <section className="card space-y-3">
      <h2 className="text-lg font-semibold">Project folder</h2>
      <label className="block text-sm">
        Path
        <input className="field mt-1" value={path} disabled={busy} onChange={(e) => { setPath(e.target.value); setBroad(false); }} />
      </label>
      {docker ? (
        <label className="block text-sm">
          Mode
          <select className="field mt-1" value={mode} disabled={busy} onChange={(e) => setMode(e.target.value)}>
            <option value="sandbox">Keep the agent in a box</option>
            <option value="folder">Work in the folder directly</option>
          </select>
        </label>
      ) : (
        <p className="text-sm">The agent can read and write this folder.</p>
      )}
      <div className="flex gap-2">
        <button className="btn" type="button" disabled={busy || !path} onClick={() => void save(false)}>Save</button>
        {broad && (
          <button className="btn secondary" type="button" disabled={busy} onClick={() => void save(true)}>Use it anyway</button>
        )}
      </div>
      {note && <p>{note}</p>}
    </section>
  );
}

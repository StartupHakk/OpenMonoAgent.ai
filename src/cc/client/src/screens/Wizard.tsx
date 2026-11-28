import { useState } from "react";
import { api, type Bootstrap } from "../api";
import { errorText } from "../App";
import { Connect } from "./Connect";
import { Project } from "./Project";

const roles = [
  ["inference", "It runs the model"],
  ["agent", "It runs the agent"],
  ["full", "It does both"],
] as const;

export function Wizard({ boot, onDone }: { boot: Bootstrap; onDone: (boot: Bootstrap) => void }) {
  const [step, setStep] = useState(1);
  const [role, setRole] = useState(boot.role === "unknown" ? "agent" : boot.role);
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState("");
  const [tested, setTested] = useState(false);
  const [savedProject, setSavedProject] = useState(false);
  const windows = boot.os === "windows" || !boot.inference_supported;

  const nextRole = async () => {
    setBusy(true);
    setNote("");
    try {
      await api.saveBootstrap({ role: windows ? "agent" : role });
      setStep(2);
    } catch (err) {
      setNote(errorText(err, "Couldn’t save that choice."));
    } finally {
      setBusy(false);
    }
  };

  const finish = async () => {
    setBusy(true);
    setNote("");
    try {
      const next = await api.saveBootstrap({ wizard_complete: true });
      onDone(next);
    } catch (err) {
      setNote(errorText(err, "Test the model and choose a project folder first."));
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="grid gap-6 md:grid-cols-[12rem_1fr]">
      <ol className="space-y-2 text-sm">
        {["This computer", "Connect the model", "Project folder"].map((label, i) => (
          <li key={label} className={step === i + 1 ? "font-semibold" : "text-[var(--muted)]"}>{i + 1}. {label}</li>
        ))}
      </ol>
      <div className="space-y-4">
        {step === 1 && (
          <section className="card space-y-3">
            <h2 className="text-lg font-semibold">This computer</h2>
            {windows ? (
              <>
                <p>It runs the agent.</p>
                <p>The model runs on another computer.</p>
              </>
            ) : (
              roles.map(([id, label]) => (
                <label key={id} className="flex items-center gap-2">
                  <input type="radio" name="role" checked={role === id} onChange={() => setRole(id)} />
                  {label}
                </label>
              ))
            )}
            <button className="btn" type="button" disabled={busy} onClick={() => void nextRole()}>Next</button>
          </section>
        )}
        {step === 2 && (
          <>
            <Connect boot={{ ...boot, role }} onOk={setTested} />
            <div className="flex gap-2">
              <button className="btn secondary" type="button" onClick={() => setStep(1)}>Back</button>
              <button className="btn" type="button" disabled={!tested} onClick={() => setStep(3)}>Next</button>
            </div>
          </>
        )}
        {step === 3 && (
          <>
            <Project boot={boot} onSaved={() => setSavedProject(true)} />
            <div className="flex gap-2">
              <button className="btn secondary" type="button" onClick={() => setStep(2)}>Back</button>
              <button className="btn" type="button" disabled={!savedProject || busy} onClick={() => void finish()}>Finish</button>
            </div>
          </>
        )}
        {note && <p>{note}</p>}
      </div>
    </div>
  );
}

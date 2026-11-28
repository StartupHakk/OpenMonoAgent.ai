import { useEffect, useState } from "react";
import { api, type Bootstrap, type ModelView } from "../api";
import { errorText } from "../App";

const sources = [
  ["local", "This computer"],
  ["remote", "Another computer I own"],
  ["openai", "OpenAI"],
  ["anthropic", "Anthropic"],
  ["ollama", "Ollama"],
] as const;

export function Connect({ boot, onOk }: { boot: Bootstrap; onOk?: (ok: boolean) => void }) {
  const [model, setModel] = useState<ModelView | null>(null);
  const [source, setSource] = useState("remote");
  const [endpoint, setEndpoint] = useState("");
  const [name, setName] = useState("");
  const [key, setKey] = useState("");
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState("");

  useEffect(() => {
    api.model().then((m) => {
      setModel(m);
      setSource(m.source || "remote");
      setEndpoint(m.endpoint || "");
      setName(m.model || "");
    }).catch(() => setNote("Couldn’t load the model settings."));
  }, []);

  const localBlocked = !boot.inference_supported || boot.os === "windows";

  const test = async () => {
    setBusy(true);
    setNote("");
    try {
      const body: { source: string; endpoint?: string; model?: string; api_key?: string } = {
        source,
        model: name,
      };
      if (source !== "local") body.endpoint = endpoint;
      if (key) body.api_key = key;
      await api.saveModel(body);
      const result = await api.testModel();
      if (result.ok) {
        setNote(`The model answered. ${result.model_id ?? ""}`.trim());
        onOk?.(true);
      } else {
        const failure = result.failure ?? "down";
        const words: Record<string, string> = {
          auth: "The key was rejected.",
          unreachable: "This computer can’t reach that address.",
          down: "The address answered, but the model is not running.",
          bad_endpoint: "Enter an address that starts with http:// or https://.",
        };
        setNote(words[failure] ?? "The model did not answer.");
        onOk?.(false);
      }
      setKey("");
      setModel(await api.model());
    } catch (err) {
      setNote(errorText(err, "Couldn’t test the model."));
      onOk?.(false);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="card space-y-3">
      <h2 className="text-lg font-semibold">Connect the model</h2>
      {!model && <p className="text-[var(--muted)]">Loading</p>}
      <label className="block text-sm">
        Source
        <select className="field mt-1" value={source} disabled={!model || busy} onChange={(e) => setSource(e.target.value)}>
          {sources.map(([id, label]) => (
            <option key={id} value={id} disabled={id === "local" && localBlocked}>{label}</option>
          ))}
        </select>
      </label>
      {source === "local" && localBlocked && (
        <p>The model runs on another computer.</p>
      )}
      {source !== "local" && (
        <label className="block text-sm">
          Address
          <input className="field mt-1" value={endpoint} disabled={busy} onChange={(e) => setEndpoint(e.target.value)} />
        </label>
      )}
      <label className="block text-sm">
        Model
        <input className="field mt-1" value={name} disabled={busy} onChange={(e) => setName(e.target.value)} />
      </label>
      <label className="block text-sm">
        Key
        <input className="field mt-1" type="password" value={key} disabled={busy} autoComplete="off" onChange={(e) => setKey(e.target.value)} />
      </label>
      <p className="text-sm text-[var(--muted)]">{model?.api_key_set ? "A key is saved" : "No key yet"}</p>
      <button className="btn" type="button" disabled={!model || busy} onClick={() => void test()}>
        {busy ? "Testing" : "Test"}
      </button>
      {note && <p>{note}</p>}
    </section>
  );
}

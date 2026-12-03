import { useEffect, useState } from "react";
import { api, type SessionDigest } from "../api";

export function Chats({ go }: { go: (to: string) => void }) {
  const [rows, setRows] = useState<SessionDigest[] | null>(null);
  const [note, setNote] = useState("");

  const load = () => {
    api.sessions()
      .then((r) => setRows(r.sessions ?? []))
      .catch(() => setNote("Couldn’t load chats."));
  };
  useEffect(load, []);

  const remove = async (id: string) => {
    if (!window.confirm("Delete this chat?")) return;
    try {
      await api.deleteSession(id);
      load();
    } catch {
      setNote("Couldn’t delete that chat.");
    }
  };

  return (
    <section className="space-y-3">
      <div className="flex items-center justify-between">
        <h2 className="text-lg font-semibold">Chats</h2>
        <button className="btn" type="button" onClick={() => go("/chat/new")}>New chat</button>
      </div>
      {rows === null && <p>Loading chats.</p>}
      {rows?.length === 0 && <p>No chats yet.</p>}
      <ul className="space-y-2">
        {rows?.map((row) => (
          <li key={row.session_id} className="card flex items-center justify-between gap-3">
            <button type="button" className="text-left" onClick={() => go(`/chat/${row.session_id}`)}>
              <span className="block font-medium">{row.title || "New chat"}</span>
              <span className="text-sm text-[var(--muted)]">{row.model} · {when(row.last_activity_at)}</span>
            </button>
            <button className="btn secondary" type="button" onClick={() => void remove(row.session_id)}>Delete</button>
          </li>
        ))}
      </ul>
      {note && <p>{note}</p>}
    </section>
  );
}

function when(iso: string): string {
  const then = Date.parse(iso);
  if (!Number.isFinite(then)) return "";
  const mins = Math.round((Date.now() - then) / 60000);
  if (mins < 1) return "just now";
  if (mins < 60) return `${mins} min ago`;
  const hours = Math.round(mins / 60);
  if (hours < 24) return `${hours} hr ago`;
  return `${Math.round(hours / 24)} d ago`;
}

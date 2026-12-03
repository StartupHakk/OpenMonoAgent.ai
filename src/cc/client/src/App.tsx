import { useEffect, useState } from "react";
import { api, ApiError, type Bootstrap, type Health } from "./api";
import { Shell } from "./components/Shell";
import { Chat } from "./screens/Chat";
import { Chats } from "./screens/Chats";
import { Connect } from "./screens/Connect";
import { HostCard } from "./screens/Host";
import { Logs } from "./screens/Logs";
import { Project } from "./screens/Project";
import { Settings } from "./screens/Settings";
import { Wizard } from "./screens/Wizard";

export type Route =
  | { name: "home" }
  | { name: "connect" }
  | { name: "project" }
  | { name: "chats" }
  | { name: "chat"; id: string }
  | { name: "logs"; source: string }
  | { name: "host" }
  | { name: "settings" };

export function parseRoute(path: string): Route {
  const url = new URL(path, "http://panel.local");
  const parts = url.pathname.split("/").filter(Boolean);
  if (parts[0] === "connect") return { name: "connect" };
  if (parts[0] === "project") return { name: "project" };
  if (parts[0] === "chats") return { name: "chats" };
  if (parts[0] === "chat") return { name: "chat", id: parts[1] ?? "new" };
  if (parts[0] === "logs") return { name: "logs", source: url.searchParams.get("source") || "panel" };
  if (parts[0] === "host") return { name: "host" };
  if (parts[0] === "settings") return { name: "settings" };
  return { name: "home" };
}

export function useRoute() {
  const [href, setHref] = useState(() => window.location.pathname + window.location.search);
  useEffect(() => {
    const onPop = () => setHref(window.location.pathname + window.location.search);
    window.addEventListener("popstate", onPop);
    return () => window.removeEventListener("popstate", onPop);
  }, []);
  const go = (to: string) => {
    window.history.pushState({}, "", to);
    setHref(to);
  };
  return { route: parseRoute(href), go };
}

export function App() {
  const { route, go } = useRoute();
  const [boot, setBoot] = useState<Bootstrap | null>(null);
  const [down, setDown] = useState(false);
  const [health, setHealth] = useState<Health | null>(null);

  const loadBoot = () => {
    setDown(false);
    api.bootstrap().then(setBoot).catch(() => setDown(true));
  };

  useEffect(() => { loadBoot(); }, []);
  useEffect(() => {
    if (!boot) return;
    let stop = false;
    const tick = () => {
      api.health().then((h) => { if (!stop) setHealth(h); }).catch(() => { if (!stop) setHealth(null); });
    };
    tick();
    const id = window.setInterval(tick, 5000);
    return () => { stop = true; window.clearInterval(id); };
  }, [boot]);

  if (!boot && !down) {
    return <main className="p-8 text-[var(--muted)]">Connecting</main>;
  }
  if (down || !boot) {
    return (
      <main className="mx-auto max-w-lg p-8">
        <p>The panel is not answering.</p>
        <button className="btn mt-4" onClick={loadBoot}>Retry</button>
      </main>
    );
  }

  const wizard = !boot.wizard_complete;
  const blocked = wizard && (route.name === "chat" || route.name === "chats" || route.name === "home");

  let screen;
  if (blocked || (wizard && route.name === "home")) {
    screen = <Wizard boot={boot} onDone={(b) => { setBoot(b); go("/chat/new"); }} />;
  } else if (route.name === "connect") {
    screen = <Connect boot={boot} />;
  } else if (route.name === "project") {
    screen = <Project boot={boot} />;
  } else if (route.name === "chats") {
    screen = <Chats go={go} />;
  } else if (route.name === "chat") {
    screen = <Chat sessionId={route.id} go={go} health={health} onHealth={() => api.health().then(setHealth).catch(() => undefined)} />;
  } else if (route.name === "logs") {
    screen = <Logs source={route.source} inference={boot.inference_supported} health={health} onHealth={(h) => setHealth(h)} />;
  } else if (route.name === "host") {
    screen = <HostCard boot={boot} health={health} />;
  } else if (route.name === "settings") {
    screen = <Settings boot={boot} />;
  } else {
    screen = <Chats go={go} />;
  }

  return (
    <Shell boot={boot} health={health} go={go} wizard={wizard} onStartAgent={() => {
      api.startAgent().then(() => api.health().then(setHealth)).catch(() => undefined);
    }}>
      {screen}
    </Shell>
  );
}

export function errorText(err: unknown, fallback: string): string {
  if (err instanceof ApiError) return err.detail || fallback;
  return fallback;
}

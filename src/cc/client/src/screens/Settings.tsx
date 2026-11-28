import type { Bootstrap } from "../api";

export function Settings({ boot }: { boot: Bootstrap }) {
  const href = boot.revision
    ? `https://github.com/StartupHakk/OpenMonoAgent.ai/commit/${boot.revision}`
    : "https://github.com/StartupHakk/OpenMonoAgent.ai";
  return (
    <section className="card space-y-2">
      <h2 className="text-lg font-semibold">Settings</h2>
      <p>Port {boot.port}</p>
      <p>Bind: This computer only</p>
      <p>Version {boot.version}{boot.revision ? ` (${boot.revision})` : ""}</p>
      <p><a className="underline" href={href}>Source code</a></p>
      <label className="mt-3 flex items-center gap-2 text-sm text-[var(--muted)]">
        <input type="checkbox" disabled />
        Allow other computers to open this page
      </label>
      <p className="text-sm text-[var(--muted)]">Not available in this version.</p>
    </section>
  );
}

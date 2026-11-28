import { readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

function files(dir: string): string[] {
  const out: string[] = [];
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) out.push(...files(path));
    else if (/\.(ts|tsx)$/.test(name) && !name.endsWith(".test.ts")) out.push(path);
  }
  return out;
}

describe("network boundary", () => {
  it("only the api folder calls fetch or EventSource", () => {
    const src = join(import.meta.dirname, "..");
    const offenders: string[] = [];
    for (const path of files(src)) {
      if (path.includes(`${join("src", "api")}`)) continue;
      const text = readFileSync(path, "utf8");
      if (/\bfetch\s*\(/.test(text) || /new EventSource\s*\(/.test(text)) offenders.push(path);
    }
    expect(offenders).toEqual([]);
  });
});

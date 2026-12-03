export type SseFrame = { id?: number; event: string; data: string };

export function parseSseBlock(block: string): SseFrame | null {
  let id: number | undefined;
  let event = "";
  const data: string[] = [];
  for (const raw of block.split("\n")) {
    const line = raw.replace(/\r$/, "");
    if (line === "" || line.startsWith(":")) continue;
    if (line.startsWith("id:")) {
      const n = Number(line.slice(3).trim());
      if (Number.isFinite(n)) id = n;
    } else if (line.startsWith("event:")) {
      event = line.slice(6).trim();
    } else if (line.startsWith("data:")) {
      data.push(line.slice(5).replace(/^ /, ""));
    }
  }
  if (!event && data.length === 0) return null;
  return { id, event: event || "message", data: data.join("\n") };
}

export async function* readSse(body: ReadableStream<Uint8Array>): AsyncGenerator<SseFrame> {
  const reader = body.getReader();
  const decoder = new TextDecoder();
  let buf = "";
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      buf += decoder.decode(value, { stream: true });
      let split = buf.indexOf("\n\n");
      while (split >= 0) {
        const block = buf.slice(0, split);
        buf = buf.slice(split + 2);
        const frame = parseSseBlock(block);
        if (frame) yield frame;
        split = buf.indexOf("\n\n");
      }
    }
  } finally {
    reader.releaseLock();
  }
}

export function followEvents(
  url: string,
  names: string[],
  onFrame: (frame: SseFrame) => void,
): () => void {
  const source = new EventSource(url);
  const listen = (event: string) => (msg: Event) => {
    const data = msg as MessageEvent;
    const id = data.lastEventId ? Number(data.lastEventId) : undefined;
    onFrame({
      id: id !== undefined && Number.isFinite(id) ? id : undefined,
      event,
      data: String(data.data ?? ""),
    });
  };
  for (const name of names) source.addEventListener(name, listen(name));
  return () => source.close();
}
